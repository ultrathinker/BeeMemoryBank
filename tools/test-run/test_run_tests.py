#!/usr/bin/env python3
"""Unit tests for tools/test-run/run_tests.py and shared tools/dist-tests/trx_results.py."""
import io
import os
import re
import shutil
import sys
import tempfile
import unittest
from contextlib import redirect_stdout
from unittest import mock

HERE = os.path.dirname(os.path.abspath(__file__))
SAMPLES = os.path.join(HERE, "samples")
DIST_TESTS = os.path.abspath(os.path.join(HERE, "..", "dist-tests"))
for p in (HERE, DIST_TESTS):
    if p not in sys.path:
        sys.path.insert(0, p)

import dist_tests  # noqa: E402
import run_tests  # noqa: E402
import trx_results  # noqa: E402


def read_sample(name):
    with open(os.path.join(SAMPLES, name), encoding="utf-8") as f:
        text = f.read()
    return re.sub(r"\\u([0-9a-fA-F]{4})", lambda m: chr(int(m.group(1), 16)), text)


class TrxAndConsoleSampleTests(unittest.TestCase):
    def setUp(self):
        self.expected = {
            "Sample.Tests.AlphaTests": 2,
            "Sample.Tests.BetaTests": 1,
        }

    def _eval_sample(self, trx_name, console_name, rc=0):
        d = tempfile.mkdtemp(prefix="bmb-testrun-unit-")
        if trx_name:
            shutil.copyfile(os.path.join(SAMPLES, trx_name), os.path.join(d, "run.trx"))
        console_path = os.path.join(d, "console.log")
        with open(console_path, "w", encoding="utf-8") as f:
            f.write(read_sample(console_name))
        return run_tests.evaluate_iteration(d, console_path, self.expected, rc)

    def test_pass_sample(self):
        listed = trx_results.parse_list(read_sample("pass_list.txt"))
        self.assertEqual(
            listed,
            [
                "Sample.Tests.AlphaTests.CaseOne",
                "Sample.Tests.AlphaTests.CaseTwo(value: 1)",
                "Sample.Tests.BetaTests.CaseOne",
            ],
        )
        res = self._eval_sample("pass.trx", "pass_console.txt", rc=0)
        self.assertTrue(res["ok"])
        self.assertEqual(res["executed"], 3)
        self.assertEqual(res["passed"], 3)
        self.assertEqual(res["failed"], 0)
        self.assertEqual(res["problems"], [])

    def test_fail_sample(self):
        res = self._eval_sample("fail.trx", "fail_console.txt", rc=1)
        self.assertFalse(res["ok"])
        self.assertEqual(res["executed"], 3)
        self.assertEqual(res["passed"], 2)
        self.assertEqual(res["failed"], 1)
        self.assertEqual(res["problems"], [])
        failed_names = [run_tests.short_test_name(r) for r in res["failed_rows"]]
        self.assertEqual(failed_names, ["AlphaTests.CaseTwo(value: 1)"])
        line = run_tests.format_failure_line(failed_names, res["problems"], 1, 0, 3, 3, 1)
        self.assertEqual(line, "TESTS FAILED: 1 test(s) failed (3/3 ran); failed: AlphaTests.CaseTwo(value: 1)")

    def test_aborted_sample(self):
        res = self._eval_sample("aborted.trx", "aborted_console.txt", rc=1)
        self.assertFalse(res["ok"])
        joined = "; ".join(res["problems"])
        self.assertIn("Test Run Aborted", joined)
        self.assertIn("fewer results than listed", joined)

    def test_hang_timeout_sample_even_with_passed_line(self):
        res = self._eval_sample("hang_timeout.trx", "hang_timeout_console.txt", rc=1)
        self.assertFalse(res["ok"])
        joined = "; ".join(res["problems"])
        self.assertIn("Test Run Aborted", joined)
        self.assertIn("hang timeout triggered", joined)
        self.assertIn("BetaTests 0/1", joined)

    def test_incomplete_fewer_executed_than_listed_despite_passed_banner(self):
        res = self._eval_sample("incomplete.trx", "incomplete_console.txt", rc=0)
        self.assertFalse(res["ok"])
        self.assertTrue(any("AlphaTests 1/2" in p for p in res["problems"]))

    def test_localized_russian_pass_and_abort(self):
        listed = trx_results.parse_list(read_sample("localized_ru_list.txt"))
        self.assertEqual(len(listed), 3)
        res = self._eval_sample("pass.trx", "localized_ru_console.txt", rc=0)
        self.assertTrue(res["ok"])
        self.assertEqual(res["console_summary"]["summary"], {"failed": 0, "passed": 3, "skipped": 0, "total": 3})

        aborted = self._eval_sample("aborted.trx", "localized_ru_aborted_console.txt", rc=1)
        self.assertFalse(aborted["ok"])
        self.assertIn("Test Run Aborted", aborted["problems"])

    def test_missing_trx_fails(self):
        res = self._eval_sample(None, "pass_console.txt", rc=0)
        self.assertFalse(res["ok"])
        self.assertTrue(any("no TRX" in p for p in res["problems"]))

    def test_corrupt_trx_fails(self):
        d = tempfile.mkdtemp(prefix="bmb-testrun-unit-")
        with open(os.path.join(d, "run.trx"), "w", encoding="utf-8") as f:
            f.write("<TestRun><Results>")
        console_path = os.path.join(d, "console.log")
        shutil.copyfile(os.path.join(SAMPLES, "pass_console.txt"), console_path)
        res = run_tests.evaluate_iteration(d, console_path, self.expected, rc=1)
        self.assertFalse(res["ok"])
        self.assertTrue(any("corrupt TRX XML" in p for p in res["problems"]))

    def test_nonzero_exit_code_with_zero_failed_tests_fails(self):
        res = self._eval_sample("pass.trx", "pass_console.txt", rc=137)
        self.assertFalse(res["ok"])
        self.assertTrue(any("exited with code 137" in p for p in res["problems"]))

    def test_console_total_mismatch_fails(self):
        d = tempfile.mkdtemp(prefix="bmb-testrun-unit-")
        shutil.copyfile(os.path.join(SAMPLES, "pass.trx"), os.path.join(d, "run.trx"))
        console_path = os.path.join(d, "console.log")
        shutil.copyfile(os.path.join(SAMPLES, "incomplete_console.txt"), console_path)
        res = run_tests.evaluate_iteration(d, console_path, self.expected, rc=0)
        self.assertFalse(res["ok"])
        self.assertTrue(any("console Total 2 != TRX results 3" in p for p in res["problems"]))


