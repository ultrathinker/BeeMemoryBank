#!/usr/bin/env python3
"""Run named BMB test classes (or a small test project) locally without false greens.

Examples:
  python tools/test-run/run_tests.py Crypto
  python tools/test-run/run_tests.py Integration --class SyncContactStatusTests
  python tools/test-run/run_tests.py Integration --class RekeyRowResealTests --repeat 3 --load 4
  python tools/test-run/run_tests.py tests/BeeMemoryBank.Sync.Tests/BeeMemoryBank.Sync.Tests.csproj --filter "FullyQualifiedName~TwoNode"

Exit codes:
  0  all runs completed with all listed tests executed and 0 failures
  1  test failure, aborted/incomplete run, hang timeout, or 0 tests matched
  2  invalid arguments, refused whole-Integration run, or build failure
"""
import argparse
import datetime
import glob
import json
import os
import signal
import shutil
import subprocess
import sys
import threading
import time
import xml.etree.ElementTree as ET

HERE = os.path.dirname(os.path.abspath(__file__))
REPO_ROOT = os.path.abspath(os.path.join(HERE, "..", ".."))
DIST_TESTS_DIR = os.path.join(REPO_ROOT, "tools", "dist-tests")
if DIST_TESTS_DIR not in sys.path:
    sys.path.insert(0, DIST_TESTS_DIR)

from trx_results import (  # noqa: E402
    check_run_results,
    class_of,
    parse_list,
    parse_trx_report,
    summarize_console,
)

INTEGRATION_PROJECT = "BeeMemoryBank.Integration.Tests"


def _ascii(text):
    return (text or "").encode("ascii", errors="replace").decode("ascii")


def short_project_name(project_name):
    return project_name.replace("BeeMemoryBank.", "").replace(".Tests", "")


def load_suite_config(repo_root=REPO_ROOT):
    path = os.path.join(repo_root, "tools", "dist-tests", "suite.json")
    try:
        with open(path, encoding="utf-8") as f:
            return json.load(f)
    except (OSError, ValueError):
        return {}


def find_test_projects(repo_root=REPO_ROOT):
    pattern = os.path.join(repo_root, "tests", "*", "*.Tests.csproj")
    return sorted(os.path.abspath(p) for p in glob.glob(pattern))


def resolve_project(spec, repo_root=REPO_ROOT):
    """Resolve a short name, full project name, directory, or .csproj path to (csproj_path, project_name)."""
    if not spec:
        raise ValueError("project argument is required")

    for base in (os.getcwd(), repo_root):
        cand = os.path.abspath(os.path.join(base, spec))
        if os.path.isfile(cand) and cand.endswith(".csproj"):
            return cand, os.path.splitext(os.path.basename(cand))[0]
        if os.path.isdir(cand):
            csprojs = sorted(glob.glob(os.path.join(cand, "*.csproj")))
            if len(csprojs) == 1:
                return csprojs[0], os.path.splitext(os.path.basename(csprojs[0]))[0]

    projects = find_test_projects(repo_root)
    by_full = {os.path.splitext(os.path.basename(p))[0]: p for p in projects}
    if spec in by_full:
        return by_full[spec], spec

    by_short = {short_project_name(name): (path, name) for name, path in by_full.items()}
    if spec in by_short:
        return by_short[spec]

    low = spec.lower()
    ci_matches = [
        (path, name)
        for name, path in by_full.items()
        if name.lower() == low or short_project_name(name).lower() == low
    ]
    if len(ci_matches) == 1:
        return ci_matches[0]
    if len(ci_matches) > 1:
        names = ", ".join(name for _, name in ci_matches)
        raise ValueError("ambiguous project %r: matches %s" % (spec, names))
    raise ValueError("unknown test project %r (pass a short name like Crypto or Integration, or a .csproj path)" % spec)


