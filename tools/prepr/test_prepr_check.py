#!/usr/bin/env python3
"""Unit tests for tools/prepr/prepr_check.py using isolated temporary git repos."""
from __future__ import annotations

import hashlib
import io
import json
import subprocess
import sys
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import prepr_check


def _git(repo: Path, *args: str) -> str:
    res = subprocess.run(
        ["git", "-C", str(repo), *args],
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        check=True,
    )
    return res.stdout


def _commit_all(repo: Path, msg: str) -> str:
    _git(repo, "add", "-A")
    _git(repo, "commit", "-m", msg)
    return _git(repo, "rev-parse", "HEAD").strip()


def _write_bytes(path: Path, data: bytes) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)


def _write_text(path: Path, text: str) -> None:
    _write_bytes(path, text.encode("utf-8"))


def _make_base_repo(root: Path) -> str:
    _git(root, "init", "-b", "master")
    _git(root, "config", "user.name", "Test User")
    _git(root, "config", "user.email", "test@example.com")
    _git(root, "config", "core.autocrlf", "false")

    m40 = b"CREATE TABLE t40 (id INTEGER PRIMARY KEY);\n"
    m41 = b"CREATE TABLE t41 (id INTEGER PRIMARY KEY);\n"
    _write_bytes(root / "libs/BeeMemoryBank.Storage/Migrations/040_baseline.sql", m40)
    _write_bytes(root / "libs/BeeMemoryBank.Storage/Migrations/041_first.sql", m41)
    golden = (
        f"BeeMemoryBank.Storage.Migrations.040_baseline.sql {hashlib.sha256(m40).hexdigest()}\n"
        f"BeeMemoryBank.Storage.Migrations.041_first.sql {hashlib.sha256(m41).hexdigest()}\n"
    )
    _write_text(root / "docs/migrations.golden.txt", golden)
    _write_text(
        root / "tests/BeeMemoryBank.Integration.Tests/RootTests.cs",
        "namespace BeeMemoryBank.Integration.Tests;\n\npublic class RootTests\n{\n    [Fact]\n    public void Ok() {}\n}\n",
    )
    _write_text(
        root / "tests/BeeMemoryBank.Integration.Tests/HelperSupport.cs",
        "namespace BeeMemoryBank.TestSupport;\n\npublic static class HelperSupport\n{\n    public static int Value => 1;\n}\n",
    )
    sha = _commit_all(root, "release 2.9.0")
    _git(root, "branch", "release-2.9.0", sha)
    _git(root, "tag", "v2.9.0", sha)
    return sha