class FilterAndGuardTests(unittest.TestCase):
    def test_exact_class_matching_excludes_prefix_and_suffix_twins(self):
        listed = [
            "BeeMemoryBank.Integration.Tests.FooTests.One",
            "BeeMemoryBank.Integration.Tests.FooTests.Two(x: 1)",
            "BeeMemoryBank.Integration.Tests.FooTests2.One",
            "BeeMemoryBank.Integration.Tests.ExtraFooTests.One",
            "BeeMemoryBank.Integration.Tests.Outer+InnerTests.Case",
            "BeeMemoryBank.TestSupport.PortBindingTests.Binds",
        ]
        selected, classes, expected = run_tests.select_matching_tests(listed, ["FooTests", "PortBindingTests"])
        self.assertEqual(
            selected,
            [
                "BeeMemoryBank.Integration.Tests.FooTests.One",
                "BeeMemoryBank.Integration.Tests.FooTests.Two(x: 1)",
                "BeeMemoryBank.TestSupport.PortBindingTests.Binds",
            ],
        )
        self.assertEqual(
            classes,
            [
                "BeeMemoryBank.Integration.Tests.FooTests",
                "BeeMemoryBank.TestSupport.PortBindingTests",
            ],
        )
        self.assertEqual(
            expected,
            {
                "BeeMemoryBank.Integration.Tests.FooTests": 2,
                "BeeMemoryBank.TestSupport.PortBindingTests": 1,
            },
        )
        self.assertEqual(
            run_tests.build_run_filter(classes, None),
            "FullyQualifiedName~BeeMemoryBank.Integration.Tests.FooTests.|FullyQualifiedName~BeeMemoryBank.TestSupport.PortBindingTests.",
        )

    def test_nested_class_selection(self):
        listed = ["BeeMemoryBank.Integration.Tests.Outer+InnerTests.Case"]
        selected, classes, _ = run_tests.select_matching_tests(listed, ["Outer+InnerTests"])
        self.assertEqual(selected, listed)
        self.assertEqual(classes, ["BeeMemoryBank.Integration.Tests.Outer+InnerTests"])

    def test_resolve_project_variants(self):
        p1, n1 = run_tests.resolve_project("Crypto")
        self.assertEqual(n1, "BeeMemoryBank.Crypto.Tests")
        self.assertTrue(os.path.isfile(p1))

        p2, n2 = run_tests.resolve_project("integration")
        self.assertEqual(n2, "BeeMemoryBank.Integration.Tests")
        self.assertTrue(os.path.isfile(p2))

        p3, n3 = run_tests.resolve_project("tests/BeeMemoryBank.Sync.Tests/BeeMemoryBank.Sync.Tests.csproj")
        self.assertEqual(n3, "BeeMemoryBank.Sync.Tests")
        self.assertTrue(os.path.isfile(p3))

        with self.assertRaises(ValueError):
            run_tests.resolve_project("DoesNotExistProject")

    def test_integration_refuses_whole_project_without_flag(self):
        buf = io.StringIO()
        with redirect_stdout(buf):
            rc = run_tests.main(["Integration", "--dry-run"])
        self.assertEqual(rc, 2)
        self.assertIn("tools/dist-tests", buf.getvalue())

    def test_integration_allows_whole_project_only_with_flag_in_dry_run(self):
        buf = io.StringIO()
        with redirect_stdout(buf):
            rc = run_tests.main(["Integration", "--whole-project", "--dry-run"])
        self.assertEqual(rc, 0)
        self.assertIn("xUnit.MaxParallelThreads=1", buf.getvalue())

    def test_integration_with_class_dry_run(self):
        buf = io.StringIO()
        with redirect_stdout(buf):
            rc = run_tests.main(["Integration", "--class", "SyncContactStatusTests", "--dry-run"])
        self.assertEqual(rc, 0)
        out = buf.getvalue()
        self.assertIn("FullyQualifiedName~SyncContactStatusTests.", out)
        self.assertIn("--blame-hang-timeout 300s", out)