def build_test_env(suite, base_env=None):
    env = dict(os.environ if base_env is None else base_env)
    for k, v in (suite.get("env") or {}).items():
        if not k.startswith("_") and v is not None:
            env[k] = str(v)
    if shutil.which("node"):
        for k, v in (suite.get("env_with_node") or {}).items():
            if not k.startswith("_") and v is not None:
                env.setdefault(k, str(v))
    return env


def resolve_threads(project_name, suite, cli_threads):
    if cli_threads is not None:
        return cli_threads
    pcfg = (suite.get("projects") or {}).get(project_name) or {}
    if "threads" in pcfg:
        return int(pcfg["threads"])
    return int((suite.get("defaults") or {}).get("threads", 2))


def parse_class_args(raw_classes):
    out = []
    seen = set()
    for item in raw_classes or []:
        for part in item.split(","):
            name = part.strip()
            if name and name not in seen:
                seen.add(name)
                out.append(name)
    return out


def build_list_filter(class_names, raw_filter):
    parts = []
    if raw_filter:
        parts.append("(%s)" % raw_filter if class_names else raw_filter)
    if class_names:
        cls_expr = "|".join("FullyQualifiedName~%s." % c for c in class_names)
        parts.append("(%s)" % cls_expr if raw_filter else cls_expr)
    if not parts:
        return None
    return "&".join(parts)


def select_matching_tests(listed_names, class_names):
    """Filter discovered test names to exact class matches (full name or simple class name)."""
    if not class_names:
        selected = list(listed_names)
    else:
        wanted = set(class_names)
        selected = []
        for name in listed_names:
            full_cls = class_of(name)
            simple_cls = full_cls.rsplit(".", 1)[-1]
            if full_cls in wanted or simple_cls in wanted:
                selected.append(name)
    matched_classes = sorted({class_of(n) for n in selected})
    expected_by_class = {}
    for n in selected:
        c = class_of(n)
        expected_by_class[c] = expected_by_class.get(c, 0) + 1
    return selected, matched_classes, expected_by_class


def build_run_filter(matched_classes, raw_filter):
    parts = []
    if raw_filter:
        parts.append("(%s)" % raw_filter if matched_classes else raw_filter)
    if matched_classes:
        cls_expr = "|".join("FullyQualifiedName~%s." % c for c in matched_classes)
        parts.append("(%s)" % cls_expr if raw_filter else cls_expr)
    if not parts:
        return None
    return "&".join(parts)


def short_test_name(row):
    name = row.get("name") or ""
    cls = row.get("cls") or ""
    if cls and name.startswith(cls + "."):
        return cls.rsplit(".", 1)[-1] + "." + name[len(cls) + 1 :]
    return name


def run_logged_command(argv, cwd, env, log_path, verbose=False):
    os.makedirs(os.path.dirname(log_path), exist_ok=True)
    lines = []
    proc = subprocess.Popen(
        argv,
        cwd=cwd,
        env=env,
        stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding="utf-8",
        errors="replace",
    )
    try:
        with open(log_path, "w", encoding="utf-8", errors="replace") as logf:
            assert proc.stdout is not None
            for line in proc.stdout:
                logf.write(line)
                lines.append(line)
                if verbose:
                    sys.stdout.write(_ascii(line))
                    sys.stdout.flush()
        rc = proc.wait()
    except KeyboardInterrupt:
        try:
            proc.terminate()
            proc.wait(timeout=10)
        except Exception:
            try:
                proc.kill()
                proc.wait(timeout=5)
            except Exception:
                pass
        raise
    return rc, "".join(lines)


