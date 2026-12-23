#!/usr/bin/env python3
"""Run the whole BMB test suite distributed over the machines that answer, and write one merged report.

  python tools/dist-tests/dist_tests.py run --machines <machines.json> [--commit <rev>] [--out <dir>] [--only A,B]
  python tools/dist-tests/dist_tests.py probe --machines <machines.json>

What `run` does (stdlib only, Python 3.9+, plain ssh/scp - no CI runners, nothing pushed anywhere):
 1. snapshot: `git archive` of ONE fixed commit (+ a tiny .git with the legacy migration blobs the Storage tests read);
 2. every machine that answers gets the snapshot in its own work folder and builds it once (Debug);
 3. the first built machine of each OS lists the tests (`dotnet test <dll> --list-tests`);
 4. classes are bin-packed into shards by their past durations (timings.json; the newest run's timings are kept next to the
    runs); one work QUEUE, longest first; each machine has N slots and pulls the next shard when a slot frees;
 5. each shard is one `dotnet test <dll> --filter ...` process, detached on its machine (dt_agent.py), with its own TEMP;
    a machine that stops answering, sleeps or gets a PAUSE-<NAME> file has its running shards stopped/re-queued;
 6. an aborted shard (Test Run Aborted, host crash, fewer results than listed) is re-run once on another machine; failed
    tests are re-run once to tell a reproducible failure from a flaky one;
 7. report.md + report.json: per project totals, every Integration class with listed/executed counts, failures split into
    real ones and the machine's known environment failures, wall time per machine and total.

The machines file is private (addresses, users, known environment failures): keep it OUT of the repository.
See README.md in this folder.
"""
import argparse
import base64
import concurrent.futures
import datetime
import fnmatch
import gzip
import hashlib
import io
import json
import os
import re
import shlex
import shutil
import socket
import subprocess
import sys
import tarfile
import threading
import time
import xml.etree.ElementTree as ET

HERE = os.path.dirname(os.path.abspath(__file__))
if HERE not in sys.path:
    sys.path.insert(0, HERE)
from trx_results import (
    TRX_NS,
    check_run_results,
    class_of,
    iso_ts,
    parse_list,
    parse_trx,
    trx_class_spans,
)

AGENT = os.path.join(HERE, "dt_agent.py")
LOG_LOCK = threading.Lock()
PROGRESS = None  # optional extra progress file (machines file: "progress_log")
PROGRESS_RX = re.compile(r"^run |plan:|progress:|DONE|not answering|PAUSE|built in|not used|re-queued|INCOMPLETE|re-running|no machine")


def now():
    return time.time()


def stamp(t=None):
    return datetime.datetime.fromtimestamp(t or now()).strftime("%H:%M:%S")


def log(msg, out_dir=None):
    line = "%s %s" % (stamp(), msg)
    with LOG_LOCK:
        print(line, flush=True)
        if out_dir:
            with open(os.path.join(out_dir, "dispatcher.log"), "a", encoding="utf-8") as f:
                f.write(line + "\n")
        if PROGRESS and PROGRESS_RX.search(msg):
            try:
                with open(PROGRESS, "a", encoding="utf-8") as f:
                    f.write("%s disttest: %s\n" % (datetime.datetime.now().strftime("%Y-%m-%d %H:%M:%S"), msg))
            except OSError:
                pass


