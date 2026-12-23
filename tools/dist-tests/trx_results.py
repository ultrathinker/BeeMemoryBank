"""Shared TRX and `dotnet test` console parsing and completeness checks.

Used by both `tools/dist-tests/dist_tests.py` and `tools/test-run/run_tests.py`.
Python 3.9+, standard library only.
"""
import datetime
import re
import xml.etree.ElementTree as ET

TRX_NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}

SUMMARY_RE = re.compile(
    r"(Passed|Failed)!\s+-\s+Failed:\s+(\d+),\s+Passed:\s+(\d+),\s+Skipped:\s+(\d+),\s+Total:\s+(\d+)"
)
SUMMARY_LOC_RE = re.compile(
    r"[^\r\n!]+!\s+-\s+[^:\r\n]+:\s*(\d+),\s+[^:\r\n]+:\s*(\d+),\s+[^:\r\n]+:\s*(\d+),\s+[^:\r\n]+:\s*(\d+)"
)

ABORTED_PHRASES = (
    "Test Run Aborted",
    "The active test run was aborted",
    "\u0417\u0430\u043f\u0443\u0441\u043a \u0442\u0435\u0441\u0442\u043e\u0432 \u043f\u0440\u0435\u0440\u0432\u0430\u043d",
    "\u0410\u043a\u0442\u0438\u0432\u043d\u044b\u0439 \u0437\u0430\u043f\u0443\u0441\u043a \u0442\u0435\u0441\u0442\u043e\u0432 \u043f\u0440\u0435\u0440\u0432\u0430\u043d",
    "Testlauf abgebrochen",
)

CRASH_RE = re.compile(
    r"host process crashed|Test host process exited|testhost.*exited with error"
    "|\u041f\u0440\u043e\u0446\u0435\u0441\u0441 \u0443\u0437\u043b\u0430 \u0442\u0435\u0441\u0442\u0438\u0440\u043e\u0432\u0430\u043d\u0438\u044f (?:\u0430\u0432\u0430\u0440\u0438\u0439\u043d\u043e )?\u0437\u0430\u0432\u0435\u0440\u0448\u0438\u043b",
    re.I,
)

NO_TESTS_PHRASES = (
    "No test matches the given testcase filter",
    "No test is available",
    "\u041d\u0438 \u043e\u0434\u0438\u043d \u0442\u0435\u0441\u0442 \u043d\u0435 \u0441\u043e\u043e\u0442\u0432\u0435\u0442\u0441\u0442\u0432\u0443\u0435\u0442",
    "\u0414\u043e\u0441\u0442\u0443\u043f\u043d\u044b\u0445 \u0442\u0435\u0441\u0442\u043e\u0432 \u043d\u0435\u0442",
)

HANG_RE = re.compile(
    r"Data collector 'Blame' message:.*(?:did not complete|hang timeout|creating dump|inactivity time .* has elapsed)"
    r"|did not complete within the hang timeout"
    r"|blame-hang-timeout"
    r"|Creating hang dump",
    re.I,
)


def parse_list(console_text):
    """Names from `dotnet test --list-tests` (lines indented by 4 spaces, after the header line)."""
    names = []
    started = False
    for line in console_text.splitlines():
        if not started:
            stripped = line.rstrip()
            low = stripped.lower()
            if stripped.endswith(":") and (
                "available" in low
                or "tests" in low
                or "\u0434\u043e\u0441\u0442\u0443\u043f\u043d\u044b" in low
                or "\u0442\u0435\u0441\u0442\u044b" in low
            ):
                started = True
            continue
        if line.startswith("    ") and line.strip():
            names.append(line.strip())
        elif names and line.strip():
            break
    return names


def class_of(test_name):
    base = test_name.split("(", 1)[0]
    return base.rsplit(".", 1)[0]


def iso_ts(s):
    m = re.match(r"(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(\.\d+)?", s)
    return datetime.datetime.strptime(m.group(1), "%Y-%m-%dT%H:%M:%S").timestamp() + float("0" + (m.group(2) or ".0"))


def parse_trx_report(path):
    """Parse a TRX file into {rows, outcome, counters, run_infos}."""
    root = ET.parse(path).getroot()
    defs = {}
    for ut in root.iterfind(".//t:TestDefinitions/t:UnitTest", TRX_NS):
        tm = ut.find("t:TestMethod", TRX_NS)
        defs[ut.get("id")] = tm.get("className") if tm is not None else None
    rows = []
    for r in root.iterfind(".//t:Results/t:UnitTestResult", TRX_NS):
        name = r.get("testName")
        msg = ""
        m = r.find("t:Output/t:ErrorInfo/t:Message", TRX_NS)
        if m is not None and m.text:
            msg = m.text.strip()
        if r.get("outcome") == "NotExecuted":
            so = r.find("t:Output/t:StdOut", TRX_NS)
            if not msg and so is not None and so.text:
                msg = so.text.strip()[:300]
        d = r.get("duration") or "0:0:0"
        h, mi, s = d.split(":")
        rows.append(
            {
                "name": name,
                "cls": defs.get(r.get("testId")) or class_of(name),
                "outcome": r.get("outcome"),
                "secs": int(h) * 3600 + int(mi) * 60 + float(s),
                "message": msg[:2000],
                "start": r.get("startTime"),
                "end": r.get("endTime"),
            }
        )
    summary_el = root.find("t:ResultSummary", TRX_NS)
    outcome = summary_el.get("outcome") if summary_el is not None else None
    counters = {}
    if summary_el is not None:
        c_el = summary_el.find("t:Counters", TRX_NS)
        if c_el is not None:
            for k, v in c_el.attrib.items():
                try:
                    counters[k] = int(v)
                except ValueError:
                    pass
    run_infos = []
    if summary_el is not None:
        for ri in summary_el.iterfind(".//t:RunInfos/t:RunInfo", TRX_NS):
            t_el = ri.find("t:Text", TRX_NS)
            run_infos.append(
                {
                    "outcome": ri.get("outcome"),
                    "text": t_el.text.strip() if t_el is not None and t_el.text else "",
                }
            )
    return {"rows": rows, "outcome": outcome, "counters": counters, "run_infos": run_infos}


