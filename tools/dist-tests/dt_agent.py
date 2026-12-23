#!/usr/bin/env python3
"""Worker side of the distributed test run (tools/dist-tests). Runs on every test machine; stdlib only, Python 3.8+.

The dispatcher (dist_tests.py) copies this file into the machine's work folder and calls it over SSH (or locally). Every
command prints ONE line of JSON on stdout (except `pack`, which writes a .tar.gz to stdout).

  info                                    cores, memory, load, free disk, dotnet SDKs, node, docker, git
  unpack <snapdir>                        extract <snapdir>/src.tar.gz into <snapdir>/src (once)
  start                                   read a job (JSON) from stdin and run it detached; prints the wrapper pid
  status <rundir>                         state of every job under <rundir>
  stop <jobdir>                           stop one job: its own process group / process tree, by PID
  pack <jobdir>                           .tar.gz of the job's results (TRX, console log, state) on stdout
  wrap <jobdir>                           (internal) the detached wrapper that runs one job

A job is a folder with job.json: {"argv": [...], "cwd": "...", "env": {...}, "timeout": seconds, "tmp": "..."}.
The wrapper writes pid.json, a heartbeat file every few seconds, console.log, and done.json at the end. A job whose
heartbeat stopped without done.json is "lost" (the machine slept or rebooted) and is run again elsewhere by the dispatcher.
Only processes this wrapper started are ever stopped: the job runs in its own process group (POSIX) / its own process
tree (Windows), and the cleanup kills exactly those PIDs.
"""
import glob
import io
import json
import os
import platform
import re
import shutil
import signal
import subprocess
import sys
import tarfile
import threading
import time

IS_WIN = os.name == "nt"
HEARTBEAT_EVERY = 5


def out(obj):
    sys.stdout.write(json.dumps(obj) + "\n")
    sys.stdout.flush()


def expand(p):
    return os.path.abspath(os.path.expanduser(p))


def read_json(path, default=None):
    try:
        with open(path, encoding="utf-8") as f:
            return json.load(f)
    except (OSError, ValueError):
        return default


def write_json(path, obj):
    # written in place (no temp file + rename); a reader that catches it half-written gets None and asks again
    with open(path, "w", encoding="utf-8") as f:
        f.write(json.dumps(obj))


# ---------------------------------------------------------------------------------------------------------------- info

def mem_info():
    total = avail = None
    try:
        if sys.platform.startswith("linux"):
            vals = {}
            with open("/proc/meminfo") as f:
                for line in f:
                    k, v = line.split(":", 1)
                    vals[k] = int(v.split()[0]) * 1024
            total, avail = vals.get("MemTotal"), vals.get("MemAvailable")
        elif sys.platform == "darwin":
            total = int(subprocess.check_output(["sysctl", "-n", "hw.memsize"]).strip())
            vm = subprocess.check_output(["vm_stat"]).decode()
            page = int(re.search(r"page size of (\d+)", vm).group(1))
            pages = dict((m.group(1), int(m.group(2))) for m in re.finditer(r"Pages ([a-z ]+):\s+(\d+)", vm))
            avail = (pages.get("free", 0) + pages.get("inactive", 0) + pages.get("speculative", 0)) * page
        elif IS_WIN:
            import ctypes

            class MS(ctypes.Structure):
                _fields_ = [("l", ctypes.c_ulong), ("load", ctypes.c_ulong), ("total", ctypes.c_ulonglong),
                            ("avail", ctypes.c_ulonglong), ("tp", ctypes.c_ulonglong), ("ap", ctypes.c_ulonglong),
                            ("tv", ctypes.c_ulonglong), ("av", ctypes.c_ulonglong), ("ae", ctypes.c_ulonglong)]
            ms = MS()
            ms.l = ctypes.sizeof(MS)
            ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(ms))
            total, avail = ms.total, ms.avail
    except Exception:
        pass
    return total, avail


def which_in(name, extra_dirs):
    for d in extra_dirs:
        if not d:
            continue
        for cand in (name, name + ".exe", name + ".cmd"):
            p = os.path.join(expand(d), cand)
            if os.path.isfile(p):
                return p
    return shutil.which(name)