def fmt_secs(s):
    s = int(round(s or 0))
    return "%d:%02d:%02d" % (s // 3600, s % 3600 // 60, s % 60) if s >= 3600 else "%d:%02d" % (s // 60, s % 60)


# ============================================================================================================ transport

class Transport:
    """How to reach one machine: over ssh (posix shell on the far side) or locally."""

    def __init__(self, m):
        self.m = m
        self.local = bool(m.get("local"))
        self.host = None
        self.user = m.get("user")
        self.opts = list(m.get("ssh_opts") or [])
        self.python = m.get("python") or ("python" if self.local else "python3")

    def base(self):
        o = ["-o", "BatchMode=yes", "-o", "ConnectTimeout=8", "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3"]
        if self.user:
            o += ["-o", "User=" + self.user]
        return o + self.opts

    def resolve(self, out_dir=None):
        """Find the machine's current address: the listed hosts first, then (optional) a scan of a subnet for port 22,
        each answer checked against the expected hostname. Returns True when reachable."""
        if self.local:
            return True
        cands = list(self.m.get("hosts") or [self.m.get("host")])
        if self.host and self.host not in cands:
            cands.insert(0, self.host)
        want = (self.m.get("hostname") or "").lower()
        for h in [c for c in cands if c]:
            name = self.hostname_of(h)
            if name and (not want or name.lower().startswith(want.split(".")[0])):
                self.host = h
                return True
        subnet = self.m.get("scan_subnet")  # e.g. "10.0.0." : hosts .1 .. .254
        if subnet and want:
            log("%s: not at %s, scanning %s0/24 for ssh" % (self.m["name"], cands, subnet), out_dir)
            open_hosts = scan_port22(subnet)
            for h in open_hosts:
                name = self.hostname_of(h)
                if name and name.lower().startswith(want.split(".")[0]):
                    log("%s: found at %s (%s)" % (self.m["name"], h, name), out_dir)
                    self.host = h
                    return True
        return False

    def hostname_of(self, h):
        try:
            r = subprocess.run(["ssh"] + self.base() + [h, "hostname"], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                               timeout=20)
            return r.stdout.decode(errors="replace").strip() if r.returncode == 0 else None
        except Exception:
            return None

    def agent(self, workdir, args, stdin=None, timeout=120, binary=False):
        """Run dt_agent.py <args> on the machine. Returns (rc, stdout)."""
        if self.local:
            cmd = [self.python, "-I", os.path.join(expand_local(workdir), "dt_agent.py")] + [expand_local(a) if a.startswith("~") else a for a in args]
        else:
            remote = "%s %s/dt_agent.py %s" % (self.python, workdir, " ".join(q(a) for a in args))
            cmd = ["ssh"] + self.base() + [self.host, remote]
        try:
            r = subprocess.run(cmd, input=stdin, stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=timeout)
        except subprocess.TimeoutExpired:
            return 124, b"" if binary else ""
        except OSError as e:
            return 127, b"" if binary else str(e)
        if binary:
            return r.returncode, r.stdout
        return r.returncode, r.stdout.decode("utf-8", errors="replace") + (("\n" + r.stderr.decode("utf-8", errors="replace")) if r.returncode else "")

    def agent_json(self, workdir, args, stdin=None, timeout=120):
        rc, txt = self.agent(workdir, args, stdin=stdin, timeout=timeout)
        if rc != 0:
            raise RuntimeError("agent %s rc=%s: %s" % (args[0], rc, txt.strip()[-400:]))
        for line in reversed(txt.strip().splitlines()):
            line = line.strip()
            if line.startswith("{"):
                return json.loads(line)
        raise RuntimeError("agent %s: no json in %r" % (args[0], txt[-300:]))

    def shell(self, script, timeout=120):
        """A small POSIX shell script on the far side (ssh machines) - only for mkdir/test -f style steps."""
        if self.local:
            raise RuntimeError("shell() is for ssh machines")
        r = subprocess.run(["ssh"] + self.base() + [self.host, script], stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                           timeout=timeout)
        return r.returncode, r.stdout.decode("utf-8", errors="replace")

    def put(self, local_path, remote_path, timeout=900):
        if self.local:
            dst = expand_local(remote_path)
            os.makedirs(os.path.dirname(dst), exist_ok=True)
            shutil.copyfile(local_path, dst)
            return
        rp = remote_path.replace("~/", "", 1) if remote_path.startswith("~/") else remote_path
        r = subprocess.run(["scp", "-q"] + self.base() + [local_path, "%s:%s" % (self.host, rp)], stdout=subprocess.PIPE,
                           stderr=subprocess.STDOUT, timeout=timeout)
        if r.returncode != 0:
            raise RuntimeError("scp %s -> %s failed: %s" % (local_path, remote_path, r.stdout.decode(errors="replace")[-300:]))


def q(a):
    # keep a leading ~/ unquoted so the far shell expands it
    if a.startswith("~/"):
        return "~/" + shlex.quote(a[2:])
    return shlex.quote(a)


def expand_local(p):
    return os.path.abspath(os.path.expanduser(p))


def scan_port22(prefix, timeout=0.4):
    found = []
    lock = threading.Lock()

    def probe(i):
        h = "%s%d" % (prefix, i)
        try:
            with socket.create_connection((h, 22), timeout=timeout):
                with lock:
                    found.append(h)
        except OSError:
            pass

    with concurrent.futures.ThreadPoolExecutor(64) as ex:
        list(ex.map(probe, range(1, 255)))
    return sorted(found, key=lambda h: int(h.rsplit(".", 1)[1]))


# ============================================================================================================= snapshot

def git(repo, *args, binary=False, input=None):
    r = subprocess.run(["git", "-C", repo] + list(args), stdout=subprocess.PIPE, stderr=subprocess.PIPE, input=input)
    if r.returncode != 0:
        raise RuntimeError("git %s: %s" % (" ".join(args), r.stderr.decode(errors="replace")))
    return r.stdout if binary else r.stdout.decode("utf-8", errors="replace")


def make_snapshot(repo, sha, suite, snap_dir):
    """<snap_dir>/<key>.tar.gz with src/ = git archive of sha, src/.git = only the legacy blobs, src/disttests.slnx.
    key = <sha8>-<hash of what was added>, so a changed build list makes a new snapshot (and a new build).
    Returns (path, key, test project paths)."""
    os.makedirs(snap_dir, exist_ok=True)
    sha8 = sha[:8]
    blob_ids = set()
    for lst in suite.get("git_blob_lists") or []:
        try:
            txt = git(repo, "show", "%s:%s" % (sha, lst))
        except RuntimeError:
            continue
        blob_ids.update(re.findall(r"\b[0-9a-f]{40}\b", txt))
    tree = git(repo, "ls-tree", "-r", "--name-only", sha, "tests").splitlines()
    projects = sorted(n for n in tree if fnmatch.fnmatch(n, suite.get("projects_glob", "tests/*/*.Tests.csproj")))
    # build what the full solution builds (tests run tools as processes, e.g. bmb-release.dll), except the projects that
    # need a platform workload or a Windows host (they come in through the test projects' own references where needed)
    build = []
    try:
        build = re.findall(r'Path="([^"]+\.csproj)"', git(repo, "show", "%s:%s" % (sha, suite.get("solution", "BeeMemoryBank.slnx"))))
    except RuntimeError:
        pass
    skip = [re.compile(x) for x in suite.get("build_exclude") or []]
    build = [p for p in build if not any(rx.search(p) for rx in skip)]
    build += [p for p in projects if p not in build]
    slnx = "<Solution>\n" + "".join('  <Project Path="%s" />\n' % p for p in build) + "</Solution>\n"
    key = "%s-%s" % (sha8, hashlib.sha1((slnx + ",".join(sorted(blob_ids))).encode()).hexdigest()[:6])
    path = os.path.join(snap_dir, key + ".tar.gz")
    if os.path.exists(path) and os.path.exists(path + ".ok"):
        return path, key, projects
    blobrepo = os.path.join(snap_dir, "blobrepo-" + sha8)
    if blob_ids and not os.path.isdir(os.path.join(blobrepo, ".git")):
        subprocess.run(["git", "init", "-q", blobrepo], check=True)
    for b in sorted(blob_ids):
        if not cat_file_ok(blobrepo, b):
            data = git(repo, "cat-file", "blob", b, binary=True)
            got = git(blobrepo, "hash-object", "-w", "--stdin", input=data).strip()
            assert got == b, (got, b)
    buf = io.BytesIO(git(repo, "archive", "--format=tar", "--prefix=src/", sha, binary=True))
    out = io.BytesIO()
    with tarfile.open(fileobj=buf, mode="r:") as src, tarfile.open(fileobj=out, mode="w:") as dst:
        for ti in src:
            dst.addfile(ti, src.extractfile(ti) if ti.isfile() else None)
        info = tarfile.TarInfo("src/disttests.slnx")
        data = slnx.encode()
        info.size = len(data)
        info.mtime = int(now())
        dst.addfile(info, io.BytesIO(data))
        if blob_ids:
            dst.add(os.path.join(blobrepo, ".git"), arcname="src/.git")
    # written in place (no rename), and marked complete only afterwards
    with gzip.open(path, "wb", compresslevel=3) as f:
        f.write(out.getvalue())
    with open(path + ".ok", "w") as f:
        f.write(key)
    return path, key, projects


def cat_file_ok(repo, obj):
    return subprocess.run(["git", "-C", repo, "cat-file", "-e", obj], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL).returncode == 0


# ============================================================================================================= timings

def load_timings(paths):
    """{asm|class: secs}. Later files override earlier ones."""
    t = {}
    for p in paths:
        if p and os.path.exists(p):
            d = json.load(open(p, encoding="utf-8"))
            for k, v in (d.get("classes") or {}).items():
                t[k] = float(v["secs"] if isinstance(v, dict) else v)
    return t


# ============================================================================================================ discovery
# parse_list and class_of live in trx_results.py (shared with tools/test-run).


# ================================================================================================================= plan

class Shard:
    def __init__(self, sid, project, classes, est, filt, lock=None, prefer_os=None, only_os=None, kind="test", note="",
                 needs=None):
        self.id = sid
        self.project = project
        self.classes = classes          # [] = whole project
        self.est = est
        self.filter = filt
        self.lock = lock
        self.needs = set(needs or [])   # machine capabilities this shard needs (e.g. node)
        self.prefer_os = prefer_os or []
        self.only_os = only_os or []
        self.kind = kind                # test | rerun
        self.note = note
        self.attempts = []              # job ids
        self.done = False
        self.result = None              # the job that completed it
        self.avoid = set()              # machines not to use again (after an abort there)
        self.unrunnable = False         # no live machine could take it (reported as unfinished)


def make_filter(classes):
    return "|".join("FullyQualifiedName~%s." % c for c in classes)


def plan_shards(listing, timings, suite, total_slots, projects):
    """listing: {project: [test names]}. Returns ([Shard], target seconds).
    Classes are grouped by (lock, needs) - a lock = never two such shards at once on one machine (mDNS), needs = only on a
    machine with that capability (node) - and each group is bin-packed (first fit decreasing) into shards of ~target s."""
    cfg = suite.get("shard") or {}
    unknown = float(cfg.get("unknown_test_secs", 0.5))
    locks = [(l["name"], re.compile(l["classes"])) for l in suite.get("locks") or []]
    needs = [(n["cap"], re.compile(n["classes"])) for n in suite.get("needs") or []]
    est_cls = {}
    for proj in projects:
        counts = {}
        for n in listing.get(proj) or []:
            counts[class_of(n)] = counts.get(class_of(n), 0) + 1
        for c, n in counts.items():
            est_cls[(proj, c)] = (timings.get(proj + "|" + c, n * unknown), n)
    total = sum(v[0] for v in est_cls.values()) or 1
    target = total / max(1, total_slots * float(cfg.get("per_slot", 2.5)))
    target = max(float(cfg.get("min_secs", 45)), min(float(cfg.get("max_secs", 240)), target))
    shards = []
    for proj in projects:
        pcfg = (suite.get("projects") or {}).get(proj, {})
        items = sorted(((c, e, n) for (p, c), (e, n) in est_cls.items() if p == proj), key=lambda x: -x[1])
        if not items:
            shards.append(Shard("%s#all" % short(proj), proj, [], 5.0, "", prefer_os=pcfg.get("prefer_os"),
                                only_os=pcfg.get("only_os"), note="no tests listed"))
            continue
        parts = {}
        for c, e, n in items:
            name = c.rsplit(".", 1)[-1]
            ln = next((x for x, rx in locks if rx.search(name)), None)
            nd = tuple(sorted({x for x, rx in needs if rx.search(name)}))
            parts.setdefault((ln, nd), []).append((c, e, n))
        ptotal = sum(e for _, e, _ in items)
        groups = []
        if ptotal <= target * 1.2:
            # small project: one shard, the whole project (it carries every lock/need of its classes)
            ln = next((k[0] for k in parts if k[0]), None)
            nd = sorted({x for k in parts for x in k[1]})
            groups.append((ln, nd, [c for c, _, _ in items], ptotal, True))
        else:
            for (ln, nd), cl in sorted(parts.items(), key=lambda kv: (kv[0][0] or "", kv[0][1])):
                bins = []
                for c, e, n in cl:
                    for b in bins:
                        if b[1] + e <= target:
                            b[0].append(c)
                            b[1] += e
                            break
                    else:
                        bins.append([[c], e])
                groups += [(ln, list(nd), b[0], b[1], False) for b in bins]
        for i, (ln, nd, cls, est, whole) in enumerate(groups):
            sid = "%s#%02d" % (short(proj), i + 1) if len(groups) > 1 else "%s#all" % short(proj)
            shards.append(Shard(sid, proj, [] if whole else cls, est, "" if whole else make_filter(cls), lock=ln,
                                prefer_os=pcfg.get("prefer_os"), only_os=pcfg.get("only_os"), needs=nd))
    return shards, target


def short(project):
    return project.replace("BeeMemoryBank.", "").replace(".Tests", "")


# ================================================================================================================= TRX
# parse_trx, trx_class_spans and iso_ts live in trx_results.py (shared with tools/test-run).


# ============================================================================================================== machine

class Machine:
    def __init__(self, cfg, run):
        self.cfg = cfg
        self.name = cfg["name"]
        self.run = run
        self.t = Transport(cfg)
        self.os = cfg.get("os")
        self.slots = int(cfg.get("slots", 2))
        self.workdir = cfg.get("workdir") or run.mcfg.get("workdir") or "~/dist-tests"
        self.snapdir = "%s/%s" % (self.workdir, run.sha8)
        self.rundir = "%s/runs/%s" % (self.snapdir, run.run_id)
        self.state = "new"      # new | preparing | ready | dead | paused | failed | done
        self.info = None
        self.running = {}       # job id -> (shard, started_at)
        self.last_ok = now()
        self.first_start = None
        self.last_end = None
        self.busy = 0.0
        self.jobs_done = 0
        self.build_secs = None
        self.prep_secs = None
        self.notes = []
        self.node = bool(cfg.get("node_dir"))  # confirmed by info at prepare
        self.known = [(re.compile(k["match"]), re.compile(k["message"], re.S) if k.get("message") else None, k.get("reason", ""))
                      for k in list(cfg.get("known_env_failures") or []) + list(run.suite.get("known_env_failures") or [])
                      if not k.get("os") or k["os"] == cfg.get("os")]
        self.excluded = [re.compile(x) for x in cfg.get("exclude_shards") or []]
        self.speed = float(cfg.get("speed", 1.0))  # seconds per history-second; learned from finished shards

    # ---- helpers
    def L(self, msg):
        log("%s: %s" % (self.name, msg), self.run.out)

    def caps(self):
        c = set(self.cfg.get("caps") or [])
        if self.node:
            c.add("node")
        return c

    def paused(self):
        sp = self.run.sim_pause.get(self.name)
        if sp and sp[0] <= now() - self.run.t0 < sp[0] + sp[1]:
            return True
        pd = self.run.mcfg.get("pause_dir")
        if not pd:
            return False
        # PAUSE-<NAME> is in force while its text starts with the word PAUSE (an empty file counts as PAUSE too);
        # any other text (e.g. "LIFTED 04:45") lifts it - files are never deleted, so "gone" cannot be the signal
        try:
            with open(os.path.join(pd, "PAUSE-" + self.name), encoding="utf-8-sig", errors="replace") as f:
                text = f.read().strip()
        except OSError:
            return False
        return text == "" or text.upper().startswith("PAUSE")

    def env(self):
        e = {k: v for k, v in (self.run.suite.get("env") or {}).items() if not k.startswith("_")}  # "_..." keys are comments
        e.update(self.cfg.get("env") or {})
        if self.node:
            e.update(self.run.suite.get("env_with_node") or {})
        dot = self.cfg.get("dotnet")
        paths = [p for p in (dot, self.cfg.get("node_dir")) if p]
        if dot:
            e["DOTNET_ROOT"] = dot
        if paths:
            e["PATH_PREPEND"] = (";" if self.os == "windows" else ":").join(paths)
        return e

    def dotnet(self):
        dot = self.cfg.get("dotnet")
        if not dot:
            return "dotnet"
        return dot.rstrip("/\\") + ("\\dotnet.exe" if self.os == "windows" else "/dotnet")

    def jobdir(self, jid):
        return "%s/%s" % (self.rundir, jid)

    def tmpdir(self, jid):
        # SHORT: tests put unix sockets into TEMP and macOS allows ~104 bytes for their path (the Mac single-instance
        # tests fail with "no socket path is short enough" under a long TEMP)
        return "%s/t/%s%s" % (self.workdir, hashlib.sha1(self.run.run_id.encode()).hexdigest()[:4], jid.split("-", 1)[0])

    def start_job(self, jid, argv, cwd, timeout, extra_env=None, container=False):
        env = self.env()
        env.update(extra_env or {})
        job = {"id": jid, "jobdir": self.jobdir(jid), "cwd": cwd, "argv": argv, "env": env, "timeout": int(timeout),
               "tmp": self.tmpdir(jid), "nice": int(self.cfg.get("nice", 0)), "keep_awake": bool(self.cfg.get("keep_awake"))}
        if container and self.cfg.get("container"):
            job["container"] = dict(self.cfg["container"], root=self.snapdir + "/src")
            job["env"] = {k: v for k, v in env.items() if k != "BMB_REQUIRE_NODE"}
        r = self.t.agent_json(self.workdir, ["start"], stdin=json.dumps(job).encode(), timeout=60)
        if not r.get("ok"):
            raise RuntimeError("start %s: %s" % (jid, r))
        return r

    def status(self):
        o = self.run.outage.get(self.name)
        if o and o[0] <= now() - self.run.t0 < o[0] + o[1]:
            raise RuntimeError("simulated outage (--simulate-outage)")
        return self.t.agent_json(self.workdir, ["status", self.rundir], timeout=60)

    def fetch(self, jid):
        rc, data = self.t.agent(self.workdir, ["pack", self.jobdir(jid)], timeout=300, binary=True)
        if rc != 0 or not data:
            raise RuntimeError("pack %s rc=%s" % (jid, rc))
        dst = os.path.join(self.run.out, "jobs", jid)
        os.makedirs(dst, exist_ok=True)
        with tarfile.open(fileobj=io.BytesIO(data), mode="r:gz") as tf:
            if sys.version_info >= (3, 12):
                tf.extractall(dst, filter="data")
            else:
                tf.extractall(dst)
        return dst

    def wait_job(self, jid, timeout):
        t0 = now()
        while now() - t0 < timeout:
            st = self.status()["jobs"].get(jid)
            if st and st["state"] in ("done", "lost"):
                return st
            time.sleep(3)
        raise RuntimeError("%s did not finish in %ss" % (jid, timeout))

    # ---- prepare: snapshot, unpack, build
    def prepare(self):
        t0 = now()
        self.state = "preparing"
        if not self.t.resolve(self.run.out):
            raise RuntimeError("not reachable")
        self.upload_agent()
        self.info = self.t.agent_json(self.workdir, ["info", self.cfg.get("dotnet") or "", self.cfg.get("node_dir") or "",
                                                     self.workdir], timeout=120)
        self.os = self.os or self.info["os"]
        self.node = bool(self.info.get("node"))
        if not self.node and "no node.js" not in " ".join(self.notes):
            self.notes.append("no node.js: shards that need it go to machines with node; run here they would SKIP those tests")
        if not self.info.get("sdks") or str(self.info["sdks"][0]).startswith("error"):
            raise RuntimeError("no .NET SDK at %s" % (self.cfg.get("dotnet") or "PATH"))
        self.L("%s, %s cpus, %.0f GB, sdk %s, node %s, slots %d" % (self.info["host"], self.info["cpus"],
               (self.info["mem_total"] or 0) / 2 ** 30, ",".join(self.info["sdks"][-2:]), self.info.get("node_version"), self.slots))
        # snapshot (keyed: a new key re-unpacks over the same folder and builds again)
        key = self.run.snap_key
        r = self.t.agent_json(self.workdir, ["unpack", self.snapdir, key], timeout=900)
        if r.get("missing"):
            self.L("uploading snapshot %s" % key)
            self.write_about()
            self.t.put(self.run.snapshot, "%s/src-%s.tar.gz" % (self.snapdir, key))
            r = self.t.agent_json(self.workdir, ["unpack", self.snapdir, key], timeout=900)
        if not r.get("ok"):
            raise RuntimeError("unpack failed: %s" % r)
        if not r.get("already"):
            self.L("unpacked in %ss" % r.get("secs"))
        # build (once per snapshot key and machine)
        bjid = "build-" + key
        bdir = "%s/build" % self.snapdir
        builds = self.t.agent_json(self.workdir, ["status", bdir], timeout=60)["jobs"]
        builds = {n: s for n, s in builds.items() if s.get("id") == bjid}
        ok = [s for s in builds.values() if s["state"] == "done" and s.get("rc") == 0]
        running = [(n, s) for n, s in builds.items() if s["state"] == "running"]
        st = ok[0] if ok else None
        if running and not ok:
            raise RuntimeError("a build of this snapshot is still running there (%s)" % running[0][0])
        if not ok:
            bdir_job = "%s/b%d" % (bdir, int(now()))
            self.L("building")
            argv = [self.dotnet(), "build", "disttests.slnx", "-c", self.run.suite.get("configuration", "Debug"),
                    "-nodeReuse:false", "-p:UseSharedCompilation=false", "-p:UseRazorBuildServer=false"]
            env = self.env()
            job = {"id": bjid, "jobdir": bdir_job, "cwd": self.snapdir + "/src", "argv": argv, "env": env, "timeout": 3600,
                   "tmp": "%s/tmp/build-%s" % (self.workdir, self.run.sha8), "nice": int(self.cfg.get("nice", 0)),
                   "keep_awake": bool(self.cfg.get("keep_awake"))}
            self.t.agent_json(self.workdir, ["start"], stdin=json.dumps(job).encode(), timeout=60)
            t1 = now()
            while True:
                if self.paused():
                    raise RuntimeError("paused during build")
                jobs = self.t.agent_json(self.workdir, ["status", bdir], timeout=60)["jobs"]
                st = jobs.get(os.path.basename(bdir_job))
                if st and st["state"] in ("done", "lost"):
                    break
                if now() - t1 > 3600:
                    raise RuntimeError("build did not finish in 1 h")
                time.sleep(5)
            if st["state"] != "done" or st.get("rc") != 0:
                raise RuntimeError("build failed (rc=%s); log in %s/console.log" % (st.get("rc"), bdir_job))
            self.build_secs = st.get("secs")
            self.L("built in %ss" % self.build_secs)
        else:
            self.build_secs = st.get("secs")
            self.L("already built (%ss)" % st.get("secs"))
        # jobs of THIS run still running there from before it stopped answering were re-queued: stop them (own PIDs)
        try:
            for jid, s in self.status()["jobs"].items():
                if s["state"] == "running" and jid not in self.running and not jid.startswith("list-"):
                    self.t.agent_json(self.workdir, ["stop", self.jobdir(jid)], timeout=60)
                    self.L("stopped stale job %s (it was re-queued while the machine did not answer)" % jid)
        except Exception as e:
            self.L("stale-job check failed: %s" % e)
        self.prep_secs = now() - t0
        self.state = "ready"

    def agent_present(self):
        if self.t.local:
            return os.path.exists(os.path.join(expand_local(self.workdir), "dt_agent.py"))
        rc, _ = self.t.shell("test -f %s/dt_agent.py" % self.workdir, timeout=30)
        return rc == 0

    def remote_exists(self, path):
        if self.t.local:
            return os.path.exists(expand_local(path))
        rc, _ = self.t.shell("test -e %s" % q(path), timeout=30)
        return rc == 0

    def upload_agent(self):
        if self.t.local:
            os.makedirs(expand_local(self.workdir), exist_ok=True)
        else:
            self.t.shell("mkdir -p %s" % q(self.workdir), timeout=30)
        self.t.put(AGENT, self.workdir + "/dt_agent.py", timeout=120)

    def write_about(self):
        about = "\n".join(self.run.mcfg.get("about") or ["Distributed BMB test runs (tools/dist-tests): snapshots, builds, shard results."]) + "\n"
        for d in (self.workdir, self.snapdir):
            if self.t.local:
                os.makedirs(expand_local(d), exist_ok=True)
                p = os.path.join(expand_local(d), "_about.txt")
                if not os.path.exists(p):
                    open(p, "w").write(about)
            else:
                b64 = base64.b64encode(about.encode()).decode()
                self.t.shell("mkdir -p %s && (test -f %s/_about.txt || (echo %s | (base64 -d 2>/dev/null || base64 -D) > %s/_about.txt))"
                             % (q(d), q(d), b64, q(d)), timeout=30)

    def test_dll(self, project):
        # <src>/tests/<P>/bin/<cfg>/<tfm>/<P>.dll ; the tfm folder is looked up by the agent-less shell glob
        return "tests/%s/bin/%s/*/%s.dll" % (project, self.run.suite.get("configuration", "Debug"), project)


# ================================================================================================================= run

class Run:
    def __init__(self, args, mcfg, suite):
        self.args = args
        self.mcfg = mcfg
        self.suite = suite
        self.repo = args.repo
        self.sha = git(self.repo, "rev-parse", args.commit).strip()
        self.sha8 = self.sha[:8]
        self.run_id = args.run_id or datetime.datetime.now().strftime("%Y%m%d-%H%M%S")
        root = args.out or mcfg.get("out_root") or os.path.join(os.getcwd(), "dist-test-runs")
        self.root = root
        self.out = os.path.join(root, self.run_id)
        os.makedirs(os.path.join(self.out, "jobs"), exist_ok=True)
        self.lock = threading.RLock()
        self.machines = []
        self.listing = {}        # os -> {project: [names]}
        self.listing_from = {}   # os -> machine name
        self.disc_busy = set()
        self.plan_os = None
        self.every_os_done = set()
        self.outage = {}         # name -> (start s after t0, length s): test hook for the re-queue path
        self.sim_pause = {}      # name -> (start, length): test hook, as if PAUSE-<name> existed then
        for part in (args.simulate_pause or "").split(","):
            if part:
                n, a, b = part.split(":")
                self.sim_pause[n] = (float(a), float(b))
        for part in (args.simulate_outage or "").split(","):
            if part:
                n, a, b = part.split(":")
                self.outage[n] = (float(a), float(b))
        self.shards = []
        self.queue = []
        self.planned = threading.Event()
        self.jobs = {}           # jid -> dict(shard, machine, ...)
        self.job_seq = 0
        self.t0 = now()
        self.finished = threading.Event()
        self.reruns_planned = False
        self.force = False       # set by the stuck-queue watchdog
        self.target = None
        self.projects = []

    # ---- discovery + planning (first ready machine of each OS)
    def discover(self, m):
        with self.lock:
            if m.os in self.listing or m.os in self.disc_busy:
                return
            self.disc_busy.add(m.os)
        try:
            self._discover(m)
        finally:
            with self.lock:
                self.disc_busy.discard(m.os)

    def _discover(self, m):
        t0 = now()
        projects = [os.path.basename(p)[:-len(".csproj")] for p in self.test_projects]
        if self.args.projects:
            want = set(self.args.projects.split(","))
            projects = [p for p in projects if p in want or short(p) in want]
        jids = []
        for p in projects:
            jid = "list-%s-%s" % (m.os, short(p))
            m.start_job(jid, [m.dotnet(), "test", "glob:" + m.test_dll(p), "--list-tests"], m.snapdir + "/src", 600)
            jids.append((p, jid))
        listing = {}
        deadline = now() + 900
        pending = dict(jids)
        while pending and now() < deadline:
            time.sleep(2)
            st = m.status()["jobs"]
            for p, jid in list(pending.items()):
                s = st.get(jid)
                if s and s["state"] in ("done", "lost"):
                    d = m.fetch(jid)
                    txt = open(os.path.join(d, "console.log"), encoding="utf-8", errors="replace").read()
                    listing[p] = parse_list(txt)
                    if not listing[p]:
                        m.L("WARNING: no tests listed for %s (rc=%s): %s" % (p, s.get("rc"), txt.strip()[-300:]))
                    del pending[p]
        with self.lock:
            self.listing[m.os] = listing
            self.listing_from[m.os] = m.name
            json.dump(listing, open(os.path.join(self.out, "listing-%s.json" % m.os), "w"), indent=0)
            m.L("listed %d tests in %d projects in %.0fs" % (sum(len(v) for v in listing.values()), len(listing), now() - t0))
            if not self.planned.is_set():
                self.projects = projects
                self.plan_os = m.os
                self.make_plan(listing)
            else:
                self.add_unplanned(m.os, listing)
                self.add_every_os(m.os, listing)

    def make_plan(self, listing):
        timings = load_timings([os.path.join(HERE, "timings.json"), os.path.join(self.root, "timings.json")] + (self.args.timings or []))
        slots = sum(m.slots for m in self.machines if m.state not in ("failed",)) or 1
        self.shards, self.target = plan_shards(listing, timings, self.suite, slots, self.projects)
        self.queue = sorted(self.shards, key=lambda s: -s.est)
        json.dump([{"id": s.id, "project": s.project, "classes": s.classes, "est": round(s.est, 1), "lock": s.lock,
                    "prefer_os": s.prefer_os, "needs": sorted(s.needs)} for s in self.shards], open(os.path.join(self.out, "plan.json"), "w"), indent=1)
        log("plan: %d shards, target %.0fs/shard, %d slots, estimated work %s (history seconds)"
            % (len(self.shards), self.target, slots, fmt_secs(sum(s.est for s in self.shards))), self.out)
        self.planned.set()

    def add_every_os(self, os_name, listing):
        """Classes whose result depends on the OS (goldens of the DI container, routes, inventories: suite.json
        "every_os") run once on EVERY OS that takes part, not only wherever their shard happens to land. Called when a
        second (third...) OS has listed its tests; the first such call adds the planning OS as well."""
        eo = self.suite.get("every_os")
        if not eo:
            return
        rx = re.compile(eo["classes"])
        timings = load_timings([os.path.join(HERE, "timings.json"), os.path.join(self.root, "timings.json")] + (self.args.timings or []))
        targets = [os_name]
        if not self.every_os_done:
            targets.insert(0, self.plan_os)
        added = []
        for o in targets:
            if o in self.every_os_done:
                continue
            self.every_os_done.add(o)
            lst = self.listing.get(o) or listing
            for proj in self.projects:
                cls = sorted({class_of(n) for n in lst.get(proj) or [] if rx.search(class_of(n).rsplit(".", 1)[-1])})
                if cls:
                    est = sum(timings.get(proj + "|" + c, 2.0) for c in cls)
                    added.append(Shard("%s#every-%s" % (short(proj), o), proj, cls, est, make_filter(cls), only_os=[o],
                                       note="OS-dependent classes, once on every OS"))
        if added:
            log("OS-dependent classes once more on %s: %s" % (", ".join(targets), ", ".join(s_.id for s_ in added)), self.out)
            self.shards += added
            self.queue += added
            self.queue.sort(key=lambda s_: -s_.est)

    def add_unplanned(self, os_name, listing):
        planned = {}
        for s in self.shards:
            if s.kind == "test":
                planned.setdefault(s.project, set()).update(s.classes or ["*"])
        extra = []
        for p, names in listing.items():
            have = planned.get(p, set())
            if "*" in have:
                continue
            miss = sorted({class_of(n) for n in names} - have)
            if miss:
                sh = Shard("%s#%s-extra" % (short(p), os_name), p, miss, len(miss) * 2.0, make_filter(miss), only_os=[os_name],
                           note="classes only %s lists" % os_name)
                extra.append(sh)
        if extra:
            log("%d extra shards for classes only %s lists: %s" % (len(extra), os_name, ", ".join(s.id for s in extra)), self.out)
            self.shards += extra
            self.queue += extra
            self.queue.sort(key=lambda s: -s.est)

    # ---- the queue
    def eligible(self, s, m, locks, alive_os):
        return self.why_not(s, m, locks, alive_os) is None

    def why_not(self, s, m, locks, alive_os):
        """None when machine m may run shard s now, otherwise the rule that says no."""
        if s.only_os and m.os not in s.only_os:
            return "only_os %s" % s.only_os
        if self.force:
            return ("lock %s" % s.lock) if (s.lock and s.lock in locks) else None
        if s.prefer_os and m.os not in s.prefer_os and any(o in alive_os for o in s.prefer_os):
            return "prefer_os %s" % s.prefer_os
        if s.lock and s.lock in locks:
            return "lock %s" % s.lock
        if s.needs and not s.needs <= m.caps() and any(s.needs <= x.caps() for x in self.machines
                                                       if x.state in ("ready", "preparing", "new")):
            return "needs %s" % sorted(s.needs)
        if m.name in s.avoid and any(x is not m and x.state == "ready" and x.name not in s.avoid
                                     and (not s.only_os or x.os in s.only_os) for x in self.machines):
            return "avoid"
        if any(rx.search(s.id) for rx in m.excluded):
            return "excluded"
        return None

    def take(self, m):
        """The next shard for machine m. Fast machines take the longest shard, a machine much slower than the fastest
        one takes the shortest (so no long shard ends up last on a slow box). With the queue empty, a fast machine with
        a free slot duplicates a shard that a much slower machine is still running when it would finish it sooner
        (first result wins, the other attempt is stopped)."""
        with self.lock:
            locks = {self.jobs[j]["shard"].lock for j in m.running if self.jobs[j]["shard"].lock}
            alive_os = {x.os for x in self.machines if x.state in ("ready", "preparing", "new")}
            ready = [x for x in self.machines if x.state == "ready"]
            fastest = min([x.speed for x in ready] or [m.speed])
            slow = m.speed > 1.8 * fastest and not self.force
            order = range(len(self.queue) - 1, -1, -1) if slow else range(len(self.queue))
            drain = None
            fast = []
            if slow:
                # when would the fast machines empty the queue without this one? a slow machine takes only what it can
                # finish before that, otherwise it would be the last one running
                fast = [x for x in ready if x.speed <= 1.8 * fastest]
                cap = sum(x.slots / max(0.1, x.speed) for x in fast) or 1.0
                drain = sum(q.est for q in self.queue) / cap
            for i in order:
                q_ = self.queue[i]
                if self.eligible(q_, m, locks, alive_os):
                    # the drain rule only holds back what a fast machine could run as well
                    fast_can = any((not q_.only_os or x.os in q_.only_os) and (not q_.needs or q_.needs <= x.caps())
                                   and not (q_.prefer_os and x.os not in q_.prefer_os) for x in fast)
                    if drain is not None and fast_can and q_.est * m.speed > drain:
                        m.refusal = "%s: drain (%.0fs > %.0fs)" % (q_.id, q_.est * m.speed, drain)
                        continue
                    return self.queue.pop(i)
                elif i == (order[0] if len(order) else -1):
                    m.refusal = "%s: %s" % (q_.id, self.why_not(q_, m, locks, alive_os))
            if slow or not int(getattr(self.args, "backup", 1)):
                return None
            best = None
            t = now()
            for x in ready:
                if x is m:
                    continue
                for jid, (sh, t0) in x.running.items():
                    if sh.done or len([j for j in sh.attempts if self.jobs[j].get("end") is None and not self.jobs[j].get("lost")]) > 1:
                        continue
                    if not self.eligible(sh, m, locks, alive_os) or m.name in sh.avoid:
                        continue
                    here = t + sh.est * m.speed
                    there = t0 + sh.est * x.speed
                    if there < t:  # overdue there: assume it needs a good part of its estimate again
                        there = t + max(30.0, 0.3 * sh.est * x.speed)
                    gain = (there - here) if x.speed >= 1.3 * m.speed else -1.0
                    # whatever the learned speeds say: it has run there longer than ALL of it would take here
                    if t - t0 > sh.est * m.speed + 60:
                        gain = max(gain, 31.0)
                    if gain > 30 and (best is None or gain > best[0]):
                        best = (gain, sh, x)
            if best:
                log("backup: %s also runs %s (%s would need ~%.0fs more)" % (m.name, best[1].id, best[2].name, best[0]), self.out)
                return best[1]
            return None

    def requeue(self, shard, why, avoid=None):
        with self.lock:
            if shard.done:
                return
            if any(self.jobs[j].get("end") is None and not self.jobs[j].get("lost") for j in shard.attempts
                   if self.jobs[j]["machine"].running.get(j)):
                return  # another attempt (a backup) is still running: it will finish the shard
            if avoid:
                shard.avoid.add(avoid)
            if shard not in self.queue:
                self.queue.append(shard)
                self.queue.sort(key=lambda s: -s.est)
            log("re-queued %s (%s)" % (shard.id, why), self.out)

    def all_done(self):
        with self.lock:
            return (self.planned.is_set() and not self.queue and all(s.done or s.unrunnable for s in self.shards)
                    and not any(m.running for m in self.machines))

    def new_jid(self, shard):
        with self.lock:
            self.job_seq += 1
            return "%03d-%s" % (self.job_seq, shard.id.replace("#", "_"))

    # ---- a job finished: read its TRX, decide
    def complete(self, m, jid, st):
        shard = self.jobs[jid]["shard"]
        try:
            d = m.fetch(jid)
        except Exception as e:
            m.L("fetch %s failed: %s" % (jid, e))
            d = None
        rows = []
        if d:
            for root, _, files in os.walk(d):
                for fn in files:
                    if fn.endswith(".trx"):
                        try:
                            rows += parse_trx(os.path.join(root, fn))
                        except ET.ParseError as e:
                            m.L("bad trx %s: %s" % (fn, e))
        listed = self.expected(shard, m.os)
        problems, _ = check_run_results(rows, listed, st, rc=st.get("rc"))
        summ = st.get("summary") or {}
        if not problems and shard.kind == "test" and shard.est >= 20 and st.get("secs"):
            m.speed = 0.7 * m.speed + 0.3 * (float(st["secs"]) / shard.est)
        rec = self.jobs[jid]
        rec.update({"end": now(), "secs": st.get("secs"), "rc": st.get("rc"), "rows": rows, "problems": problems, "summary": summ,
                    "dir": d, "leftovers": st.get("leftovers")})
        failed = sum(1 for r in rows if r["outcome"] == "Failed")
        m.L("%s %s in %ss: %s%s" % (jid, "OK" if not problems else "INCOMPLETE", st.get("secs"),
            "%d results, %d failed" % (len(rows), failed), ("; " + "; ".join(problems)) if problems else ""))
        with self.lock:
            if shard.done:
                rec["superseded"] = True
                return
            retries = sum(1 for j in shard.attempts if self.jobs.get(j, {}).get("problems"))
            others = [j for j in shard.attempts if j != jid and self.jobs[j].get("end") is None and not self.jobs[j].get("lost")]
            if problems and others:
                rec["superseded"] = True  # another attempt (a backup) is still running: let it finish
                return
            if problems and "stopped" not in problems and retries <= int(self.args.retries):
                rec["superseded"] = True
                self.requeue(shard, "; ".join(problems), avoid=m.name)
                return
            if problems and "stopped" in problems:
                rec["superseded"] = True
                return
            shard.done = True
            shard.result = jid
            # stop other attempts of the same shard still running somewhere
            for j in shard.attempts:
                if j != jid and self.jobs[j].get("end") is None:
                    other = self.jobs[j]["machine"]
                    try:
                        other.t.agent_json(other.workdir, ["stop", other.jobdir(j)], timeout=60)
                    except Exception:
                        pass

    def expected(self, shard, os_name):
        lst = self.listing.get(os_name) or next(iter(self.listing.values()), {})
        names = lst.get(shard.project) or []
        if shard.kind == "rerun":
            return {}
        want = set(shard.classes)
        out = {}
        for n in names:
            c = class_of(n)
            if not want or c in want:
                out[c] = out.get(c, 0) + 1
        return out

    # ---- reruns of failed tests
    def plan_reruns(self):
        with self.lock:
            if self.reruns_planned or not int(self.args.rerun_failed):
                self.reruns_planned = True
                return False
            self.reruns_planned = True
            by_proj = {}
            for s in self.shards:
                if not s.done or s.kind != "test":
                    continue
                rec = self.jobs[s.result]
                m = rec["machine"]
                for r in rec["rows"]:
                    if r["outcome"] == "Failed" and not m.known_reason(r["name"], r["message"]):
                        by_proj.setdefault((s.project, m.name), set()).add(r["name"].split("(", 1)[0])
            added = []
            for (p, mname), names in sorted(by_proj.items()):
                names = sorted(names)
                for i in range(0, len(names), 40):
                    part = names[i:i + 40]
                    filt = "|".join("FullyQualifiedName=%s" % n for n in part)
                    mos = next((x.os for x in self.machines if x.name == mname), None)
                    sh = Shard("%s#rerun%02d" % (short(p), len(added) + 1), p, [], 30.0 + 5 * len(part), filt, kind="rerun",
                               note="re-run of %d failed test(s) first seen on %s" % (len(part), mname),
                               lock="rerun", only_os=[mos] if mos else None)
                    sh.avoid.add(mname)
                    added.append(sh)
            if added:
                self.shards += added
                self.queue += added
                log("re-running failed tests: %d shard(s)" % len(added), self.out)
            return bool(added)


def known_reason(self, name, message=""):
    for rx, mrx, why in self.known:
        if rx.search(name) and (mrx is None or mrx.search(message or "")):
            return why or "known environment failure"
    return None


Machine.known_reason = known_reason


# ============================================================================================================ worker

def machine_worker(run, m):
    poll = float(run.mcfg.get("poll_secs", 6))
    dead_after = float(run.mcfg.get("dead_after_secs", 120))
    retry_every = float(m.cfg.get("reprobe_secs", run.mcfg.get("reprobe_secs", 90)))
    next_try = 0
    while not run.finished.is_set():
        if m.paused():
            if m.state != "paused":
                m.L("PAUSE in force: stopping my jobs there, starting nothing new")
                stop_all(run, m, "paused")
                m.prev_state = m.state
                m.state = "paused"
            time.sleep(poll)
            continue
        if m.state == "paused":
            m.L("PAUSE lifted: continuing")
            m.state = getattr(m, "prev_state", "new") if getattr(m, "prev_state", "new") == "ready" else "new"
        if m.state in ("new", "dead", "failed"):
            if now() < next_try:
                time.sleep(1)
                continue
            try:
                m.prepare()
                m.last_ok = now()
            except Exception as e:
                m.L("not used now: %s" % e)
                m.state = "dead" if m.state in ("preparing", "dead") else "failed"
                if "build failed" in str(e) or "no .NET SDK" in str(e):
                    m.state = "failed"
                    m.notes.append(str(e))
                    return
                next_try = now() + retry_every
                continue
            if m.os not in run.listing:
                try:
                    run.discover(m)
                except Exception as e:
                    m.L("discovery failed: %s" % e)
        if not run.planned.is_set():
            time.sleep(1)
            continue
        if m.os not in run.listing and m.os not in run.disc_busy:
            try:
                run.discover(m)
            except Exception as e:
                m.L("discovery failed: %s" % e)
        # status
        try:
            st = m.status()
            m.last_ok = now()
        except Exception as e:
            if now() - m.last_ok > dead_after:
                m.L("not answering for %.0fs (%s): re-queueing %d running shard(s)" % (now() - m.last_ok, e, len(m.running)))
                for jid, (shard, _) in list(m.running.items()):
                    run.jobs[jid]["lost"] = True
                    run.requeue(shard, "machine %s stopped answering" % m.name, avoid=m.name)
                m.running.clear()
                m.state = "dead"
                next_try = now() + retry_every
            time.sleep(poll)
            continue
        # a job re-queued while this machine did not answer may still run there: stop it (own PIDs), its shard runs elsewhere
        for jid, s in st["jobs"].items():
            if (s["state"] == "running" and jid not in m.running and run.jobs.get(jid, {}).get("lost")
                    and not run.jobs[jid].get("stale_stopped")):
                run.jobs[jid]["stale_stopped"] = True
                try:
                    m.t.agent_json(m.workdir, ["stop", m.jobdir(jid)], timeout=60)
                    m.L("stopped stale job %s (re-queued while %s did not answer)" % (jid, m.name))
                except Exception as e:
                    m.L("could not stop stale job %s: %s" % (jid, e))
        for jid, (shard, t_start) in list(m.running.items()):
            s = st["jobs"].get(jid)
            if s is None:
                continue
            if s["state"] == "done":
                del m.running[jid]
                m.busy += (s.get("secs") or 0)
                m.last_end = now()
                m.jobs_done += 1
                run.complete(m, jid, s)
            elif s["state"] == "lost":
                del m.running[jid]
                run.jobs[jid]["lost"] = True
                try:  # its wrapper is gone: stop whatever of its process group is left (own PIDs)
                    m.t.agent_json(m.workdir, ["stop", m.jobdir(jid)], timeout=60)
                except Exception:
                    pass
                run.requeue(shard, "%s lost on %s (no heartbeat)" % (jid, m.name), avoid=m.name)
        if run.all_done():
            if not run.reruns_planned and run.plan_reruns():
                continue
            if run.all_done():
                run.finished.set()
                break
        # load guard: a busy machine (the release roll-out has priority) gets fewer new shards
        max_load = m.cfg.get("max_load")
        if max_load and st.get("load") and st["load"][0] > float(max_load):
            time.sleep(poll)
            continue
        min_free = float(m.cfg.get("min_free_gb", 0))
        free_gb = (st.get("mem_avail") or 0) / 2 ** 30
        if min_free and st.get("mem_avail") and free_gb < min_free:
            if not getattr(m, "mem_note", False):
                m.L("only %.1f GB free (< %.1f): starting nothing new until it frees" % (free_gb, min_free))
                m.mem_note = True
            time.sleep(poll)
            continue
        m.mem_note = False
        started = 0
        while len(m.running) < m.slots and started < int(m.cfg.get("start_per_poll", 4)):
            started += 1
            shard = run.take(m)
            if shard is None:
                if run.queue and now() - getattr(m, "refusal_logged", 0) > 60 and getattr(m, "refusal", None):
                    m.refusal_logged = now()
                    m.L("free slot, %d queued, took none: %s" % (len(run.queue), m.refusal))
                break
            jid = run.new_jid(shard)
            try:
                start_shard(run, m, shard, jid)
            except Exception as e:
                m.L("could not start %s: %s" % (jid, e))
                run.requeue(shard, "start failed on %s" % m.name)
                break
        time.sleep(poll)
    if m.state == "ready":
        m.state = "done"


def start_shard(run, m, shard, jid):
    pcfg = dict(run.suite.get("defaults") or {})
    pcfg.update((run.suite.get("projects") or {}).get(shard.project, {}))
    jd = m.jobdir(jid)
    dll = m.test_dll(shard.project)
    args = ["--logger", "trx;LogFileName=%s.trx" % jid, "--results-directory", jd + "/trx",
            "--blame-hang-timeout", pcfg.get("hang_timeout", "300s"), "--blame-hang-dump-type", pcfg.get("hang_dump", "none")]
    if shard.filter:
        args = ["--filter", shard.filter] + args
    args += ["--", "xUnit.MaxParallelThreads=%d" % int(pcfg.get("threads", 2))]
    timeout = max(float(pcfg.get("timeout_min", 900)), shard.est * float(pcfg.get("timeout_factor", 4)))
    argv = [m.dotnet(), "test", "glob:" + dll] + args  # the agent resolves the target framework folder
    with run.lock:
        run.jobs[jid] = {"shard": shard, "machine": m, "start": now(), "end": None}
        shard.attempts.append(jid)
    # container mode (machine "container": {...}): every shard except the network ones (a lock such as mDNS) and the ones
    # that need a host capability (node is not in the SDK image)
    in_container = bool(m.cfg.get("container")) and not shard.lock and not shard.needs
    m.start_job(jid, argv, m.snapdir + "/src", timeout, container=in_container)
    run.jobs[jid]["container"] = in_container
    m.running[jid] = (shard, now())
    if m.first_start is None:
        m.first_start = now()


def stop_all(run, m, why):
    for jid, (shard, _) in list(m.running.items()):
        try:
            m.t.agent_json(m.workdir, ["stop", m.jobdir(jid)], timeout=60)
        except Exception as e:
            m.L("stop %s failed: %s" % (jid, e))
        run.jobs[jid]["lost"] = True
        run.requeue(shard, "%s on %s" % (why, m.name))
    m.running.clear()


# ============================================================================================================== report

def build_report(run):
    out = run.out
    projects = {}
    classes = {}
    failures = []
    env_fail = []
    flaky = []
    reruns = {}
    per_machine = {m.name: {"tests": 0, "shards": 0, "failed": 0} for m in run.machines}
    timings = {"classes": {}}
    for s in run.shards:
        if not s.done:
            continue
        rec = run.jobs[s.result]
        m = rec["machine"]
        if s.kind == "rerun":
            for r in rec["rows"]:
                reruns.setdefault(r["name"], []).append((r["outcome"], m.name))
            continue
        per_machine[m.name]["shards"] += 1
        per_machine[m.name]["tests"] += len(rec["rows"])
        p = projects.setdefault(s.project, {"passed": 0, "failed": 0, "skipped": 0, "total": 0, "listed": 0, "shards": 0, "machines": set()})
        p["shards"] += 1
        p["machines"].add("%s(%s)" % (m.name, m.os))
        for r in rec["rows"]:
            p["total"] += 1
            o = r["outcome"]
            if o == "Passed":
                p["passed"] += 1
            elif o == "Failed":
                p["failed"] += 1
                why = m.known_reason(r["name"], r["message"])
                (env_fail if why else failures).append({"project": s.project, "test": r["name"], "machine": m.name, "shard": s.id,
                                                        "job": s.result, "message": r["message"], "reason": why})
                per_machine[m.name]["failed"] += 1
            else:
                p["skipped"] += 1
            c = classes.setdefault((s.project, r["cls"]), {"executed": 0, "passed": 0, "failed": 0, "skipped": 0, "machine": m.name, "job": s.result})
            c["executed"] += 1
            c["passed" if o == "Passed" else "failed" if o == "Failed" else "skipped"] += 1
        for c, (span, n) in trx_class_spans(rec["rows"]).items():
            # normalised by the machine's speed so that a slow box does not inflate the plan of the next run
            timings["classes"][s.project + "|" + c] = {"secs": round(span / max(0.2, m.speed), 2), "tests": n, "machine": m.name}
    # listed counts (per OS that listed) and proof of coverage
    for os_name, lst in run.listing.items():
        for proj, names in lst.items():
            cnt = {}
            for n in names:
                cnt[class_of(n)] = cnt.get(class_of(n), 0) + 1
            for c, n in cnt.items():
                e = classes.setdefault((proj, c), {"executed": 0, "passed": 0, "failed": 0, "skipped": 0, "machine": "-", "job": "-"})
                e.setdefault("listed", {})[os_name] = n
    for proj, p in projects.items():
        ran_os = sorted(p["machines"])[0].split("(")[1].rstrip(")")
        lst = run.listing.get(ran_os) or next(iter(run.listing.values()), {})
        p["listed"] = len(lst.get(proj) or [])
    # flaky / reproduced
    real = []
    for f in failures:
        base = f["test"].split("(", 1)[0]
        rr = [x for n, v in reruns.items() if n.split("(", 1)[0] == base for x in v]
        if rr and all(o == "Passed" for o, _ in rr):
            f["rerun"] = "passed on re-run (%s): FLAKY" % ", ".join(sorted({mm for _, mm in rr}))
            flaky.append(f)
        else:
            f["rerun"] = ("failed again on re-run (%s)" % ", ".join(sorted({mm for _, mm in rr}))) if rr else "not re-run"
            real.append(f)
    # coverage: every class of every listed project
    missing = []
    integ = []
    for (proj, c), e in sorted(classes.items()):
        listed = e.get("listed") or {}
        want = max(listed.values()) if listed else 0
        if e["executed"] == 0 or (listed and e["executed"] < min(listed.values())):
            missing.append((proj, c, e["executed"], listed))
        if proj.endswith("Integration.Tests"):
            integ.append((c, listed, e))
    total_wall = (max((m.last_end or 0) for m in run.machines) or now()) - run.t0
    starts = [m.first_start for m in run.machines if m.first_start]
    test_wall = (max((m.last_end or 0) for m in run.machines) - min(starts)) if starts else 0
    rep = {"run": run.run_id, "commit": run.sha, "started": run.t0, "wall": total_wall, "test_wall": test_wall,
           "busy": sum(m.busy for m in run.machines), "machines": [], "projects": {},
           "failures": real, "flaky": flaky, "env_failures": env_fail, "missing_classes": missing,
           "problems": [{"job": j, "shard": r["shard"].id, "machine": r["machine"].name, "problems": r.get("problems")}
                        for j, r in sorted(run.jobs.items()) if r.get("problems")],
           "unfinished": [s.id for s in run.shards if not s.done]}
    for m in run.machines:
        rep["machines"].append({"name": m.name, "os": m.os, "host": (m.info or {}).get("host"), "cpus": (m.info or {}).get("cpus"),
                                "mem_gb": round(((m.info or {}).get("mem_total") or 0) / 2 ** 30), "slots": m.slots, "state": m.state,
                                "build_secs": m.build_secs, "prep_secs": round(m.prep_secs or 0), "speed": round(m.speed, 2),
                                "wall": round((m.last_end - m.first_start) if (m.first_start and m.last_end) else 0),
                                "busy": round(m.busy), "notes": m.notes, **per_machine.get(m.name, {}),
                                "known_env_failures": [rx.pattern + " - " + why for rx, _, why in m.known]})
    for proj, p in sorted(projects.items()):
        rep["projects"][proj] = {k: (sorted(v) if isinstance(v, set) else v) for k, v in p.items()}
    json.dump(rep, open(os.path.join(out, "report.json"), "w", encoding="utf-8"), indent=1, default=str)
    json.dump(timings, open(os.path.join(out, "timings.json"), "w"), indent=0)
    # integration class table
    with open(os.path.join(out, "integration-classes.tsv"), "w", encoding="utf-8") as f:
        f.write("class\tlisted\texecuted\tpassed\tfailed\tskipped\tmachine\tjob\n")
        for c, listed, e in integ:
            f.write("%s\t%s\t%d\t%d\t%d\t%d\t%s\t%s\n" % (c, ",".join("%s:%d" % kv for kv in sorted(listed.items())), e["executed"],
                                                          e["passed"], e["failed"], e["skipped"], e["machine"], e["job"]))
    md = render_md(run, rep, integ)
    open(os.path.join(out, "report.md"), "w", encoding="utf-8").write(md)
    return rep


def render_md(run, rep, integ):
    L = []
    tot = {k: sum(p[k] for p in rep["projects"].values()) for k in ("passed", "failed", "skipped", "total", "listed")}
    verdict = "GREEN" if not rep["failures"] and not rep["missing_classes"] and not rep["unfinished"] else "RED"
    L.append("# Distributed test run %s - %s" % (rep["run"], verdict))
    L.append("")
    L.append("Commit `%s`, started %s, wall time **%s** (snapshot, builds and tests; the tests alone %s) for %d tests on %d machine(s); "
             "summed shard time %s." % (
        rep["commit"][:12], datetime.datetime.fromtimestamp(rep["started"]).strftime("%Y-%m-%d %H:%M"), fmt_secs(rep["wall"]),
        fmt_secs(rep["test_wall"]), tot["total"], sum(1 for m in rep["machines"] if m["shards"]), fmt_secs(rep["busy"])))
    L.append("")
    L.append("Totals: %d passed, %d failed (%d real, %d flaky, %d known environment), %d skipped; listed %d." % (
        tot["passed"], tot["failed"], len(rep["failures"]), len(rep["flaky"]), len(rep["env_failures"]), tot["skipped"], tot["listed"]))
    if rep["unfinished"]:
        L.append("")
        L.append("**UNFINISHED shards:** " + ", ".join(rep["unfinished"]))
    L.append("")
    L.append("## Machines")
    L.append("")
    L.append("| machine | os | cpus | RAM GB | slots | build s | shards | tests | busy | wall | state |")
    L.append("|---|---|---|---|---|---|---|---|---|---|---|")
    for m in rep["machines"]:
        L.append("| %s | %s | %s | %s | %s | %s | %s | %s | %s | %s | %s |" % (m["name"], m["os"], m["cpus"], m["mem_gb"], m["slots"],
                 m["build_secs"], m["shards"], m["tests"], fmt_secs(m["busy"]), fmt_secs(m["wall"]), m["state"]))
    for m in rep["machines"]:
        for n in m["notes"]:
            L.append("- %s: %s" % (m["name"], n))
    L.append("")
    L.append("## Projects")
    L.append("")
    L.append("| project | listed | total | passed | failed | skipped | shards | ran on |")
    L.append("|---|---|---|---|---|---|---|---|")
    for proj, p in rep["projects"].items():
        L.append("| %s | %d | %d | %d | %d | %d | %d | %s |" % (short(proj), p["listed"], p["total"], p["passed"], p["failed"], p["skipped"],
                                                                p["shards"], ", ".join(p["machines"])))
    L.append("")
    L.append("## Failures")
    L.append("")
    if not rep["failures"]:
        L.append("No real failures.")
    for f in rep["failures"]:
        L.append("- **%s** (%s, %s, job %s): %s  \n  %s" % (f["test"], short(f["project"]), f["machine"], f["job"], f["rerun"],
                                                            (f["message"] or "").splitlines()[0][:300] if f["message"] else ""))
    if rep["flaky"]:
        L.append("")
        L.append("### Flaky (failed once, passed on re-run)")
        for f in rep["flaky"]:
            L.append("- %s (%s, %s): %s" % (f["test"], f["machine"], f["job"], (f["message"] or "").splitlines()[0][:200] if f["message"] else ""))
    L.append("")
    L.append("### Known environment failures (by machine)")
    L.append("")
    if not rep["env_failures"]:
        L.append("None.")
    by_m = {}
    for f in rep["env_failures"]:
        by_m.setdefault(f["machine"], []).append(f)
    for mn, fs in sorted(by_m.items()):
        L.append("- **%s**: %d" % (mn, len(fs)))
        for f in fs:
            L.append("  - %s - %s" % (f["test"], f["reason"]))
    L.append("")
    L.append("## Coverage")
    L.append("")
    n_int = len(integ)
    ran = sum(1 for c, listed, e in integ if e["executed"] > 0)
    L.append("Integration: %d of %d listed classes ran (table: integration-classes.tsv)." % (ran, n_int))
    if rep["missing_classes"]:
        L.append("")
        L.append("**Classes that did not run or ran fewer tests than listed:**")
        for proj, c, ex, listed in rep["missing_classes"]:
            L.append("- %s %s: executed %d, listed %s" % (short(proj), c, ex, listed))
    else:
        L.append("Every listed class of every project ran at least as many tests as listed.")
    if rep["problems"]:
        L.append("")
        L.append("## Shard problems (aborted / re-queued / incomplete attempts)")
        for p in rep["problems"]:
            L.append("- %s %s on %s: %s" % (p["job"], p["shard"], p["machine"], "; ".join(p["problems"])))
    L.append("")
    return "\n".join(L)


# ================================================================================================================ main

def cmd_run(args):
    global PROGRESS
    mcfg = json.load(open(args.machines, encoding="utf-8"))
    suite = json.load(open(args.suite or os.path.join(HERE, "suite.json"), encoding="utf-8"))
    PROGRESS = mcfg.get("progress_log")
    args.repo = args.repo or mcfg.get("repo") or os.path.abspath(os.path.join(HERE, "..", ".."))
    run = Run(args, mcfg, suite)
    only = set(args.only.split(",")) if args.only else None
    for mc in mcfg["machines"]:
        if mc.get("disabled") or (only and mc["name"] not in only):
            continue
        if args.slots and ":" in args.slots:
            for part in args.slots.split(","):
                n, v = part.split(":")
                if n == mc["name"]:
                    mc = dict(mc, slots=int(v))
        run.machines.append(Machine(mc, run))
    log("run %s: commit %s, machines %s -> %s" % (run.run_id, run.sha[:12], [m.name for m in run.machines], run.out), run.out)
    run.snapshot, run.snap_key, run.test_projects = make_snapshot(run.repo, run.sha, suite, os.path.join(run.root, "snap"))
    log("snapshot %s (%.1f MB)" % (run.snapshot, os.path.getsize(run.snapshot) / 2 ** 20), run.out)
    threads = [threading.Thread(target=machine_worker, args=(run, m), daemon=True, name=m.name) for m in run.machines]
    for t in threads:
        t.start()
    deadline = now() + float(args.max_hours) * 3600
    last_note = 0
    idle_since = None
    while not run.finished.is_set():
        time.sleep(2)
        if not any(t.is_alive() for t in threads) and not run.finished.is_set():
            log("no machine worker left", run.out)
            break
        if all(m.state in ("dead", "failed") for m in run.machines) and now() - run.t0 > 600:
            log("no machine answers for 10 min: stopping", run.out)
            break
        if now() > deadline:
            log("max time reached: stopping", run.out)
            break
        with run.lock:
            idle = (run.planned.is_set() and run.queue and not any(m.running for m in run.machines)
                    and any(m.state == "ready" for m in run.machines))
        idle_since = (idle_since or now()) if idle else None
        if idle_since and now() - idle_since > 300 and run.force:
            with run.lock:
                for s_ in run.queue:
                    s_.unrunnable = True
                log("no live machine can run %s: left UNFINISHED" % ", ".join(s_.id for s_ in run.queue), run.out)
                run.queue = []
            idle_since = None
        if idle_since and now() - idle_since > 45 and not run.force:
            run.force = True
            log("queue stuck for 45 s with nothing running: soft rules (slow-machine drain, avoid, prefer_os) off", run.out)
        if now() - last_note > 60 and run.planned.is_set():
            last_note = now()
            with run.lock:
                done = sum(1 for s in run.shards if s.done)
                running = sum(len(m.running) for m in run.machines)
                log("progress: %d/%d shards done, %d running, %d queued; %s" % (done, len(run.shards), running, len(run.queue),
                    ", ".join("%s:%s/%d" % (m.name, m.state, len(m.running)) for m in run.machines)), run.out)
    run.finished.set()
    for m in run.machines:
        if m.running:
            stop_all(run, m, "dispatcher ends")
    rep = build_report(run)
    # keep the newest timings next to the runs for the next plan
    try:
        old = json.load(open(os.path.join(run.root, "timings.json"))) if os.path.exists(os.path.join(run.root, "timings.json")) else {"classes": {}}
        new = json.load(open(os.path.join(run.out, "timings.json")))
        old["classes"].update(new["classes"])
        json.dump(old, open(os.path.join(run.root, "timings.json"), "w"), indent=0)
    except Exception as e:
        log("timings not saved: %s" % e, run.out)
    log("DONE %s: wall %s, %d failures (%d known env), %d missing classes, %d unfinished -> %s" % (
        run.run_id, fmt_secs(rep["wall"]), len(rep["failures"]), len(rep["env_failures"]), len(rep["missing_classes"]),
        len(rep["unfinished"]), os.path.join(run.out, "report.md")), run.out)
    return 0 if not rep["failures"] and not rep["missing_classes"] and not rep["unfinished"] else 1


def cmd_probe(args):
    mcfg = json.load(open(args.machines, encoding="utf-8"))
    for mc in mcfg["machines"]:
        t = Transport(mc)
        ok = t.resolve()
        print("%-8s %s" % (mc["name"], ("reachable at %s" % (t.host or "local")) if ok else "NOT reachable"))


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd")
    r = sub.add_parser("run")
    r.add_argument("--machines", required=True)
    r.add_argument("--suite")
    r.add_argument("--repo")
    r.add_argument("--commit", default="HEAD")
    r.add_argument("--out")
    r.add_argument("--run-id")
    r.add_argument("--only", help="comma list of machine names")
    r.add_argument("--slots", help="override slots: NAME:N,NAME:N")
    r.add_argument("--projects", help="comma list of projects (full or short names)")
    r.add_argument("--timings", action="append", help="extra timings.json files")
    r.add_argument("--retries", default=1)
    r.add_argument("--backup", default=1, help="1 = a fast idle machine duplicates a slow machine's last shards")
    r.add_argument("--rerun-failed", default=1)
    r.add_argument("--max-hours", default=4)
    r.add_argument("--simulate-outage", help="test hook: NAME:start_s:length_s - the machine 'stops answering' then")
    r.add_argument("--simulate-pause", help="test hook: NAME:start_s:length_s - as if PAUSE-NAME existed then")
    p = sub.add_parser("probe")
    p.add_argument("--machines", required=True)
    a = ap.parse_args()
    if a.cmd == "run":
        sys.exit(cmd_run(a))
    if a.cmd == "probe":
        cmd_probe(a)
        return
    ap.print_help()


if __name__ == "__main__":
    main()