def parse_trx(path):
    """[{name, cls, outcome, secs, message, start, end}]"""
    return parse_trx_report(path)["rows"]


def trx_class_spans(rows):
    spans = {}
    for r in rows:
        if not r["start"] or not r["end"]:
            continue
        a, b = iso_ts(r["start"]), iso_ts(r["end"])
        s = spans.setdefault(r["cls"], [a, b, 0])
        s[0], s[1], s[2] = min(s[0], a), max(s[1], b), s[2] + 1
    return {c: (v[1] - v[0], v[2]) for c, v in spans.items()}


def summarize_console_text(txt):
    """Extract summary numbers and abort/crash/hang/no-tests signals from dotnet test console output."""
    s = {"summary": None, "aborted": 0, "crashed": 0, "no_tests": False, "hang": 0, "lines": txt.count("\n")}
    m = None
    for m in SUMMARY_RE.finditer(txt):
        pass
    if m:
        s["summary"] = {
            "failed": int(m.group(2)),
            "passed": int(m.group(3)),
            "skipped": int(m.group(4)),
            "total": int(m.group(5)),
        }
    else:
        lm = None
        for lm in SUMMARY_LOC_RE.finditer(txt):
            pass
        if lm:
            s["summary"] = {
                "failed": int(lm.group(1)),
                "passed": int(lm.group(2)),
                "skipped": int(lm.group(3)),
                "total": int(lm.group(4)),
            }
    s["aborted"] = sum(txt.count(p) for p in ABORTED_PHRASES)
    s["crashed"] = len(CRASH_RE.findall(txt))
    s["no_tests"] = any(p in txt for p in NO_TESTS_PHRASES)
    s["hang"] = len(HANG_RE.findall(txt))
    return s


def summarize_console(path):
    try:
        with open(path, encoding="utf-8", errors="replace") as f:
            txt = f.read()
    except OSError:
        return {"summary": None, "aborted": 0, "crashed": 0, "no_tests": False, "hang": 0, "lines": 0}
    return summarize_console_text(txt)


def check_run_results(
    rows,
    expected_by_class,
    console_summary,
    rc=None,
    trx_meta=None,
    check_hang=False,
    check_nonzero_rc=False,
):
    """Verify TRX rows and console summary against expected per-class listed counts.

    Returns (problems: list[str], missing: dict[str, int]).
    """
    st = console_summary or {}
    got_cls = {}
    for r in rows:
        got_cls[r["cls"]] = got_cls.get(r["cls"], 0) + 1
    missing = {c: n for c, n in expected_by_class.items() if got_cls.get(c, 0) < n}
    problems = []
    if st.get("aborted"):
        problems.append("Test Run Aborted")
    if st.get("crashed"):
        problems.append("test host crashed")
    if check_hang and st.get("hang"):
        problems.append("hang timeout triggered")
    if st.get("timed_out"):
        problems.append("timed out after %ss" % st.get("secs"))
    if st.get("stopped"):
        problems.append("stopped")
    if trx_meta:
        counters = trx_meta.get("counters") or {}
        if trx_meta.get("outcome") == "Aborted" or counters.get("aborted", 0) > 0 or counters.get("passedButRunAborted", 0) > 0:
            if "Test Run Aborted" not in problems:
                problems.append("TRX ResultSummary aborted")
        if counters.get("timeout", 0) > 0 or any(r.get("outcome") == "Timeout" for r in rows):
            problems.append("TRX reports timed-out test(s)")
        for ri in trx_meta.get("run_infos") or []:
            if ri.get("outcome") == "Error" and ri.get("text"):
                txt = ri["text"]
                if "hang" in txt.lower() and "hang timeout triggered" not in problems:
                    problems.append("hang timeout triggered")
                elif "aborted" in txt.lower() and "Test Run Aborted" not in problems and "TRX ResultSummary aborted" not in problems:
                    problems.append("TRX RunInfo error: %s" % txt.splitlines()[0][:120])
    if missing:
        problems.append(
            "%d class(es) with fewer results than listed: %s"
            % (
                len(missing),
                ", ".join(
                    "%s %d/%d" % (c.rsplit(".", 1)[-1], got_cls.get(c, 0), n)
                    for c, n in list(missing.items())[:5]
                ),
            )
        )
    summ = st.get("summary") or {}
    effective_rc = rc if rc is not None else st.get("rc")
    if not rows and not problems:
        if st.get("no_tests"):
            problems.append("no tests matched filter")
        else:
            problems.append("no TRX results (rc=%s)" % effective_rc)
    if summ and rows and summ.get("total") != len(rows):
        problems.append("console Total %s != TRX results %d" % (summ.get("total"), len(rows)))
    if check_nonzero_rc and effective_rc not in (None, 0) and not problems:
        if not any(r.get("outcome") == "Failed" for r in rows):
            problems.append("dotnet test exited with code %s despite 0 failed tests" % effective_rc)
    return problems, missing