def spawn_load_workers(count, max_secs=7200):
    workers = []
    script = os.path.abspath(__file__)
    for _ in range(count):
        p = subprocess.Popen(
            [sys.executable, script, "--_load-worker", str(int(max_secs))],
            stdin=subprocess.PIPE,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        workers.append(p)
    return workers


def stop_load_workers(workers):
    for p in workers:
        try:
            if p.stdin:
                p.stdin.close()
        except Exception:
            pass
    for p in workers:
        if p.poll() is None:
            try:
                p.terminate()
            except Exception:
                pass
    deadline = time.monotonic() + 5.0
    for p in workers:
        if p.poll() is None:
            rem = max(0.1, deadline - time.monotonic())
            try:
                p.wait(timeout=rem)
            except subprocess.TimeoutExpired:
                try:
                    p.kill()
                    p.wait(timeout=5)
                except Exception:
                    pass


def run_cpu_worker(max_secs):
    stop = threading.Event()

    def watch_stdin():
        try:
            while sys.stdin.read(1):
                pass
        except Exception:
            pass
        stop.set()

    t = threading.Thread(target=watch_stdin, daemon=True)
    t.start()
    deadline = time.monotonic() + max(1.0, float(max_secs))
    x = 123456789
    while not stop.is_set() and time.monotonic() < deadline:
        for _ in range(50000):
            x = (x * 1664525 + 1013904223) & 0xFFFFFFFF
    return 0


def collect_trx_files(directory):
    paths = []
    for root, _, files in os.walk(directory):
        for fn in sorted(files):
            if fn.endswith(".trx"):
                paths.append(os.path.join(root, fn))
    return paths


def evaluate_iteration(iter_dir, console_log_path, expected_by_class, rc):
    console_summary = summarize_console(console_log_path)
    trx_files = collect_trx_files(iter_dir)
    rows = []
    trx_meta = None
    trx_parse_errors = []
    for tf in trx_files:
        try:
            rep = parse_trx_report(tf)
            rows.extend(rep["rows"])
            if trx_meta is None:
                trx_meta = {
                    "outcome": rep["outcome"],
                    "counters": dict(rep["counters"]),
                    "run_infos": list(rep["run_infos"]),
                }
            else:
                if rep["outcome"] == "Aborted":
                    trx_meta["outcome"] = "Aborted"
                for k, v in rep["counters"].items():
                    trx_meta["counters"][k] = trx_meta["counters"].get(k, 0) + v
                trx_meta["run_infos"].extend(rep["run_infos"])
        except ET.ParseError as e:
            trx_parse_errors.append("%s: %s" % (os.path.basename(tf), e))
    problems, missing = check_run_results(
        rows,
        expected_by_class,
        console_summary,
        rc=rc,
        trx_meta=trx_meta,
        check_hang=True,
        check_nonzero_rc=True,
    )
    if trx_parse_errors:
        problems.insert(0, "corrupt TRX XML (%s)" % "; ".join(trx_parse_errors))
    elif not trx_files and not any("no TRX" in p for p in problems):
        problems.insert(0, "no TRX file produced (rc=%s)" % rc)
    failed_rows = [r for r in rows if r.get("outcome") == "Failed"]
    passed_count = sum(1 for r in rows if r.get("outcome") == "Passed")
    skipped_count = sum(1 for r in rows if r.get("outcome") == "NotExecuted")
    ok = (not problems) and (len(failed_rows) == 0)
    return {
        "ok": ok,
        "rc": rc,
        "rows": rows,
        "executed": len(rows),
        "passed": passed_count,
        "failed": len(failed_rows),
        "skipped": skipped_count,
        "failed_rows": failed_rows,
        "problems": problems,
        "missing": missing,
        "trx_files": trx_files,
        "console_summary": console_summary,
    }


def format_failure_line(failed_names, problems, repeat, passed_runs, executed, listed_count, failed_count):
    reason_parts = []
    if repeat > 1:
        reason_parts.append("%d of %d runs passed" % (passed_runs, repeat))
    if problems:
        reason_parts.extend(problems)
    elif failed_count > 0:
        reason_parts.append("%d test(s) failed (%d/%d ran)" % (failed_count, executed, listed_count))
    elif not reason_parts:
        reason_parts.append("test run failed")
    reason = "; ".join(reason_parts)
    if failed_names:
        shown = failed_names[:5]
        if len(failed_names) > 5:
            shown.append("(+%d more)" % (len(failed_names) - 5))
        return "TESTS FAILED: %s; failed: %s" % (reason, ", ".join(_ascii(n) for n in shown))
    return "TESTS FAILED: %s" % _ascii(reason)


def parse_args(argv=None):
    ap = argparse.ArgumentParser(
        description="Build once and run named BMB test classes with hang-timeout, English output, and TRX completeness verification.",
    )
    ap.add_argument("project", nargs="?", help="Short name (Crypto, Integration, Sync...) or path to .csproj")
    ap.add_argument("--class", dest="classes", action="append", default=[], help="Test class name (repeatable)")
    ap.add_argument("--filter", dest="raw_filter", default=None, help="Raw dotnet test --filter expression")
    ap.add_argument("--no-build", action="store_true", help="Skip dotnet build and pass --no-build")
    ap.add_argument("--repeat", type=int, default=1, help="Repeat the test run N times without rebuilding (default: 1)")
    ap.add_argument("--load", type=int, default=0, help="Spawn K CPU load worker processes during the run (default: 0)")
    ap.add_argument("--threads", type=int, default=None, help="xUnit.MaxParallelThreads (default from suite.json)")
    ap.add_argument("--configuration", "-c", default=None, help="Build configuration (default from suite.json: Debug)")
    ap.add_argument("--hang-timeout", default=None, help="Blame hang timeout (default from suite.json: 300s)")
    ap.add_argument("--out", default=None, help="Directory for TRX and logs (default: TestResults/test-run/<id>)")
    ap.add_argument(
        "--whole-project",
        action="store_true",
        help="Only for a deliberate whole-project run: allow running BeeMemoryBank.Integration.Tests without --class or --filter",
    )
    ap.add_argument("--dry-run", action="store_true", help="Validate arguments and print commands without executing")
    ap.add_argument("-v", "--verbose", action="store_true", help="Stream dotnet output to stdout")
    ap.add_argument("--_load-worker", type=float, default=None, help=argparse.SUPPRESS)
    return ap.parse_args(argv)


def main(argv=None):
    args = parse_args(argv)
    if args._load_worker is not None:
        return run_cpu_worker(args._load_worker)

    if not args.project:
        print("TESTS FAILED: project argument is required (pass --help for usage)")
        return 2
    if args.repeat < 1:
        print("TESTS FAILED: --repeat must be >= 1")
        return 2
    if args.load < 0:
        print("TESTS FAILED: --load must be >= 0")
        return 2
    if args.threads is not None and args.threads < 1:
        print("TESTS FAILED: --threads must be >= 1")
        return 2

    try:
        csproj, project_name = resolve_project(args.project, REPO_ROOT)
    except ValueError as e:
        print("TESTS FAILED: %s" % _ascii(str(e)))
        return 2

    class_names = parse_class_args(args.classes)
    if project_name == INTEGRATION_PROJECT and not class_names and not args.raw_filter and not args.whole_project:
        print(
            "Refusing to run all of BeeMemoryBank.Integration.Tests without --class or --filter "
            "(the whole suite runs once through tools/dist-tests)."
        )
        print("Pass --class <ClassName> or --filter <expr>, or --whole-project (only for a deliberate whole-project run).")
        print("TESTS FAILED: BeeMemoryBank.Integration.Tests requires --class or --filter")
        return 2

    suite = load_suite_config(REPO_ROOT)
    cfg = args.configuration or suite.get("configuration") or "Debug"
    hang_timeout = args.hang_timeout or (suite.get("defaults") or {}).get("hang_timeout") or "300s"
    hang_dump = (suite.get("defaults") or {}).get("hang_dump") or "none"
    threads = resolve_threads(project_name, suite, args.threads)
    env = build_test_env(suite)

    run_id = "%s-%s" % (datetime.datetime.now().strftime("%Y%m%d-%H%M%S"), short_project_name(project_name))
    out_dir = os.path.abspath(args.out) if args.out else os.path.join(REPO_ROOT, "TestResults", "test-run", run_id)

    build_cmd = [
        "dotnet",
        "build",
        csproj,
        "-c",
        cfg,
        "-m:2",
        "-nr:false",
        "-p:UseSharedCompilation=false",
        "-p:UseRazorBuildServer=false",
    ]
    list_filter = build_list_filter(class_names, args.raw_filter)
    list_cmd = ["dotnet", "test", csproj, "--no-build", "-c", cfg, "--list-tests"]
    if list_filter:
        list_cmd += ["--filter", list_filter]

    if args.dry_run:
        print("Project: %s (%s)" % (project_name, csproj))
        print("Out dir: %s" % out_dir)
        print("Build:   %s" % ("<skipped --no-build>" if args.no_build else " ".join(build_cmd)))
        print("List:    %s" % " ".join(list_cmd))
        print(
            "Test:    dotnet test %s --no-build -c %s%s --logger trx;LogFileName=run.trx --results-directory <iter_dir> "
            "--blame-hang-timeout %s --blame-hang-dump-type %s -- xUnit.MaxParallelThreads=%d"
            % (csproj, cfg, (" --filter " + list_filter) if list_filter else "", hang_timeout, hang_dump, threads)
        )
        print("Repeat:  %d, Load workers: %d, Threads: %d" % (args.repeat, args.load, threads))
        return 0

    os.makedirs(out_dir, exist_ok=True)
    if not args.no_build:
        t_build = time.monotonic()
        build_log = os.path.join(out_dir, "build.log")
        print("Building %s (%s)..." % (project_name, cfg), flush=True)
        brc, btxt = run_logged_command(build_cmd, REPO_ROOT, env, build_log, verbose=args.verbose)
        if brc != 0:
            if not args.verbose:
                for line in btxt.splitlines()[-40:]:
                    print(_ascii(line))
            print("TESTS FAILED: build failed (exit code %d); log: %s" % (brc, build_log))
            return 2
        print("Built %s in %.1fs" % (project_name, time.monotonic() - t_build), flush=True)

    list_log = os.path.join(out_dir, "list.log")
    lrc, ltxt = run_logged_command(list_cmd, REPO_ROOT, env, list_log, verbose=False)
    listed_raw = parse_list(ltxt)
    if lrc != 0 and not listed_raw:
        if "Incorrect format for TestCaseFilter" in ltxt or "TestCaseFilter" in ltxt and "error" in ltxt.lower():
            for line in ltxt.splitlines()[-20:]:
                print(_ascii(line))
            print("TESTS FAILED: invalid --filter expression (exit code %d)" % lrc)
            return 2
        if any(p in ltxt for p in ("No test matches the given testcase filter", "No test is available")):
            print("TESTS FAILED: no tests matched filter (listed 0)")
            return 1
        for line in ltxt.splitlines()[-25:]:
            print(_ascii(line))
        print("TESTS FAILED: test discovery failed (exit code %d); log: %s" % (lrc, list_log))
        return 2 if "does not exist" in ltxt or "MSB" in ltxt else 1

    selected_tests, matched_classes, expected_by_class = select_matching_tests(listed_raw, class_names)
    if not selected_tests:
        target_desc = ("--class " + ", ".join(class_names)) if class_names else "filter"
        print("TESTS FAILED: no tests matched %s (listed 0)" % target_desc)
        return 1

    listed_count = len(selected_tests)
    print(
        "Listed %d test(s) across %d class(es): %s"
        % (
            listed_count,
            len(expected_by_class),
            ", ".join("%s (%d)" % (c.rsplit(".", 1)[-1], n) for c, n in sorted(expected_by_class.items())),
        ),
        flush=True,
    )

    run_filter = build_run_filter(matched_classes if class_names else [], args.raw_filter)
    t_tests_start = time.monotonic()
    workers = []
    prev_sigterm = None
    if args.load > 0:
        workers = spawn_load_workers(args.load)
        print("Started %d CPU load worker(s) (PIDs: %s)" % (len(workers), ", ".join(str(w.pid) for w in workers)), flush=True)

        def _handle_sig(signum, frame):
            stop_load_workers(workers)
            raise KeyboardInterrupt()

        try:
            prev_sigterm = signal.signal(signal.SIGTERM, _handle_sig)
        except Exception:
            prev_sigterm = None

    iter_results = []
    try:
        for idx in range(1, args.repeat + 1):
            iter_dir = out_dir if args.repeat == 1 else os.path.join(out_dir, "run-%02d" % idx)
            os.makedirs(iter_dir, exist_ok=True)
            console_log = os.path.join(iter_dir, "console.log")
            test_cmd = ["dotnet", "test", csproj, "--no-build", "-c", cfg]
            if run_filter:
                test_cmd += ["--filter", run_filter]
            test_cmd += [
                "--logger",
                "trx;LogFileName=run.trx",
                "--results-directory",
                iter_dir,
                "--blame-hang-timeout",
                hang_timeout,
                "--blame-hang-dump-type",
                hang_dump,
                "--",
                "xUnit.MaxParallelThreads=%d" % threads,
            ]
            t_iter = time.monotonic()
            rc, ctxt = run_logged_command(test_cmd, REPO_ROOT, env, console_log, verbose=args.verbose)
            res = evaluate_iteration(iter_dir, console_log, expected_by_class, rc)
            res["secs"] = time.monotonic() - t_iter
            iter_results.append(res)

            if args.repeat > 1:
                status = "PASSED" if res["ok"] else "FAILED"
                detail = "" if res["ok"] else (" (%s)" % "; ".join(res["problems"] or ["%d failed" % res["failed"]]))
                print(
                    "[%d/%d] %s %d/%d in %.1fs%s"
                    % (idx, args.repeat, status, res["executed"], listed_count, res["secs"], _ascii(detail)),
                    flush=True,
                )
            if not res["ok"] and not args.verbose:
                for fr in res["failed_rows"][:5]:
                    msg = (fr.get("message") or "").splitlines()[0][:200] if fr.get("message") else ""
                    print("  FAIL %s%s" % (_ascii(short_test_name(fr)), (": " + _ascii(msg)) if msg else ""))
                if res["problems"]:
                    for line in ctxt.splitlines()[-20:]:
                        print("  | " + _ascii(line))
    finally:
        if workers:
            stop_load_workers(workers)
        if prev_sigterm is not None:
            try:
                signal.signal(signal.SIGTERM, prev_sigterm)
            except Exception:
                pass

    wall_secs = time.monotonic() - t_tests_start
    passed_runs = sum(1 for r in iter_results if r["ok"])
    if args.repeat > 1:
        print("Repeat summary: passed %d of %d" % (passed_runs, args.repeat))

    if passed_runs == args.repeat:
        total_exec = sum(r["executed"] for r in iter_results)
        total_list = listed_count * args.repeat
        print("TESTS PASSED %d/%d in %.1fs" % (total_exec, total_list, wall_secs))
        return 0

    all_problems = []
    seen_prob = set()
    failed_names = []
    seen_fail = set()
    total_exec = 0
    total_failed = 0
    for r in iter_results:
        total_exec += r["executed"]
        total_failed += r["failed"]
        for p in r["problems"]:
            if p not in seen_prob:
                seen_prob.add(p)
                all_problems.append(p)
        for fr in r["failed_rows"]:
            sn = short_test_name(fr)
            if sn not in seen_fail:
                seen_fail.add(sn)
                failed_names.append(sn)

    print(
        format_failure_line(
            failed_names=failed_names,
            problems=all_problems,
            repeat=args.repeat,
            passed_runs=passed_runs,
            executed=total_exec,
            listed_count=listed_count * args.repeat,
            failed_count=total_failed,
        )
    )
    return 1


if __name__ == "__main__":
    sys.exit(main())