class PreprCheckTests(unittest.TestCase):
    def test_clean_repo_passes(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp) / "repo"
            repo.mkdir()
            base_sha = _make_base_repo(repo)
            _write_text(
                repo / "tests/BeeMemoryBank.Integration.Tests/ExtraTests.cs",
                "namespace BeeMemoryBank.Integration.Tests;\n\npublic class ExtraTests\n{\n    [Fact]\n    public void Ok() {}\n}\n",
            )
            _commit_all(repo, "add clean integration test")

            out_dir = Path(tmp) / "out"
            buf = io.StringIO()
            with redirect_stdout(buf):
                rc = prepr_check.main([
                    "--repo", str(repo),
                    "--base", base_sha,
                    "--head", "HEAD",
                    "--linux", "none",
                    "--no-patterns-file",
                    "--out", str(out_dir),
                ])
            self.assertEqual(rc, 0, buf.getvalue())
            summary = json.loads((out_dir / "summary.json").read_text(encoding="utf-8"))
            statuses = {c["key"]: c["status"] for c in summary["checks"]}
            self.assertEqual(statuses["a_test_namespaces"], "OK")
            self.assertEqual(statuses["c_released_migrations"], "OK")
            self.assertEqual(statuses["e_diff_hygiene"], "OK")
            self.assertEqual(statuses["b_linux_shard_coverage"], "SKIP")
            self.assertEqual(statuses["d_linux_every_os"], "SKIP")
            self.assertEqual(statuses["f_github_rehearsal"], "SKIP")

    def test_nested_namespace_is_caught_with_file_and_line(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp) / "repo"
            repo.mkdir()
            base_sha = _make_base_repo(repo)
            bad_file = repo / "tests/BeeMemoryBank.Integration.Tests/Sub/NestedTests.cs"
            _write_text(
                bad_file,
                "namespace BeeMemoryBank.Integration.Tests.Sub\n"
                "{\n"
                "    public class NestedTests\n"
                "    {\n"
                "        [Fact]\n"
                "        public void FailsDiscovery() {}\n"
                "    }\n"
                "}\n",
            )
            _commit_all(repo, "add nested namespace test")

            out_dir = Path(tmp) / "out"
            buf = io.StringIO()
            with redirect_stdout(buf):
                rc = prepr_check.main([
                    "--repo", str(repo),
                    "--base", base_sha,
                    "--linux", "none",
                    "--no-patterns-file",
                    "--out", str(out_dir),
                ])
            self.assertEqual(rc, 1)
            output = buf.getvalue()
            self.assertIn("tests/BeeMemoryBank.Integration.Tests/Sub/NestedTests.cs:3", output)

    def test_released_migration_byte_and_line_ending_change_caught(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp) / "repo"
            repo.mkdir()
            base_sha = _make_base_repo(repo)
            # Change LF to CRLF only in a released migration.
            mig = repo / "libs/BeeMemoryBank.Storage/Migrations/041_first.sql"
            _write_bytes(mig, b"CREATE TABLE t41 (id INTEGER PRIMARY KEY);\r\n")
            _commit_all(repo, "touch line ending in released migration")

            out_dir = Path(tmp) / "out"
            buf = io.StringIO()
            with redirect_stdout(buf):
                rc = prepr_check.main([
                    "--repo", str(repo),
                    "--base", base_sha,
                    "--linux", "none",
                    "--no-patterns-file",
                    "--out", str(out_dir),
                ])
            self.assertEqual(rc, 1)
            output = buf.getvalue()
            self.assertIn("041_first.sql", output)
            self.assertIn("line endings changed", output)

    def test_duplicate_and_gapped_new_migration_numbers_caught(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp) / "repo"
            repo.mkdir()
            base_sha = _make_base_repo(repo)
            m42a = b"CREATE TABLE t42a (id INTEGER PRIMARY KEY);\n"
            m42b = b"CREATE TABLE t42b (id INTEGER PRIMARY KEY);\n"
            _write_bytes(repo / "libs/BeeMemoryBank.Storage/Migrations/042_alpha.sql", m42a)
            _write_bytes(repo / "libs/BeeMemoryBank.Storage/Migrations/042_beta.sql", m42b)
            _commit_all(repo, "duplicate migration 042")

            out_dir = Path(tmp) / "out"
            buf = io.StringIO()
            with redirect_stdout(buf):
                rc = prepr_check.main([
                    "--repo", str(repo),
                    "--base", base_sha,
                    "--linux", "none",
                    "--no-patterns-file",
                    "--out", str(out_dir),
                ])
            self.assertEqual(rc, 1)
            self.assertIn("duplicate migration number 042", buf.getvalue())

    def test_consecutive_new_migration_with_updated_golden_passes(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp) / "repo"
            repo.mkdir()
            base_sha = _make_base_repo(repo)
            m40 = (repo / "libs/BeeMemoryBank.Storage/Migrations/040_baseline.sql").read_bytes()
            m41 = (repo / "libs/BeeMemoryBank.Storage/Migrations/041_first.sql").read_bytes()
            m42 = b"CREATE TABLE t42 (id INTEGER PRIMARY KEY);\n"
            _write_bytes(repo / "libs/BeeMemoryBank.Storage/Migrations/042_next.sql", m42)
            golden = (
                f"BeeMemoryBank.Storage.Migrations.040_baseline.sql {hashlib.sha256(m40).hexdigest()}\n"
                f"BeeMemoryBank.Storage.Migrations.041_first.sql {hashlib.sha256(m41).hexdigest()}\n"
                f"BeeMemoryBank.Storage.Migrations.042_next.sql {hashlib.sha256(m42).hexdigest()}\n"
            )
            _write_text(repo / "docs/migrations.golden.txt", golden)
            _commit_all(repo, "add consecutive migration 042")

            out_dir = Path(tmp) / "out"
            buf = io.StringIO()
            with redirect_stdout(buf):
                rc = prepr_check.main([
                    "--repo", str(repo),
                    "--base", base_sha,
                    "--linux", "none",
                    "--no-patterns-file",
                    "--out", str(out_dir),
                ])
            self.assertEqual(rc, 0, buf.getvalue())

    def test_gap_in_new_migration_numbers_is_a_warning_not_a_failure(self) -> None:
        # As in 2.12: 046, 047, 049 shipped, 048 was reserved for a branch and never released.
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp) / "repo"
            repo.mkdir()
            base_sha = _make_base_repo(repo)
            m40 = (repo / "libs/BeeMemoryBank.Storage/Migrations/040_baseline.sql").read_bytes()
            m41 = (repo / "libs/BeeMemoryBank.Storage/Migrations/041_first.sql").read_bytes()
            m42 = b"CREATE TABLE t42 (id INTEGER PRIMARY KEY);\n"
            m44 = b"CREATE TABLE t44 (id INTEGER PRIMARY KEY);\n"
            _write_bytes(repo / "libs/BeeMemoryBank.Storage/Migrations/042_next.sql", m42)
            _write_bytes(repo / "libs/BeeMemoryBank.Storage/Migrations/044_after_gap.sql", m44)
            golden = (
                f"BeeMemoryBank.Storage.Migrations.040_baseline.sql {hashlib.sha256(m40).hexdigest()}\n"
                f"BeeMemoryBank.Storage.Migrations.041_first.sql {hashlib.sha256(m41).hexdigest()}\n"
                f"BeeMemoryBank.Storage.Migrations.042_next.sql {hashlib.sha256(m42).hexdigest()}\n"
                f"BeeMemoryBank.Storage.Migrations.044_after_gap.sql {hashlib.sha256(m44).hexdigest()}\n"
            )
            _write_text(repo / "docs/migrations.golden.txt", golden)
            _commit_all(repo, "add 042 and 044, 043 never shipped")

            out_dir = Path(tmp) / "out"
            buf = io.StringIO()
            with redirect_stdout(buf):
                rc = prepr_check.main([
                    "--repo", str(repo),
                    "--base", base_sha,
                    "--linux", "none",
                    "--no-patterns-file",
                    "--out", str(out_dir),
                ])
            self.assertEqual(rc, 0, buf.getvalue())
            self.assertIn("gap in numbering", buf.getvalue())

    def test_claude_md_is_not_an_internal_path_and_warn_rules_do_not_fail(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp) / "repo"
            repo.mkdir()
            base_sha = _make_base_repo(repo)
            _write_text(repo / "CLAUDE.md", "@AGENTS.md\n")
            _write_text(repo / "src/Note.cs", "// handled by the night shift\n")
            _commit_all(repo, "pointer file and a note")
            rules = Path(tmp) / "rules.json"
            rules.write_text(json.dumps({"rules": [
                {"id": 7, "pattern": r"\bnight shift\b", "scope": "line", "severity": "warn"},
            ]}), encoding="utf-8")

            buf = io.StringIO()
            with redirect_stdout(buf):
                rc = prepr_check.main([
                    "--repo", str(repo),
                    "--base", base_sha,
                    "--linux", "none",
                    "--no-patterns-file",
                    "--private-rules", str(rules),
                    "--out", str(Path(tmp) / "out"),
                ])
            self.assertEqual(rc, 0, buf.getvalue())
            self.assertNotIn("internal path pattern: CLAUDE.md", buf.getvalue())
            self.assertIn("private rule #7", buf.getvalue())

            buf = io.StringIO()
            with redirect_stdout(buf):
                rc = prepr_check.main([
                    "--repo", str(repo),
                    "--base", base_sha,
                    "--linux", "none",
                    "--no-patterns-file",
                    "--private-rules", str(rules),
                    "--strict-hygiene",
                    "--out", str(Path(tmp) / "out2"),
                ])
            self.assertEqual(rc, 1, buf.getvalue())

    def test_cyrillic_blocked_outside_allowed_and_permitted_inside_allowed(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp) / "repo"
            repo.mkdir()
            base_sha = _make_base_repo(repo)
            cyr_word = "\u041f\u0440\u0438\u0432\u0435\u0442"
            # Allowed Russian files should pass
            _write_text(
                repo / "mobile/BeeMemoryBank.Mobile/Resources/Strings/AppResources.ru.resx",
                f"<data><value>{cyr_word}</value></data>\n",
            )
            _write_text(
                repo / "tests/BeeMemoryBank.Search.Tests/RussianStemmerGoldenTests.cs",
                f"// {cyr_word}\n",
            )
            _commit_all(repo, "allowed cyrillic files")

            out_ok = Path(tmp) / "out_ok"
            buf_ok = io.StringIO()
            with redirect_stdout(buf_ok):
                rc_ok = prepr_check.main([
                    "--repo", str(repo),
                    "--base", base_sha,
                    "--linux", "none",
                    "--no-patterns-file",
                    "--out", str(out_ok),
                ])
            self.assertEqual(rc_ok, 0, buf_ok.getvalue())

            # Cyrillic in regular .cs must fail with file:line
            _write_text(
                repo / "libs/Sample.cs",
                f"public class Sample\n{{\n    // {cyr_word}\n}}\n",
            )
            _commit_all(repo, "add cyrillic in regular cs")

            out_bad = Path(tmp) / "out_bad"
            buf_bad = io.StringIO()
            with redirect_stdout(buf_bad):
                rc_bad = prepr_check.main([
                    "--repo", str(repo),
                    "--base", base_sha,
                    "--linux", "none",
                    "--no-patterns-file",
                    "--out", str(out_bad),
                ])
            self.assertEqual(rc_bad, 1)
            self.assertIn("libs/Sample.cs:3", buf_bad.getvalue())

    def test_private_rules_and_patterns_file_print_only_rule_numbers(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp) / "repo"
            repo.mkdir()
            base_sha = _make_base_repo(repo)

            secret_token = "xyzzy_private_marker_991"
            pattern_token = "plugh_personal_marker_772"
            _write_text(
                repo / "libs/Leak.cs",
                f"public class Leak\n{{\n    // {secret_token}\n    // {pattern_token}\n}}\n",
            )
            _commit_all(repo, "add private rule match")

            rules_file = Path(tmp) / "private.json"
            rules_file.write_text(
                json.dumps({
                    "version": 1,
                    "rules": [
                        {
                            "id": 42,
                            "purpose": "TOP_SECRET_PURPOSE_TEXT",
                            "pattern": secret_token,
                            "ignore_case": True,
                            "scope": "both",
                        }
                    ],
                }),
                encoding="utf-8",
            )
            patterns_file = Path(tmp) / "patterns.txt"
            patterns_file.write_text(f"# comment\nallow-cyrillic\n{pattern_token}\n", encoding="utf-8")

            out_dir = Path(tmp) / "out"
            buf = io.StringIO()
            with redirect_stdout(buf):
                rc = prepr_check.main([
                    "--repo", str(repo),
                    "--base", base_sha,
                    "--linux", "none",
                    "--private-rules", str(rules_file),
                    "--patterns-file", str(patterns_file),
                    "--out", str(out_dir),
                ])
            self.assertEqual(rc, 1)
            output = buf.getvalue() + (out_dir / "summary.txt").read_text(encoding="utf-8") + (out_dir / "summary.json").read_text(encoding="utf-8")
            self.assertIn("private rule #42 at libs/Leak.cs:3", output)
            self.assertIn("patterns rule #1 at libs/Leak.cs:4", output)
            self.assertNotIn(secret_token, output)
            self.assertNotIn(pattern_token, output)
            self.assertNotIn("TOP_SECRET_PURPOSE_TEXT", output)

    def test_default_base_semver_and_rehearsal_dry_run(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp) / "repo"
            repo.mkdir()
            _make_base_repo(repo)
            _write_text(repo / "README.md", "hello\n")
            sha_210 = _commit_all(repo, "release 2.10.0")
            _git(repo, "branch", "release-2.10.0", sha_210)
            _write_text(repo / "README.md", "hello 2\n")
            _commit_all(repo, "post release")

            out_dir = Path(tmp) / "out"
            buf = io.StringIO()
            with redirect_stdout(buf):
                rc = prepr_check.main([
                    "--repo", str(repo),
                    "--linux", "none",
                    "--no-patterns-file",
                    "--github-rehearsal",
                    "--dry-run",
                    "--out", str(out_dir),
                ])
            self.assertEqual(rc, 0, buf.getvalue())
            output = buf.getvalue()
            self.assertIn("release-2.10.0", output)
            self.assertIn("shard 0:", output)
            self.assertIn("shard 3:", output)
            self.assertIn("PublishedFolders", output)

    def test_explicit_linux_node_without_runner_returns_usage_error(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            repo = Path(tmp) / "repo"
            repo.mkdir()
            base_sha = _make_base_repo(repo)
            out_dir = Path(tmp) / "out"
            rc = prepr_check.main([
                "--repo", str(repo),
                "--base", base_sha,
                "--linux", "custom-linux-node",
                "--no-patterns-file",
                "--out", str(out_dir),
            ])
            self.assertEqual(rc, 2)


if __name__ == "__main__":
    unittest.main()