def cmd_info(args):
    dotnet_dir = args[0] if args else ""
    node_dir = args[1] if len(args) > 1 else ""
    total, avail = mem_info()
    load = os.getloadavg() if hasattr(os, "getloadavg") else None
    dotnet = which_in("dotnet", [dotnet_dir])
    sdks = []
    if dotnet:
        try:
            sdks = [l.split()[0] for l in subprocess.check_output([dotnet, "--list-sdks"], timeout=30).decode().splitlines() if l.strip()]
        except Exception as e:
            sdks = ["error: %s" % e]
    node = which_in("node", [node_dir])
    node_ver = None
    if node:
        try:
            node_ver = subprocess.check_output([node, "--version"], timeout=15).decode().strip()
        except Exception:
            node_ver = None
    docker = shutil.which("docker")
    docker_ok = False
    if docker:
        try:
            docker_ok = subprocess.run([docker, "info", "--format", "{{.ServerVersion}}"], stdout=subprocess.DEVNULL,
                                       stderr=subprocess.DEVNULL, timeout=20).returncode == 0
        except Exception:
            docker_ok = False
    cwd = expand(args[2]) if len(args) > 2 else expand("~")
    try:
        du = shutil.disk_usage(cwd if os.path.isdir(cwd) else expand("~"))
        free = du.free
    except OSError:
        free = None
    perf = None
    if sys.platform == "darwin":
        try:
            perf = [int(subprocess.check_output(["sysctl", "-n", "hw.perflevel%d.physicalcpu" % i]).strip()) for i in (0, 1)]
        except Exception:
            perf = None
    out({"host": platform.node(), "os": {"darwin": "macos", "win32": "windows"}.get(sys.platform, "linux"),
         "arch": platform.machine(), "cpus": os.cpu_count(), "perf_cores": perf, "mem_total": total, "mem_avail": avail,
         "load": load, "disk_free": free, "dotnet": dotnet, "sdks": sdks, "node": node, "node_version": node_ver,
         "docker": docker_ok, "git": shutil.which("git"), "python": sys.version.split()[0], "time": time.time()})


# -------------------------------------------------------------------------------------------------------------- unpack

def cmd_unpack(args):
    """unpack <snapdir> <key>: extract <snapdir>/src-<key>.tar.gz over <snapdir>/src unless that key is already there."""
    snap = expand(args[0])
    key = args[1] if len(args) > 1 else ""
    marker = os.path.join(snap, "src.unpacked")
    try:
        have = open(marker).read().strip()
    except OSError:
        have = None
    if have == key:
        out({"ok": True, "already": True})
        return
    tarpath = os.path.join(snap, "src-%s.tar.gz" % key if key else "src.tar.gz")
    if not os.path.exists(tarpath):
        out({"ok": False, "missing": True})
        return
    t = time.time()
    skipped = 0
    with tarfile.open(tarpath) as tf:
        members = []
        for ti in tf.getmembers():
            target = os.path.join(snap, ti.name)
            if ti.name.startswith("/") or ".." in ti.name.split("/"):
                continue
            # an earlier (interrupted) unpack left files: git objects are read-only and content-addressed - keep them
            if ti.isfile() and os.path.exists(target) and not os.access(target, os.W_OK):
                skipped += 1
                continue
            members.append(ti)
        if sys.version_info >= (3, 12):
            tf.extractall(snap, members=members, filter="tar")
        else:
            tf.extractall(snap, members=members)
    with open(marker, "w") as f:
        f.write(key)
    out({"ok": True, "secs": round(time.time() - t, 1), "kept": skipped})


# ---------------------------------------------------------------------------------------------------------- processes

def posix_group_pids(pgid):
    """PIDs whose process group is pgid (ps works on Linux and macOS)."""
    try:
        txt = subprocess.check_output(["ps", "-A", "-o", "pid=,pgid="], timeout=20).decode()
    except Exception:
        return []
    pids = []
    for line in txt.splitlines():
        parts = line.split()
        if len(parts) == 2 and parts[1] == str(pgid) and parts[0] != str(os.getpid()):
            pids.append(int(parts[0]))
    return pids