class EndToEndMockedMainTests(unittest.TestCase):
    def test_repeat_reports_x_of_n_and_fails_if_any_iteration_fails(self):
        out_dir = tempfile.mkdtemp(prefix="bmb-testrun-e2e-")
        call_n = {"n": 0}

        def fake_run(argv, cwd, env, log_path, verbose=False):
            os.makedirs(os.path.dirname(log_path), exist_ok=True)
            if "--list-tests" in argv:
                txt = read_sample("pass_list.txt")
                with open(log_path, "w", encoding="utf-8") as f:
                    f.write(txt)
                return 0, txt
            call_n["n"] += 1
            results_dir = argv[argv.index("--results-directory") + 1]
            os.makedirs(results_dir, exist_ok=True)
            if call_n["n"] == 2:
                shutil.copyfile(os.path.join(SAMPLES, "fail.trx"), os.path.join(results_dir, "run.trx"))
                txt = read_sample("fail_console.txt")
                rc = 1
            else:
                shutil.copyfile(os.path.join(SAMPLES, "pass.trx"), os.path.join(results_dir, "run.trx"))
                txt = read_sample("pass_console.txt")
                rc = 0
            with open(log_path, "w", encoding="utf-8") as f:
                f.write(txt)
            return rc, txt

        buf = io.StringIO()
        with mock.patch.object(run_tests, "run_logged_command", side_effect=fake_run), redirect_stdout(buf):
            rc = run_tests.main(["Crypto", "--no-build", "--class", "AlphaTests", "--class", "BetaTests", "--repeat", "3", "--out", out_dir])
        out = buf.getvalue()
        self.assertEqual(rc, 1)
        self.assertIn("Repeat summary: passed 2 of 3", out)
        last = out.splitlines()[-1]
        self.assertIn("TESTS FAILED: 2 of 3 runs passed", last)
        self.assertIn("failed: AlphaTests.CaseTwo(value: 1)", last)

    def test_zero_listed_tests_fails(self):
        out_dir = tempfile.mkdtemp(prefix="bmb-testrun-zero-")

        def fake_run(argv, cwd, env, log_path, verbose=False):
            os.makedirs(os.path.dirname(log_path), exist_ok=True)
            txt = "No test matches the given testcase filter `FullyQualifiedName~MissingTests.`\n"
            with open(log_path, "w", encoding="utf-8") as f:
                f.write(txt)
            return 0, txt

        buf = io.StringIO()
        with mock.patch.object(run_tests, "run_logged_command", side_effect=fake_run), redirect_stdout(buf):
            rc = run_tests.main(["Crypto", "--no-build", "--class", "MissingTests", "--out", out_dir])
        self.assertEqual(rc, 1)
        self.assertIn("TESTS FAILED: no tests matched", buf.getvalue().splitlines()[-1])

    def test_load_workers_start_and_stop_by_pid(self):
        workers = run_tests.spawn_load_workers(2, max_secs=30)
        self.assertEqual(len(workers), 2)
        for w in workers:
            self.assertIsNone(w.poll())
        run_tests.stop_load_workers(workers)
        for w in workers:
            self.assertIsNotNone(w.poll())

    def test_dist_tests_shares_trx_results(self):
        self.assertIs(dist_tests.parse_list, trx_results.parse_list)
        self.assertIs(dist_tests.parse_trx, trx_results.parse_trx)
        self.assertIs(dist_tests.class_of, trx_results.class_of)
        self.assertIs(dist_tests.check_run_results, trx_results.check_run_results)


if __name__ == "__main__":
    unittest.main()