def kill_job_processes(pid_info, sig_wait=5):
    """Stop the processes of one job by their own PIDs. POSIX: every PID of the job's process group; Windows: the tree."""
    killed = []
    child = pid_info.get("child")
    if not child:
        return killed
    if IS_WIN:
        r = subprocess.run(["taskkill", "/PID", str(child), "/T", "/F"], stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        killed.append({"taskkill": child, "rc": r.returncode})
        return killed
    pgid = pid_info.get("pgid") or child
    pids = posix_group_pids(pgid)
    for p in pids:
        try:
            os.kill(p, signal.SIGTERM)
            killed.append(p)
        except OSError:
            pass
    deadline = time.time() + sig_wait
    while time.time() < deadline and posix_group_pids(pgid):
        time.sleep(0.5)
    for p in posix_group_pids(pgid):
        try:
            os.kill(p, signal.SIGKILL)
        except OSError:
            pass
    return killed


# ---------------------------------------------------------------------------------------------------------------- start

def cmd_start(args):
    job = json.load(sys.stdin)
    jobdir = expand(job["jobdir"])
    if os.path.exists(os.path.join(jobdir, "job.json")):
        # same job id started twice (a retry has its own id): refuse, never overwrite results
        out({"ok": False, "error": "job exists", "jobdir": jobdir})
        return
    os.makedirs(jobdir, exist_ok=True)
    job["jobdir"] = jobdir
    job["cwd"] = expand(job["cwd"])
    if job.get("tmp"):
        job["tmp"] = expand(job["tmp"])
    job["queued_at"] = time.time()
    write_json(os.path.join(jobdir, "job.json"), job)
    me = os.path.abspath(__file__)
    logf = open(os.path.join(jobdir, "wrapper.log"), "ab")
    if IS_WIN:
        flags = 0x00000008 | 0x00000200 | 0x08000000  # DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP | CREATE_NO_WINDOW
        p = subprocess.Popen([sys.executable, "-I", me, "wrap", jobdir], stdin=subprocess.DEVNULL, stdout=logf,
                             stderr=subprocess.STDOUT, creationflags=flags, close_fds=True)
    else:
        p = subprocess.Popen([sys.executable, "-I", me, "wrap", jobdir], stdin=subprocess.DEVNULL, stdout=logf,
                             stderr=subprocess.STDOUT, start_new_session=True, close_fds=True)
    out({"ok": True, "wrapper": p.pid, "jobdir": jobdir})


SUMMARY_RE = re.compile(r"(Passed|Failed)!\s+-\s+Failed:\s+(\d+),\s+Passed:\s+(\d+),\s+Skipped:\s+(\d+),\s+Total:\s+(\d+)")


def summarize_console(path):
    s = {"summary": None, "aborted": 0, "crashed": 0, "no_tests": False, "lines": 0}
    try:
        with open(path, encoding="utf-8", errors="replace") as f:
            txt = f.read()
    except OSError:
        return s
    s["lines"] = txt.count("\n")
    m = None
    for m in SUMMARY_RE.finditer(txt):
        pass
    if m:
        s["summary"] = {"failed": int(m.group(2)), "passed": int(m.group(3)), "skipped": int(m.group(4)), "total": int(m.group(5))}
    s["aborted"] = txt.count("Test Run Aborted") + txt.count("The active test run was aborted")
    s["crashed"] = len(re.findall(r"host process crashed|Test host process exited|testhost.*exited with error", txt, re.I))
    s["no_tests"] = "No test matches the given testcase filter" in txt or "No test is available" in txt
    s["hang"] = len(re.findall(r"blame-hang|hang dump|did not complete within the hang timeout|timed out after", txt, re.I))
    return s


def cmd_wrap(args):
    jobdir = expand(args[0])
    job = read_json(os.path.join(jobdir, "job.json"))
    env = dict(os.environ)
    for k in list(env):
        if k.startswith("BMB_") and k not in (job.get("env") or {}):
            env.pop(k)  # no leftover BMB_* switches from the login environment (BMB_UPDATE_GOLDEN, ...)
    for k, v in (job.get("env") or {}).items():
        if v is None:
            env.pop(k, None)
        else:
            env[k] = os.path.expanduser(v) if isinstance(v, str) and v.startswith("~") else v
    for k in ("PATH_PREPEND",):
        if k in env:
            env["PATH"] = os.pathsep.join(expand(p) for p in env.pop(k).split(os.pathsep) if p) + os.pathsep + env.get("PATH", "")
    if job.get("tmp"):
        os.makedirs(job["tmp"], exist_ok=True)
        for k in ("TMPDIR", "TEMP", "TMP"):
            env[k] = job["tmp"] + (os.sep if k == "TMPDIR" else "")
    hb_path = os.path.join(jobdir, "heartbeat")
    stop_hb = threading.Event()

    def heartbeat():
        while not stop_hb.is_set():
            try:
                with open(hb_path, "w") as f:
                    f.write(str(time.time()))
            except OSError:
                pass
            stop_hb.wait(HEARTBEAT_EVERY)

    threading.Thread(target=heartbeat, daemon=True).start()
    log = open(os.path.join(jobdir, "console.log"), "wb")
    start = time.time()
    argv = []
    for a in job["argv"]:
        if a.startswith("glob:"):
            # "glob:tests/X/bin/Debug/*/X.dll" - the target framework folder differs by OS (net10.0-windows...)
            hits = sorted(glob.glob(os.path.join(job["cwd"], a[5:])), key=os.path.getmtime)
            argv.append(hits[-1] if hits else a[5:])
        else:
            argv.append(os.path.expanduser(a) if a.startswith("~") else a)
    if job.get("container"):
        argv = container_argv(job, argv, env)
    elif job.get("keep_awake") and sys.platform == "darwin" and shutil.which("caffeinate"):
        argv = ["caffeinate", "-i"] + argv  # no idle sleep while this job runs (an assertion, not a setting)
    if IS_WIN:
        p = subprocess.Popen(argv, cwd=job["cwd"], env=env, stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT,
                             creationflags=0x00000200 | 0x08000000)
        pid_info = {"wrapper": os.getpid(), "child": p.pid, "start": start}
    else:
        niceness = int(job.get("nice") or 0)
        p = subprocess.Popen(argv, cwd=job["cwd"], env=env, stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT,
                             start_new_session=True, preexec_fn=(lambda: os.nice(niceness)) if niceness else None)
        pid_info = {"wrapper": os.getpid(), "child": p.pid, "pgid": p.pid, "start": start}
    write_json(os.path.join(jobdir, "pid.json"), pid_info)
    timeout = job.get("timeout") or 7200
    timed_out = False
    try:
        rc = p.wait(timeout=timeout)
    except subprocess.TimeoutExpired:
        timed_out = True
        if job.get("container_name"):
            subprocess.run(["docker", "stop", "-t", "5", job["container_name"]], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        kill_job_processes(pid_info)
        try:
            rc = p.wait(timeout=60)
        except subprocess.TimeoutExpired:
            rc = -9
    end = time.time()
    leftovers = []
    if not IS_WIN:
        leftovers = posix_group_pids(pid_info["pgid"])
        if leftovers:
            kill_job_processes(pid_info, sig_wait=3)
    log.close()
    summ = summarize_console(os.path.join(jobdir, "console.log"))
    stopped = os.path.exists(os.path.join(jobdir, "stop.requested"))
    write_json(os.path.join(jobdir, "done.json"), {"rc": rc, "secs": round(end - start, 1), "start": start, "end": end,
                                                     "timed_out": timed_out, "stopped": stopped, "leftovers": leftovers, **summ})
    stop_hb.set()


# --------------------------------------------------------------------------------------------------------------- status

def job_state(jobdir, now):
    job = read_json(os.path.join(jobdir, "job.json"), {})
    done = read_json(os.path.join(jobdir, "done.json"))
    if done is not None:
        return {"state": "done", **done, "id": job.get("id")}
    try:
        hb = float(open(os.path.join(jobdir, "heartbeat")).read().strip() or 0)
    except (OSError, ValueError):
        hb = 0.0
    queued = job.get("queued_at", 0)
    age = now - (hb or queued)
    pid_info = read_json(os.path.join(jobdir, "pid.json"), {})
    alive = pid_alive(pid_info.get("wrapper")) if pid_info else (now - queued < 120)
    # a heartbeat can be late on a machine under heavy load: the job is lost only when its wrapper is gone too
    if not alive and age > 4 * HEARTBEAT_EVERY:
        return {"state": "lost", "age": round(age), "id": job.get("id")}
    return {"state": "running", "age": round(age), "elapsed": round(now - queued), "id": job.get("id")}


def pid_alive(pid):
    if not pid:
        return False
    if IS_WIN:
        import ctypes
        h = ctypes.windll.kernel32.OpenProcess(0x1000, False, int(pid))  # PROCESS_QUERY_LIMITED_INFORMATION
        if not h:
            return False
        code = ctypes.c_ulong()
        ctypes.windll.kernel32.GetExitCodeProcess(h, ctypes.byref(code))
        ctypes.windll.kernel32.CloseHandle(h)
        return code.value == 259  # STILL_ACTIVE
    try:
        os.kill(int(pid), 0)
        return True
    except ProcessLookupError:
        return False
    except PermissionError:
        return True


def container_name(job):
    return "dt-" + re.sub(r"[^a-zA-Z0-9_.-]", "-", job["id"])[:60] + "-" + str(abs(hash(job["jobdir"])) % 100000)


def container_argv(job, argv, env):
    """Run the job in a throw-away container: own network namespace (no port collisions between shards), CPU and memory
    caps, the snapshot, job and TEMP folders mounted at the same paths, the host user's uid so files stay ours."""
    c = job["container"]
    name = container_name(job)
    job["container_name"] = name
    write_json(os.path.join(job["jobdir"], "container.json"), {"name": name})
    mounts = []
    for d in [expand(c["root"]) if c.get("root") else job["cwd"], job["jobdir"], job.get("tmp")]:
        if d:
            mounts += ["-v", "%s:%s" % (d, d)]
    run = ["docker", "run", "--rm", "--name", name, "--label", c.get("label", "bmb.disttest=1"),
           "--user", "%d:%d" % (os.getuid(), os.getgid()), "-w", job["cwd"]] + mounts
    if c.get("cpus"):
        run += ["--cpus", str(c["cpus"])]
    if c.get("memory"):
        run += ["--memory", str(c["memory"]), "--memory-swap", str(c["memory"])]
    if c.get("network"):
        run += ["--network", c["network"]]
    skip = {"PATH", "HOME", "DOTNET_ROOT", "PATH_PREPEND", "SSH_AUTH_SOCK", "SSH_CONNECTION", "SSH_CLIENT", "SSH_TTY", "LS_COLORS",
            "MAIL", "OLDPWD", "PWD", "SHLVL", "LOGNAME", "USER", "XDG_RUNTIME_DIR", "XDG_SESSION_ID", "DBUS_SESSION_BUS_ADDRESS"}
    for k, v in sorted(env.items()):
        if k in skip or k.startswith(("XDG_", "SSH_")):
            continue
        run += ["-e", "%s=%s" % (k, v)]
    home = job.get("tmp") or job["jobdir"]
    run += ["-e", "HOME=" + home, "-e", "DOTNET_CLI_HOME=" + home, c["image"]]
    inner = list(argv)
    if os.path.basename(inner[0]) in ("dotnet", "dotnet.exe"):
        inner[0] = "dotnet"  # the image's own runtime
    return run + inner


def cmd_status(args):
    rundir = expand(args[0])
    now = time.time()
    jobs = {}
    if os.path.isdir(rundir):
        for name in sorted(os.listdir(rundir)):
            jd = os.path.join(rundir, name)
            if os.path.isfile(os.path.join(jd, "job.json")):
                jobs[name] = job_state(jd, now)
    load = os.getloadavg() if hasattr(os, "getloadavg") else None
    total, avail = mem_info()
    out({"ok": True, "jobs": jobs, "load": load, "mem_avail": avail, "mem_total": total, "time": now})


def cmd_stop(args):
    jobdir = expand(args[0])
    with open(os.path.join(jobdir, "stop.requested"), "w") as f:
        f.write(str(time.time()))
    pid_info = read_json(os.path.join(jobdir, "pid.json"), {})
    cont = read_json(os.path.join(jobdir, "container.json"))
    if cont:
        subprocess.run(["docker", "stop", "-t", "5", cont["name"]], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=60)
    killed = kill_job_processes(pid_info)
    out({"ok": True, "killed": killed, "container": (cont or {}).get("name")})


def cmd_pack(args):
    jobdir = expand(args[0])
    buf = io.BytesIO()
    with tarfile.open(fileobj=buf, mode="w:gz") as tf:
        for root, dirs, files in os.walk(jobdir):
            for fn in files:
                full = os.path.join(root, fn)
                rel = os.path.relpath(full, jobdir)
                if fn.endswith((".dmp", ".tmp")) or rel.startswith("tmp" + os.sep):
                    continue
                if os.path.getsize(full) > 200 * 1024 * 1024:
                    continue
                tf.add(full, arcname=rel)
    data = buf.getvalue()
    if hasattr(sys.stdout, "buffer"):
        sys.stdout.buffer.write(data)
        sys.stdout.buffer.flush()


def main():
    if len(sys.argv) < 2:
        print(__doc__)
        sys.exit(2)
    cmd, args = sys.argv[1], sys.argv[2:]
    fn = {"info": cmd_info, "unpack": cmd_unpack, "start": cmd_start, "status": cmd_status, "stop": cmd_stop,
          "pack": cmd_pack, "wrap": cmd_wrap}.get(cmd)
    if not fn:
        print("unknown command " + cmd, file=sys.stderr)
        sys.exit(2)
    fn(args)


if __name__ == "__main__":
    main()
