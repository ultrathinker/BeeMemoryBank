#!/usr/bin/env python3
"""Pre-PR verification tool for BeeMemoryBank (BMB-401).

Runs fast local checks and optional Linux node checks before opening a PR or
merging into the main branch:
  a. Test namespaces in tests/BeeMemoryBank.Integration.Tests (no nested namespaces)
  b. Linux shard coverage (scripts/run-test-shard.sh coverage 0 and self-test)
  c. Released migrations (raw byte-for-byte immutability + consecutive numbering)
  d. Linux every_os tests from tools/dist-tests/suite.json (listed == executed)
  e. Diff hygiene (added lines and paths: Cyrillic, generic hints, private rules)
  f. Optional --github-rehearsal (all 4 CI shards matching build.yml; supports --dry-run)

Exit codes:
  0  all checks OK (or SKIP with an allowed reason)
  1  one or more checks FAILED
  2  invocation, git, or configuration error
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import shlex
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET
from dataclasses import dataclass, field
from pathlib import Path
from typing import Dict, List, Optional, Sequence, Set, Tuple

INTEGRATION_DIR = "tests/BeeMemoryBank.Integration.Tests"
INTEGRATION_CSPROJ = "tests/BeeMemoryBank.Integration.Tests/BeeMemoryBank.Integration.Tests.csproj"
EXPECTED_INTEGRATION_NS = "BeeMemoryBank.Integration.Tests"
MIGRATIONS_DIR = "libs/BeeMemoryBank.Storage/Migrations"
MIGRATIONS_GOLDEN = "docs/migrations.golden.txt"
SUITE_JSON_PATH = "tools/dist-tests/suite.json"
RUN_SHARD_SCRIPT = "scripts/run-test-shard.sh"

# Product paths allowed to contain Cyrillic text.
RU_ALLOWED: Set[str] = {
    "mobile/BeeMemoryBank.Mobile/Resources/Strings/AppResources.ru.resx",
    "mobile/BeeMemoryBank.FullIos/Resources/Strings/AppResources.ru.resx",
    "mobile/BeeMemoryBank.FullIos/Platforms/iOS/ru.lproj/InfoPlist.strings",
    "tests/BeeMemoryBank.Search.Tests/RussianStemmerGoldenTests.cs",
    "tests/BeeMemoryBank.Storage.Tests/FtsQueryWiringTests.cs",
}

CYRILLIC_RE = re.compile(r"[\u0400-\u04FF\u0500-\u052F\u2DE0-\u2DFF\uA640-\uA69F]")

# Working notes that do not belong in the repository. CLAUDE.md is a tracked file of the repository (it points at
# AGENTS.md), so it is not on this list.
KITCHEN_PATH_RE = re.compile(
    r"(^|/)(docs/(reviews|tasks|brie[f]s|reports|handove[r])s?/|"
    r"[^/]*(review|REVIEW|handove[r]|HANDOVE[R]|HANDOFF|brie[f]|BRIE[F]|WORKLOG|worklog)[^/]*\.(md|txt)$|"
    r"_work/|\.claude/)"
)

# Machine-local paths and private address ranges (advisory). Project-specific word lists - names of people, machines,
# tools, process notes - belong in the private rules file (--private-rules, "severity": "warn" for advisory ones), not
# here. The character classes keep this definition from matching itself.
KITCHEN_WORDS_RE = re.compile(
    r"\b(AI_TEM[P]|C:\\\\User[s]|192\.168\.|100\.64\.)",
    re.IGNORECASE,
)

MIGRATION_NUM_RE = re.compile(r"^(\d+)_.*\.sql$", re.IGNORECASE)
RELEASE_REF_RE = re.compile(r"^(?:release-|v)(\d+(?:\.\d+)*)(?:-(.+))?$")
TEST_ATTR_RE = re.compile(r"\[(?:Fact|Theory|SkippableFact|SkippableTheory)\b")
NS_FILE_RE = re.compile(r"^\s*namespace\s+([A-Za-z0-9_.]+)\s*;")
NS_BLOCK_RE = re.compile(r"^\s*namespace\s+([A-Za-z0-9_.]+)\s*(?:\{|$)")
CLASS_DECL_RE = re.compile(
    r"^\s*((?:(?:public|internal|private|protected|sealed|abstract|static|partial|new|unsafe)\s+)*)"
    r"class\s+([A-Za-z_][A-Za-z0-9_]*)\b"
)


class UsageError(Exception):
    """Raised for invalid invocation arguments, missing git refs, or malformed config."""


@dataclass
class CheckResult:
    key: str
    title: str
    status: str  # OK | FAIL | SKIP
    summary: str
    duration_secs: float = 0.0
    details: List[str] = field(default_factory=list)
    warnings: List[str] = field(default_factory=list)


def run_git(repo: Path, args: Sequence[str], *, text: bool = True) -> subprocess.CompletedProcess:
    return subprocess.run(
        ["git", "-C", str(repo), *args],
        capture_output=True,
        text=text,
        encoding="utf-8" if text else None,
        errors="replace" if text else None,
    )


def git_stdout(repo: Path, args: Sequence[str], *, text: bool = True):
    res = run_git(repo, args, text=text)
    if res.returncode != 0:
        err = res.stderr if isinstance(res.stderr, str) else res.stderr.decode("utf-8", "replace")
        raise UsageError(f"git {' '.join(args)} failed: {err.strip()}")
    return res.stdout


def resolve_commit(repo: Path, ref: str) -> str:
    return git_stdout(repo, ["rev-parse", "--verify", f"{ref}^{{commit}}"]).strip()


def _parse_version_key(short_name: str) -> Optional[Tuple[Tuple[int, ...], int, str]]:
    m = RELEASE_REF_RE.match(short_name)
    if not m:
        return None
    nums = tuple(int(part) for part in m.group(1).split("."))
    is_final = 1 if m.group(2) is None else 0
    suffix = m.group(2) or ""
    return (nums, is_final, suffix)


def resolve_default_base(repo: Path, head_sha: str) -> Tuple[str, str]:
    """Find the most recent release commit (origin/release-* -> release-* -> v* tags)."""
    groups = [
        ("refs/remotes/origin/release-*", "refs/remotes/origin/"),
        ("refs/heads/release-*", "refs/heads/"),
        ("refs/tags/v*", "refs/tags/"),
    ]
    for pattern, prefix in groups:
        out = git_stdout(repo, ["for-each-ref", pattern, "--format=%(refname) %(objectname)"])
        candidates: List[Tuple[Tuple[int, ...], int, str, str, str]] = []
        for line in out.splitlines():
            if not line.strip():
                continue
            refname, sha = line.split(" ", 1)
            short = refname[len(prefix):] if refname.startswith(prefix) else refname
            key = _parse_version_key(short)
            if key is None:
                continue
            candidates.append((key[0], key[1], key[2], refname, sha))
        if not candidates:
            continue
        # Prefer refs that are ancestors of head_sha; otherwise take the highest version.
        ancestors = []
        for item in candidates:
            chk = run_git(repo, ["merge-base", "--is-ancestor", item[4], head_sha])
            if chk.returncode == 0:
                ancestors.append(item)
        pool = ancestors if ancestors else candidates
        pool.sort(key=lambda x: (x[0], x[1], x[2]), reverse=True)
        chosen = pool[0]
        display = chosen[3]
        if display.startswith("refs/remotes/"):
            display = display[len("refs/remotes/"):]
        elif display.startswith("refs/heads/"):
            display = display[len("refs/heads/"):]
        elif display.startswith("refs/tags/"):
            display = display[len("refs/tags/"):]
        return display, chosen[4]
    raise UsageError("Could not auto-detect --base (no release-* branch or v* tag found); pass --base explicitly.")


# ---------------------------------------------------------------------------
# Check (a): Integration test namespaces
# ---------------------------------------------------------------------------

def strip_csharp_comments_and_strings(source: str) -> str:
    """Replace comments and string/char literals with spaces while preserving newlines."""
    out: List[str] = []
    i = 0
    n = len(source)
    while i < n:
        ch = source[i]
        nxt = source[i + 1] if i + 1 < n else ""
        # Line comment
        if ch == "/" and nxt == "/":
            out.append("  ")
            i += 2
            while i < n and source[i] != "\n":
                out.append(" ")
                i += 1
            continue
        # Block comment
        if ch == "/" and nxt == "*":
            out.append("  ")
            i += 2
            while i < n:
                if source[i] == "*" and i + 1 < n and source[i + 1] == "/":
                    out.append("  ")
                    i += 2
                    break
                out.append("\n" if source[i] == "\n" else " ")
                i += 1
            continue
        # Verbatim or interpolated verbatim string @"..." / $@"..." / @$"..."
        if (ch == "@" and nxt == '"') or (
            ch in ("$", "@") and nxt in ("$", "@") and i + 2 < n and source[i + 2] == '"' and ch != nxt
        ):
            prefix_len = 2 if ch == "@" else 3
            out.append(" " * prefix_len)
            i += prefix_len
            while i < n:
                if source[i] == '"':
                    if i + 1 < n and source[i + 1] == '"':
                        out.append("  ")
                        i += 2
                        continue
                    out.append(" ")
                    i += 1
                    break
                out.append("\n" if source[i] == "\n" else " ")
                i += 1
            continue
        # Regular / interpolated string
        if ch == '"' or (ch == "$" and nxt == '"'):
            prefix_len = 2 if ch == "$" else 1
            out.append(" " * prefix_len)
            i += prefix_len
            while i < n:
                if source[i] == "\\":
                    if i + 1 < n:
                        out.append("\n" if source[i + 1] == "\n" else "  ")
                        i += 2
                    else:
                        i += 1
                    continue
                if source[i] == '"':
                    out.append(" ")
                    i += 1
                    break
                out.append("\n" if source[i] == "\n" else " ")
                i += 1
            continue
        # Char literal
        if ch == "'":
            out.append(" ")
            i += 1
            while i < n:
                if source[i] == "\\":
                    if i + 1 < n:
                        out.append("  ")
                        i += 2
                    else:
                        i += 1
                    continue
                if source[i] == "'":
                    out.append(" ")
                    i += 1
                    break
                out.append("\n" if source[i] == "\n" else " ")
                i += 1
            continue
        out.append(ch)
        i += 1
    return "".join(out)


@dataclass
class CSharpClassInfo:
    line: int
    full_name: str
    short_name: str
    is_static: bool
    namespace: Optional[str]
    has_test_attr: bool


def extract_csharp_classes(source: str) -> Tuple[bool, List[CSharpClassInfo]]:
    """Parse C# source for class declarations, enclosing namespaces, and test attributes."""
    cleaned = strip_csharp_comments_and_strings(source)
    lines = cleaned.splitlines()
    file_has_test_attr = bool(TEST_ATTR_RE.search(cleaned))

    file_ns: Optional[str] = None
    ns_stack: List[Tuple[str, int]] = []
    class_stack: List[Tuple[str, int]] = []
    brace_depth = 0

    raw_records: List[Tuple[int, str, str, bool, Optional[str], int, int]] = []
    pending_class: Optional[Tuple[int, str, str, bool, Optional[str]]] = None
    pending_ns: Optional[str] = None

    for idx, line in enumerate(lines, start=1):
        m_fs = NS_FILE_RE.match(line)
        if m_fs and brace_depth == 0:
            file_ns = m_fs.group(1)
        else:
            m_bs = NS_BLOCK_RE.match(line)
            if m_bs:
                pending_ns = m_bs.group(1)

        m_cls = CLASS_DECL_RE.match(line)
        if m_cls:
            mods = m_cls.group(1).split()
            cname = m_cls.group(2)
            is_static = "static" in mods
            cur_ns = ns_stack[-1][0] if ns_stack else file_ns
            full_cname = f"{class_stack[-1][0]}+{cname}" if class_stack else cname
            pending_class = (idx, full_cname, cname, is_static, cur_ns)

        for ch in line:
            if ch == "{":
                brace_depth += 1
                if pending_ns is not None:
                    ns_stack.append((pending_ns, brace_depth))
                    pending_ns = None
                if pending_class is not None:
                    c_line, full_cname, short_cname, is_static, cur_ns = pending_class
                    class_stack.append((full_cname, brace_depth))
                    raw_records.append((c_line, full_cname, short_cname, is_static, cur_ns, idx, -1))
                    pending_class = None
            elif ch == "}":
                while class_stack and class_stack[-1][1] == brace_depth:
                    closed_name, _ = class_stack.pop()
                    for r_i in range(len(raw_records) - 1, -1, -1):
                        rec = raw_records[r_i]
                        if rec[1] == closed_name and rec[6] == -1:
                            raw_records[r_i] = (*rec[:6], idx)
                            break
                while ns_stack and ns_stack[-1][1] == brace_depth:
                    ns_stack.pop()
                brace_depth = max(0, brace_depth - 1)

        if pending_class is not None and ";" in line and "{" not in line:
            c_line, full_cname, short_cname, is_static, cur_ns = pending_class
            raw_records.append((c_line, full_cname, short_cname, is_static, cur_ns, idx, idx))
            pending_class = None

    classes: List[CSharpClassInfo] = []
    for c_line, full_cname, short_cname, is_static, cur_ns, start_l, end_l in raw_records:
        body_text = "\n".join(lines[start_l - 1:(end_l if end_l >= start_l else len(lines))])
        classes.append(
            CSharpClassInfo(
                line=c_line,
                full_name=full_cname,
                short_name=short_cname,
                is_static=is_static,
                namespace=cur_ns,
                has_test_attr=bool(TEST_ATTR_RE.search(body_text)),
            )
        )
    return file_has_test_attr, classes


def read_blobs_batch(repo: Path, ref: str, paths: Sequence[str]) -> Dict[str, bytes]:
    """Read multiple blobs from git in a single `git cat-file --batch` invocation."""
    if not paths:
        return {}
    spec_input = "".join(f"{ref}:{p}\n" for p in paths).encode("utf-8")
    proc = subprocess.run(
        ["git", "-C", str(repo), "cat-file", "--batch"],
        input=spec_input,
        capture_output=True,
    )
    if proc.returncode != 0:
        raise UsageError(f"git cat-file --batch failed: {proc.stderr.decode('utf-8', 'replace').strip()}")
    data = proc.stdout
    pos = 0
    results: Dict[str, bytes] = {}
    for p in paths:
        nl = data.find(b"\n", pos)
        if nl == -1:
            raise UsageError(f"Unexpected end of git cat-file --batch output for {p}")
        header = data[pos:nl].decode("utf-8", "replace")
        pos = nl + 1
        if header.endswith(" missing"):
            raise UsageError(f"Missing git blob {ref}:{p}")
        parts = header.rsplit(" ", 2)
        size = int(parts[2])
        results[p] = data[pos:pos + size]
        pos += size + 1  # trailing LF after blob payload
    return results


def find_integration_namespace_issues(repo: Path, head_sha: str) -> Tuple[int, List[str]]:
    """Scan all .cs files in Integration.Tests at head_sha for test classes outside root namespace."""
    tree_out = git_stdout(repo, ["ls-tree", "-r", "--name-only", head_sha, "--", INTEGRATION_DIR])
    cs_paths = sorted(
        p for p in tree_out.splitlines()
        if p.endswith(".cs") and "/bin/" not in p and "/obj/" not in p
    )
    blobs = read_blobs_batch(repo, head_sha, cs_paths)
    findings: List[str] = []
    scanned = 0
    for rel in cs_paths:
        scanned += 1
        text = blobs[rel].decode("utf-8-sig", "replace")
        file_has_test_attr, classes = extract_csharp_classes(text)

        for cls in classes:
            if cls.is_static:
                continue
            looks_like_test = cls.has_test_attr or cls.full_name.endswith("Tests") or (
                file_has_test_attr and "Tests" in cls.full_name
            )
            if not looks_like_test:
                continue
            if cls.namespace != EXPECTED_INTEGRATION_NS:
                ns_label = cls.namespace if cls.namespace else "<global>"
                findings.append(
                    f"{rel}:{cls.line}: test class {cls.full_name} is in namespace '{ns_label}' "
                    f"(expected '{EXPECTED_INTEGRATION_NS}')"
                )
            elif "Tests" not in cls.full_name:
                findings.append(
                    f"{rel}:{cls.line}: test class {cls.full_name} does not contain 'Tests' in its name "
                    f"(would be rejected by {RUN_SHARD_SCRIPT})"
                )
    return scanned, findings


def check_test_namespaces(repo: Path, head_sha: str) -> CheckResult:
    t0 = time.monotonic()
    scanned, findings = find_integration_namespace_issues(repo, head_sha)
    dt = time.monotonic() - t0
    if findings:
        return CheckResult(
            key="a_test_namespaces",
            title="Test namespaces (Integration.Tests)",
            status="FAIL",
            summary=f"{len(findings)} violation(s) across {scanned} C# files",
            duration_secs=dt,
            details=findings,
        )
    return CheckResult(
        key="a_test_namespaces",
        title="Test namespaces (Integration.Tests)",
        status="OK",
        summary=f"all test classes in {scanned} C# files use {EXPECTED_INTEGRATION_NS}",
        duration_secs=dt,
    )


# ---------------------------------------------------------------------------
# Check (c): Released migrations immutability + new numbering
# ---------------------------------------------------------------------------

def parse_migrations_golden(raw_bytes: bytes) -> Dict[str, str]:
    """Parse docs/migrations.golden.txt into {filename: sha256_hex}."""
    entries: Dict[str, str] = {}
    prefix = "BeeMemoryBank.Storage.Migrations."
    for line in raw_bytes.decode("utf-8-sig", "replace").splitlines():
        line = line.strip()
        if not line:
            continue
        parts = line.split()
        if len(parts) != 2:
            continue
        res_name, digest = parts
        fname = res_name[len(prefix):] if res_name.startswith(prefix) else res_name
        entries[fname] = digest.lower()
    return entries


def list_tree_paths(repo: Path, ref: str, directory: str) -> List[str]:
    res = run_git(repo, ["ls-tree", "-r", "--name-only", ref, "--", directory])
    if res.returncode != 0:
        return []
    return sorted(p for p in res.stdout.splitlines() if p.strip())


def file_exists_in_ref(repo: Path, ref: str, path: str) -> bool:
    return run_git(repo, ["cat-file", "-e", f"{ref}:{path}"]).returncode == 0


def read_blob_bytes(repo: Path, ref: str, path: str) -> bytes:
    return git_stdout(repo, ["show", f"{ref}:{path}"], text=False)


def check_released_migrations(repo: Path, base_sha: str, head_sha: str) -> CheckResult:
    t0 = time.monotonic()
    issues: List[str] = []
    gap_warnings: List[str] = []

    base_paths = set(list_tree_paths(repo, base_sha, MIGRATIONS_DIR))
    head_paths = set(list_tree_paths(repo, head_sha, MIGRATIONS_DIR))

    # Also include any files pinned by MigrationManifestTests golden at base.
    base_golden: Dict[str, str] = {}
    if file_exists_in_ref(repo, base_sha, MIGRATIONS_GOLDEN):
        base_golden = parse_migrations_golden(read_blob_bytes(repo, base_sha, MIGRATIONS_GOLDEN))
        for fname in base_golden:
            base_paths.add(f"{MIGRATIONS_DIR}/{fname}")

    for path in sorted(base_paths):
        if not file_exists_in_ref(repo, head_sha, path):
            issues.append(f"{path}: released migration missing or renamed in head")
            continue
        if file_exists_in_ref(repo, base_sha, path):
            base_bytes = read_blob_bytes(repo, base_sha, path)
            head_bytes = read_blob_bytes(repo, head_sha, path)
            if base_bytes != head_bytes:
                b_sha = hashlib.sha256(base_bytes).hexdigest()[:12]
                h_sha = hashlib.sha256(head_bytes).hexdigest()[:12]
                line_note = ""
                if base_bytes.replace(b"\r\n", b"\n") == head_bytes.replace(b"\r\n", b"\n"):
                    line_note = " (line endings changed)"
                issues.append(f"{path}: released migration bytes changed ({b_sha} -> {h_sha}){line_note}")
        elif path.startswith(MIGRATIONS_DIR + "/"):
            fname = path[len(MIGRATIONS_DIR) + 1:]
            if fname in base_golden:
                head_sha256 = hashlib.sha256(read_blob_bytes(repo, head_sha, path)).hexdigest()
                if head_sha256 != base_golden[fname]:
                    issues.append(f"{path}: differs from base golden hash ({base_golden[fname][:12]} -> {head_sha256[:12]})")

    # Numbering checks on .sql migrations.
    base_sql = [p for p in sorted(base_paths) if p.lower().endswith(".sql")]
    head_sql = [p for p in sorted(head_paths) if p.lower().endswith(".sql")]

    base_nums: List[int] = []
    for p in base_sql:
        fname = os.path.basename(p)
        m = MIGRATION_NUM_RE.match(fname)
        if m:
            base_nums.append(int(m.group(1)))
    last_base_num = max(base_nums) if base_nums else 0

    seen_head_nums: Dict[int, List[str]] = {}
    new_nums: List[Tuple[int, str]] = []
    for p in head_sql:
        fname = os.path.basename(p)
        m = MIGRATION_NUM_RE.match(fname)
        if not m:
            issues.append(f"{p}: migration filename lacks numeric prefix '<NNN>_name.sql'")
            continue
        num = int(m.group(1))
        seen_head_nums.setdefault(num, []).append(p)
        if p not in base_paths:
            new_nums.append((num, p))

    for num, paths in sorted(seen_head_nums.items()):
        if len(paths) > 1:
            issues.append(f"duplicate migration number {num:03d}: {', '.join(paths)}")

    if new_nums:
        expected_next = last_base_num + 1
        for num, p in sorted(new_nums, key=lambda x: (x[0], x[1])):
            if num <= last_base_num:
                issues.append(
                    f"{p}: new migration number {num:03d} is not after last released migration {last_base_num:03d}"
                )
            elif num != expected_next:
                # A gap is allowed (docs/dev/MIGRATIONS.md: a number reserved for a branch may never ship, as 048 in
                # 2.12); only a reused or an already-released number is an error.
                gap_warnings.append(
                    f"{p}: gap in numbering - expected {expected_next:03d}, found {num:03d} (allowed; never reuse a number)"
                )
                expected_next = num + 1
            else:
                expected_next += 1

    # Verify docs/migrations.golden.txt matches head migrations if present at head.
    if file_exists_in_ref(repo, head_sha, MIGRATIONS_GOLDEN):
        head_golden = parse_migrations_golden(read_blob_bytes(repo, head_sha, MIGRATIONS_GOLDEN))
        head_by_name = {os.path.basename(p): p for p in head_sql}
        for fname, p in sorted(head_by_name.items()):
            actual_sha = hashlib.sha256(read_blob_bytes(repo, head_sha, p)).hexdigest()
            if fname not in head_golden:
                issues.append(f"{MIGRATIONS_GOLDEN}: missing entry for {fname}")
            elif head_golden[fname] != actual_sha:
                issues.append(f"{MIGRATIONS_GOLDEN}: hash mismatch for {fname}")
        for fname in sorted(set(head_golden) - set(head_by_name)):
            issues.append(f"{MIGRATIONS_GOLDEN}: lists missing migration {fname}")

    dt = time.monotonic() - t0
    if issues:
        return CheckResult(
            key="c_released_migrations",
            title="Released migrations (bytes & numbering)",
            status="FAIL",
            summary=f"{len(issues)} issue(s) across {len(head_sql)} migration(s)",
            duration_secs=dt,
            details=issues,
            warnings=gap_warnings,
        )
    return CheckResult(
        key="c_released_migrations",
        title="Released migrations (bytes & numbering)",
        status="OK",
        summary=f"{len(base_sql)} released migration(s) byte-identical; {len(new_nums)} new migration(s)",
        duration_secs=dt,
        warnings=gap_warnings,
    )


# ---------------------------------------------------------------------------
# Check (e): Diff hygiene
# ---------------------------------------------------------------------------

@dataclass
class CompiledRule:
    rule_id: str
    regex: re.Pattern
    scope: str = "both"  # both | line | path
    severity: str = "error"  # error | warn (warn = advisory, a failure only with --strict-hygiene)


def load_private_rules_json(path: Path) -> List[CompiledRule]:
    if not path.is_file():
        raise UsageError(f"--private-rules file not found: {path}")
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except Exception as exc:
        raise UsageError(f"Failed to parse --private-rules JSON {path}: {exc}") from exc
    raw_rules = data.get("rules") if isinstance(data, dict) else data
    if not isinstance(raw_rules, list):
        raise UsageError(f"--private-rules JSON {path} must contain a 'rules' list")
    compiled: List[CompiledRule] = []
    for idx, entry in enumerate(raw_rules, start=1):
        if not isinstance(entry, dict) or "pattern" not in entry:
            raise UsageError(f"Invalid rule entry #{idx} in {path}")
        rid = str(entry.get("id", idx))
        flags = re.IGNORECASE if entry.get("ignore_case", True) else 0
        scope = str(entry.get("scope", "both"))
        if scope not in ("both", "line", "path"):
            raise UsageError(f"Invalid scope {scope!r} for rule #{rid} in {path}")
        severity = str(entry.get("severity", "error"))
        if severity not in ("error", "warn"):
            raise UsageError(f"Invalid severity {severity!r} for rule #{rid} in {path}")
        try:
            rx = re.compile(entry["pattern"], flags)
        except re.error as exc:
            raise UsageError(f"Invalid regex for rule #{rid} in {path}: {exc}") from exc
        compiled.append(CompiledRule(rule_id=rid, regex=rx, scope=scope, severity=severity))
    return compiled


def load_patterns_file(path: Path) -> List[CompiledRule]:
    """Load line-based regex rules (git-guard patterns.txt style). Never echoes pattern text."""
    rules: List[CompiledRule] = []
    num = 0
    with path.open("r", encoding="utf-8", errors="replace") as fh:
        for line in fh:
            s = line.strip()
            if not s or s.startswith("#") or s == "allow-cyrillic":
                continue
            num += 1
            try:
                rx = re.compile(s, re.IGNORECASE)
            except re.error as exc:
                raise UsageError(f"Invalid regex in patterns file rule #{num}: {exc}") from exc
            rules.append(CompiledRule(rule_id=str(num), regex=rx, scope="both"))
    return rules


def check_diff_hygiene(
    repo: Path,
    base_sha: str,
    head_sha: str,
    private_rules_path: Optional[Path],
    patterns_file_path: Optional[Path],
    strict_hygiene: bool,
) -> CheckResult:
    t0 = time.monotonic()

    private_rules = load_private_rules_json(private_rules_path) if private_rules_path else []
    patterns_rules: List[CompiledRule] = []
    patterns_note = "not configured"
    if patterns_file_path is not None:
        if patterns_file_path.is_file():
            patterns_rules = load_patterns_file(patterns_file_path)
            patterns_note = f"{len(patterns_rules)} rules loaded"
        else:
            patterns_note = "file not found (skipped)"

    names_out = git_stdout(repo, ["diff", "--name-status", "--no-renames", base_sha, head_sha])
    diff_out = git_stdout(repo, ["diff", "-U0", "--no-renames", "--no-color", base_sha, head_sha])

    failures: List[str] = []
    warnings: List[str] = []
    changed_count = 0

    for raw in names_out.splitlines():
        if not raw.strip():
            continue
        changed_count += 1
        status, path = raw.split("\t", 1)
        if status == "D":
            continue
        if CYRILLIC_RE.search(path) and path not in RU_ALLOWED:
            failures.append(f"cyrillic in path: {path}")
        if KITCHEN_PATH_RE.search(path):
            failures.append(f"internal path pattern: {path}")
        for rule in private_rules:
            if rule.scope in ("both", "path") and rule.regex.search(path):
                (warnings if rule.severity == "warn" else failures).append(f"private rule #{rule.rule_id} in path {path}")
        for rule in patterns_rules:
            if rule.scope in ("both", "path") and rule.regex.search(path):
                failures.append(f"patterns rule #{rule.rule_id} in path {path}")

    cur_file: Optional[str] = None
    lno = 0
    for line in diff_out.splitlines():
        if line.startswith("+++ "):
            cur_file = line[6:] if line.startswith("+++ b/") else line[4:]
            continue
        if line.startswith("@@"):
            m = re.search(r"\+(\d+)", line)
            lno = int(m.group(1)) if m else 0
            continue
        if line.startswith("+") and not line.startswith("+++"):
            text = line[1:]
            loc = f"{cur_file}:{lno}"
            if cur_file and cur_file not in RU_ALLOWED and CYRILLIC_RE.search(text):
                failures.append(f"cyrillic: {loc}")
            for rule in private_rules:
                if rule.scope in ("both", "line") and rule.regex.search(text):
                    if rule.severity == "warn":
                        warnings.append(f"private rule #{rule.rule_id} (advisory) at {loc}")
                    else:
                        failures.append(f"private rule #{rule.rule_id} at {loc}")
            for rule in patterns_rules:
                if rule.scope in ("both", "line") and rule.regex.search(text):
                    failures.append(f"patterns rule #{rule.rule_id} at {loc}")
            m_kw = KITCHEN_WORDS_RE.search(text)
            if m_kw:
                warnings.append(f"kitchen term [{m_kw.group(0)}] at {loc}: {text.strip()[:140]}")
            lno += 1

    if strict_hygiene and warnings:
        failures.extend(warnings)

    dt = time.monotonic() - t0
    priv_note = f"{len(private_rules)} private rules" if private_rules_path else "no private rules"
    meta = f"{changed_count} changed path(s), {priv_note}, patterns: {patterns_note}"
    if failures:
        return CheckResult(
            key="e_diff_hygiene",
            title="Diff hygiene (added lines & paths)",
            status="FAIL",
            summary=f"{len(failures)} error(s), {len(warnings)} warning(s) ({meta})",
            duration_secs=dt,
            details=failures,
            warnings=warnings,
        )
    return CheckResult(
        key="e_diff_hygiene",
        title="Diff hygiene (added lines & paths)",
        status="OK",
        summary=f"0 errors, {len(warnings)} advisory warning(s) ({meta})",
        duration_secs=dt,
        warnings=warnings,
    )


# ---------------------------------------------------------------------------
# Linux helpers: discovery of every_os classes, remote execution via runner
# ---------------------------------------------------------------------------

def discover_every_os_targets(repo: Path) -> Dict[str, List[str]]:
    """Map each project csproj (relative POSIX path) to fully-qualified every_os class prefixes."""
    suite_file = repo / SUITE_JSON_PATH
    if not suite_file.is_file():
        raise UsageError(f"Missing {SUITE_JSON_PATH}")
    suite = json.loads(suite_file.read_text(encoding="utf-8"))
    eo = suite.get("every_os") or {}
    pattern = eo.get("classes")
    if not pattern:
        return {}
    rx = re.compile(pattern)

    targets: Dict[str, List[str]] = {}
    for csproj in sorted(repo.glob("tests/*/*.Tests.csproj")):
        pdir = csproj.parent
        cs_files: Set[Path] = {
            p.resolve() for p in pdir.rglob("*.cs") if "bin" not in p.parts and "obj" not in p.parts
        }
        try:
            tree = ET.parse(csproj)
            for elem in tree.iter():
                if elem.tag.endswith("Compile") and elem.attrib.get("Include"):
                    inc = elem.attrib["Include"].replace("\\", "/")
                    for m in pdir.glob(inc):
                        if m.suffix == ".cs" and m.is_file():
                            cs_files.add(m.resolve())
        except ET.ParseError:
            pass

        fq_classes: Set[str] = set()
        for cs_path in cs_files:
            _, classes = extract_csharp_classes(cs_path.read_text(encoding="utf-8-sig", errors="replace"))
            for cls in classes:
                if rx.search(cls.short_name):
                    fq = f"{cls.namespace}.{cls.full_name}" if cls.namespace else cls.full_name
                    fq_classes.add(fq)
        if fq_classes:
            rel_proj = csproj.relative_to(repo).as_posix()
            targets[rel_proj] = sorted(fq_classes)
    return targets


def resolve_linux_runner(explicit: Optional[str]) -> Optional[Path]:
    """Resolve the Linux runner script from --linux-runner or BMB_LINUX_RUNNER."""
    if explicit:
        p = Path(explicit)
        if not p.is_file():
            raise UsageError(f"--linux-runner path not found: {explicit}")
        return p
    env_path = os.environ.get("BMB_LINUX_RUNNER")
    if env_path:
        p = Path(env_path)
        if not p.is_file():
            raise UsageError(f"BMB_LINUX_RUNNER path not found: {env_path}")
        return p
    return None


def build_remote_linux_script(every_os_targets: Dict[str, List[str]]) -> str:
    """Build one bash script executed via the Linux runner for checks (b) and (d)."""
    extra_projects = [p for p in sorted(every_os_targets) if p != INTEGRATION_CSPROJ]
    lines = [
        "export DOTNET_CLI_UI_LANGUAGE=en",
        "export VSLANG=1033",
        "export LANG=C.UTF-8",
        "export LC_ALL=C.UTF-8",
        "export DOTNET_hostBuilder__reloadConfigOnChange=false",
        "export DOTNET_USE_POLLING_FILE_WATCHER=1",
        "overall_rc=0",
        "int_build_rc=0",
        f"echo '=== PREPR_SECTION:BUILD_INTEGRATION ==='",
        f"dotnet restore {shlex.quote(INTEGRATION_CSPROJ)} && "
        f"dotnet build {shlex.quote(INTEGRATION_CSPROJ)} --no-restore -c Release -m:2 -nr:false || int_build_rc=$?",
        'echo "PREPR_INT_BUILD_RC=$int_build_rc"',
        'if [ "$int_build_rc" -ne 0 ]; then overall_rc=1; fi',
        "echo '=== PREPR_SECTION:COVERAGE ==='",
        "cov_rc=0",
        "selftest_rc=0",
        'if [ "$int_build_rc" -eq 0 ]; then',
        f"  {RUN_SHARD_SCRIPT} coverage 0 || cov_rc=$?",
        f"  if grep -qE '^[[:space:]]*self-test\\)' {RUN_SHARD_SCRIPT}; then",
        f"    {RUN_SHARD_SCRIPT} self-test 0 || selftest_rc=$?",
        "  else",
        "    selftest_rc=99",
        "  fi",
        "else",
        "  cov_rc=1",
        "  selftest_rc=1",
        "fi",
        'echo "PREPR_COVERAGE_RC=$cov_rc PREPR_SELFTEST_RC=$selftest_rc"',
        'if [ "$cov_rc" -ne 0 ] || { [ "$selftest_rc" -ne 0 ] && [ "$selftest_rc" -ne 99 ]; }; then overall_rc=1; fi',
        "echo '=== PREPR_SECTION:EVERY_OS ==='",
        'trx_dir="${BMB_RESULTS:-${TMPDIR:-/tmp}}/prepr-every-os-$$"',
        'mkdir -p "$trx_dir"',
    ]

    for proj in extra_projects:
        qproj = shlex.quote(proj)
        slug = re.sub(r"[^A-Za-z0-9_.-]+", "_", proj)
        lines.extend([
            f"echo '=== PREPR_EVERY_OS_BUILD:{proj} ==='",
            f"bld_rc_{slug.replace('.', '_')}=0",
            f"dotnet restore {qproj} && dotnet build {qproj} --no-restore -c Release -m:2 -nr:false || bld_rc_{slug.replace('.', '_')}=$?",
            f'echo "PREPR_PROJECT_BUILD_RC:{proj}=$bld_rc_{slug.replace(".", "_")}"',
        ])

    for idx, (proj, fq_classes) in enumerate(sorted(every_os_targets.items())):
        qproj = shlex.quote(proj)
        flt = "|".join(f"FullyQualifiedName~{cls}." for cls in fq_classes)
        qflt = shlex.quote(flt)
        trx_name = f"every_os_{idx}.trx"
        if proj == INTEGRATION_CSPROJ:
            build_var = "$int_build_rc"
        else:
            slug = re.sub(r"[^A-Za-z0-9_.-]+", "_", proj).replace(".", "_")
            build_var = f"$bld_rc_{slug}"

        py_trx = (
            "import sys, xml.etree.ElementTree as ET; "
            "r = ET.parse(sys.argv[1]).getroot(); "
            "ns = {'t': 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010'}; "
            "c = r.find('.//t:ResultSummary/t:Counters', ns); "
            "defs = {u.get('id'): ((u.find('t:TestMethod', ns).get('className') or '').split(',')[0].strip() "
            "if u.find('t:TestMethod', ns) is not None else '') "
            "for u in r.findall('.//t:TestDefinitions/t:UnitTest', ns)}; "
            "cls_counts = {}; "
            "[cls_counts.__setitem__(defs.get(x.get('testId')) or x.get('testName', '').split('(', 1)[0].rsplit('.', 1)[0], "
            "cls_counts.get(defs.get(x.get('testId')) or x.get('testName', '').split('(', 1)[0].rsplit('.', 1)[0], 0) + 1) "
            "for x in r.findall('.//t:Results/t:UnitTestResult', ns)]; "
            "print('PREPR_TRX_COUNTERS:' + ' '.join(f'{k}={v}' for k, v in sorted(c.attrib.items())) if c is not None else 'PREPR_TRX_COUNTERS:missing'); "
            "print('PREPR_TRX_CLASSES:' + '|'.join(f'{k}={v}' for k, v in sorted(cls_counts.items())))"
        )
        lines.extend([
            f"echo '=== PREPR_EVERY_OS_PROJECT:{proj} ==='",
            f'if [ "{build_var}" -eq 0 ]; then',
            "  list_rc=0",
            "  echo '--- PREPR_LIST_BEGIN ---'",
            f"  dotnet test {qproj} --no-build -c Release --list-tests --filter {qflt} || list_rc=$?",
            "  echo '--- PREPR_LIST_END ---'",
            '  echo "PREPR_LIST_RC=$list_rc"',
            "  run_rc=0",
            "  echo '--- PREPR_RUN_BEGIN ---'",
            f"  dotnet test {qproj} --no-build -c Release --verbosity normal --filter {qflt} "
            f'--blame-hang-timeout 300s --blame-hang-dump-type none '
            f'--logger "trx;LogFileName={trx_name}" --results-directory "$trx_dir" || run_rc=$?',
            "  echo '--- PREPR_RUN_END ---'",
            '  echo "PREPR_RUN_RC=$run_rc"',
            f'  if [ -f "$trx_dir/{trx_name}" ]; then python3 -c {shlex.quote(py_trx)} "$trx_dir/{trx_name}"; else echo "PREPR_TRX_COUNTERS:missing"; fi',
            '  if [ "$list_rc" -ne 0 ] || [ "$run_rc" -ne 0 ]; then overall_rc=1; fi',
            "else",
            "  echo 'PREPR_LIST_RC=1'",
            "  echo 'PREPR_RUN_RC=1'",
            "  echo 'PREPR_TRX_COUNTERS:build_failed'",
            "  overall_rc=1",
            "fi",
        ])

    lines.append('exit "$overall_rc"')
    return "\n".join(lines)


def _extract_listed_tests(block_lines: List[str]) -> List[str]:
    tests: List[str] = []
    in_list = False
    for raw in block_lines:
        s = raw.strip()
        if not in_list:
            if s == "The following Tests are available:":
                in_list = True
            continue
        if not s:
            continue
        tests.append(s)
    return tests


def _class_of_test(test_name: str) -> str:
    head = test_name.split("(", 1)[0]
    if "." in head:
        return head.rsplit(".", 1)[0]
    return head


def parse_linux_output(
    raw_output: str,
    proc_rc: int,
    every_os_targets: Dict[str, List[str]],
    dt: float,
) -> Tuple[CheckResult, CheckResult]:
    lines = raw_output.splitlines()

    # Split sections
    sec_cov: List[str] = []
    sec_eo: List[str] = []
    cur = None
    for ln in lines:
        if ln.strip() == "=== PREPR_SECTION:COVERAGE ===":
            cur = sec_cov
            continue
        if ln.strip() == "=== PREPR_SECTION:EVERY_OS ===":
            cur = sec_eo
            continue
        if ln.strip() == "=== PREPR_SECTION:BUILD_INTEGRATION ===":
            cur = None
            continue
        if cur is not None:
            cur.append(ln)

    # Parse (b) coverage + self-test
    cov_rc: Optional[int] = None
    selftest_rc: Optional[int] = None
    cov_lines: List[str] = []
    for ln in sec_cov:
        m = re.match(r"^PREPR_COVERAGE_RC=(\d+)\s+PREPR_SELFTEST_RC=(\d+)$", ln.strip())
        if m:
            cov_rc = int(m.group(1))
            selftest_rc = int(m.group(2))
        elif ln.strip():
            cov_lines.append(ln.strip())

    if cov_rc is None:
        cov_res = CheckResult(
            key="b_linux_shard_coverage",
            title="Linux shard coverage (coverage 0 + self-test)",
            status="FAIL",
            summary=f"remote run aborted before coverage completed (runner rc={proc_rc})",
            duration_secs=dt,
            details=lines[-20:],
        )
    elif cov_rc != 0 or (selftest_rc not in (0, 99)):
        cov_res = CheckResult(
            key="b_linux_shard_coverage",
            title="Linux shard coverage (coverage 0 + self-test)",
            status="FAIL",
            summary=f"coverage rc={cov_rc}, self-test rc={selftest_rc}",
            duration_secs=dt,
            details=cov_lines[-30:],
        )
    else:
        cov_summary_line = next((x for x in cov_lines if x.startswith("Integration coverage:")), "coverage 0 passed")
        st_note = "self-test skipped (not present)" if selftest_rc == 99 else "self-test OK"
        cov_res = CheckResult(
            key="b_linux_shard_coverage",
            title="Linux shard coverage (coverage 0 + self-test)",
            status="OK",
            summary=f"{cov_summary_line}; {st_note}",
            duration_secs=dt,
            details=[x for x in cov_lines if x.startswith(("Integration shard", "Integration coverage", "Synthetic"))],
        )

    # Parse (d) every_os
    eo_issues: List[str] = []
    eo_details: List[str] = []
    proj_blocks: Dict[str, List[str]] = {}
    cur_proj: Optional[str] = None
    for ln in sec_eo:
        m_p = re.match(r"^=== PREPR_EVERY_OS_PROJECT:(.+?) ===$", ln.strip())
        if m_p:
            cur_proj = m_p.group(1)
            proj_blocks[cur_proj] = []
            continue
        if cur_proj is not None:
            proj_blocks[cur_proj].append(ln)

    total_listed = 0
    total_executed = 0
    for proj in sorted(every_os_targets):
        block = proj_blocks.get(proj)
        if block is None:
            eo_issues.append(f"{proj}: no test output captured (remote run rc={proc_rc})")
            continue
        list_lines: List[str] = []
        run_lines: List[str] = []
        mode = None
        list_rc = None
        run_rc = None
        trx_counters: Dict[str, int] = {}
        trx_classes: Dict[str, int] = {}
        trx_status = ""
        for ln in block:
            s = ln.strip()
            if s == "--- PREPR_LIST_BEGIN ---":
                mode = "list"
                continue
            if s == "--- PREPR_LIST_END ---":
                mode = None
                continue
            if s == "--- PREPR_RUN_BEGIN ---":
                mode = "run"
                continue
            if s == "--- PREPR_RUN_END ---":
                mode = None
                continue
            if s.startswith("PREPR_LIST_RC="):
                list_rc = int(s.split("=", 1)[1])
                continue
            if s.startswith("PREPR_RUN_RC="):
                run_rc = int(s.split("=", 1)[1])
                continue
            if s.startswith("PREPR_TRX_COUNTERS:"):
                val = s.split(":", 1)[1]
                if val in ("missing", "build_failed"):
                    trx_status = val
                else:
                    for kv in val.split():
                        k, v = kv.split("=", 1)
                        trx_counters[k] = int(v)
                continue
            if s.startswith("PREPR_TRX_CLASSES:"):
                val = s.split(":", 1)[1]
                for kv in val.split("|"):
                    if "=" in kv:
                        k, v = kv.split("=", 1)
                        trx_classes[k] = int(v)
                continue
            if mode == "list":
                list_lines.append(ln)
            elif mode == "run":
                run_lines.append(ln)

        listed_tests = _extract_listed_tests(list_lines)
        aborted = any("Test Run Aborted" in l for l in run_lines)
        executed = trx_counters.get("executed", 0)
        passed = trx_counters.get("passed", 0)
        failed = trx_counters.get("failed", 0)
        total_listed += len(listed_tests)
        total_executed += executed

        listed_by_cls: Dict[str, int] = {}
        for tname in listed_tests:
            cls = _class_of_test(tname)
            listed_by_cls[cls] = listed_by_cls.get(cls, 0) + 1

        proj_errs: List[str] = []
        if trx_status == "build_failed":
            proj_errs.append("build failed")
        if list_rc != 0:
            proj_errs.append(f"--list-tests rc={list_rc}")
        if run_rc != 0:
            proj_errs.append(f"dotnet test rc={run_rc}")
        if aborted:
            proj_errs.append("Test Run Aborted")
        if trx_status == "missing":
            proj_errs.append("TRX file missing")
        if not listed_tests:
            proj_errs.append("0 tests listed")
        if executed < len(listed_tests):
            proj_errs.append(f"executed {executed} < listed {len(listed_tests)}")
        if failed > 0:
            proj_errs.append(f"failed={failed}")
        for cls, cnt in sorted(listed_by_cls.items()):
            got = trx_classes.get(cls, 0)
            if got < cnt:
                proj_errs.append(f"class {cls} executed {got} < listed {cnt}")

        short_proj = os.path.basename(os.path.dirname(proj))
        eo_details.append(
            f"{short_proj}: listed={len(listed_tests)} executed={executed} passed={passed} failed={failed}"
        )
        if proj_errs:
            eo_issues.append(f"{short_proj}: {', '.join(proj_errs)}")

    if not every_os_targets:
        eo_res = CheckResult(
            key="d_linux_every_os",
            title="Linux every_os tests (suite.json)",
            status="SKIP",
            summary="no every_os classes found",
            duration_secs=dt,
        )
    elif eo_issues or proc_rc != 0 and not proj_blocks:
        eo_res = CheckResult(
            key="d_linux_every_os",
            title="Linux every_os tests (suite.json)",
            status="FAIL",
            summary=f"{len(eo_issues)} project issue(s); listed={total_listed} executed={total_executed}",
            duration_secs=dt,
            details=eo_issues + eo_details,
        )
    else:
        eo_res = CheckResult(
            key="d_linux_every_os",
            title="Linux every_os tests (suite.json)",
            status="OK",
            summary=f"{len(every_os_targets)} project(s), listed={total_listed}, executed={total_executed}, failed=0",
            duration_secs=dt,
            details=eo_details,
        )

    return cov_res, eo_res


def run_linux_checks(
    repo: Path,
    linux_runner: Path,
    linux_node: str,
    label: str,
    timeout_secs: int,
    every_os_targets: Dict[str, List[str]],
    out_dir: Path,
) -> Tuple[CheckResult, CheckResult]:
    t0 = time.monotonic()
    script = build_remote_linux_script(every_os_targets)
    cmd = [
        sys.executable,
        str(linux_runner),
        label,
        str(repo),
        "--node",
        linux_node,
        "--timeout",
        str(timeout_secs),
        "--",
        "bash",
        "-c",
        script,
    ]
    proc = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    dt = time.monotonic() - t0
    combined = proc.stdout + ("\n--- STDERR ---\n" + proc.stderr if proc.stderr else "")
    (out_dir / "linux-run.log").write_text(combined, encoding="utf-8")
    return parse_linux_output(proc.stdout, proc.returncode, every_os_targets, dt)


# ---------------------------------------------------------------------------
# Check (f): GitHub rehearsal (all 4 CI shards mirroring build.yml)
# ---------------------------------------------------------------------------

def build_rehearsal_commands(
    repo: Path,
    linux_runner: Optional[Path],
    linux_node: str,
    label: str,
    timeout_secs: int,
) -> List[Tuple[int, List[str], str]]:
    runner = str(linux_runner) if linux_runner else "linux-runner"
    cmds: List[Tuple[int, List[str], str]] = []
    for shard in range(4):
        parts = [
            "set -e",
            "export DOTNET_CLI_UI_LANGUAGE=en VSLANG=1033 LANG=C.UTF-8 LC_ALL=C.UTF-8",
            f'projs="$({RUN_SHARD_SCRIPT} projects {shard})"',
            f'for proj in {INTEGRATION_CSPROJ} $projs; do dotnet restore "$proj"; done',
        ]
        if shard == 3:
            parts.append('for proj in tools/*/*.csproj; do dotnet restore "$proj"; done')
        parts.append(f'for proj in {INTEGRATION_CSPROJ} $projs; do dotnet build "$proj" --no-restore -c Release -m:2 -nr:false; done')
        if shard == 3:
            parts.append('for proj in tools/*/*.csproj; do dotnet build "$proj" --no-restore -c Release -m:2 -nr:false; done')
        if shard == 0:
            parts.append(f"{RUN_SHARD_SCRIPT} coverage 0")
        parts.append(f"{RUN_SHARD_SCRIPT} run {shard}")
        if shard == 2:
            parts.extend([
                'out="${TMPDIR:-/tmp}/blind-publish-$$"',
                'for p in BlindNode BlindConsole BlindCli; do '
                'dotnet publish "server/BeeMemoryBank.$p/BeeMemoryBank.$p.csproj" '
                '-c Release -r linux-x64 --no-self-contained -p:UseAppHost=false -o "$out/$p"; done',
                'BMB_REQUIRE_SCAN=1 BMB_SCAN_DIRS="$out/BlindNode;$out/BlindConsole;$out/BlindCli" '
                'dotnet test tests/BeeMemoryBank.BlindNode.Tests/BeeMemoryBank.BlindNode.Tests.csproj '
                '--no-build -c Release --filter "FullyQualifiedName~PublishedFolders"',
            ])
        bash_body = " && ".join(parts)
        cmd = [
            sys.executable,
            runner,
            f"{label}-s{shard}",
            str(repo),
            "--node",
            linux_node,
            "--timeout",
            str(timeout_secs),
            "--",
            "bash",
            "-c",
            bash_body,
        ]
        cmds.append((shard, cmd, bash_body))
    return cmds


def check_github_rehearsal(
    repo: Path,
    enabled: bool,
    dry_run: bool,
    linux_mode: str,
    linux_runner: Optional[Path],
    label: str,
    timeout_secs: int,
    out_dir: Path,
) -> CheckResult:
    if not enabled:
        return CheckResult(
            key="f_github_rehearsal",
            title="GitHub CI 4-shard rehearsal",
            status="SKIP",
            summary="--github-rehearsal not requested",
        )
    if dry_run:
        cmds = build_rehearsal_commands(repo, linux_runner, "auto" if linux_mode == "none" else linux_mode, label, timeout_secs)
        details = [f"shard {shard}: {' '.join(shlex.quote(a) for a in cmd)}" for shard, cmd, _ in cmds]
        return CheckResult(
            key="f_github_rehearsal",
            title="GitHub CI 4-shard rehearsal",
            status="SKIP",
            summary="dry-run: 4 shard commands prepared (not executed)",
            details=details,
        )
    if linux_mode == "none":
        raise UsageError("--github-rehearsal (without --dry-run) cannot be combined with --linux none")
    if linux_runner is None:
        raise UsageError("--github-rehearsal requires --linux-runner or BMB_LINUX_RUNNER")

    t0 = time.monotonic()
    cmds = build_rehearsal_commands(repo, linux_runner, linux_mode, label, timeout_secs)
    issues: List[str] = []
    details: List[str] = []
    for shard, cmd, _ in cmds:
        proc = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
        log_path = out_dir / f"rehearsal-shard-{shard}.log"
        log_path.write_text(proc.stdout + ("\n--- STDERR ---\n" + proc.stderr if proc.stderr else ""), encoding="utf-8")
        details.append(f"shard {shard}: rc={proc.returncode} (log: {log_path})")
        if proc.returncode != 0:
            issues.append(f"shard {shard} failed with rc={proc.returncode}")
    dt = time.monotonic() - t0
    if issues:
        return CheckResult(
            key="f_github_rehearsal",
            title="GitHub CI 4-shard rehearsal",
            status="FAIL",
            summary="; ".join(issues),
            duration_secs=dt,
            details=details,
        )
    return CheckResult(
        key="f_github_rehearsal",
        title="GitHub CI 4-shard rehearsal",
        status="OK",
        summary="all 4 CI shards passed",
        duration_secs=dt,
        details=details,
    )


# ---------------------------------------------------------------------------
# CLI & reporting
# ---------------------------------------------------------------------------

def detect_repo_root(explicit: Optional[str]) -> Path:
    start = Path(explicit) if explicit else Path(__file__).resolve().parent
    res = subprocess.run(
        ["git", "-C", str(start), "rev-parse", "--show-toplevel"],
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
    )
    if res.returncode != 0:
        raise UsageError(f"Not a git repository: {start}")
    return Path(res.stdout.strip())


def format_report(
    base_label: str,
    base_sha: str,
    head_label: str,
    head_sha: str,
    dirty_count: int,
    results: List[CheckResult],
    out_dir: Path,
) -> str:
    lines: List[str] = [
        f"BeeMemoryBank pre-PR check: {base_label} ({base_sha[:8]}) .. {head_label} ({head_sha[:8]})",
    ]
    if dirty_count > 0:
        lines.append(f"WARNING: working tree has {dirty_count} uncommitted change(s); checks inspect committed ref {head_sha[:8]}.")
    lines.append("")
    lines.append(f"{'Check':<42} {'Status':<6} {'Time':>7}  Summary")
    lines.append("-" * 96)
    for r in results:
        t_str = f"{r.duration_secs:.1f}s" if r.duration_secs > 0 else "-"
        lines.append(f"{r.title:<42} {r.status:<6} {t_str:>7}  {r.summary}")

    for r in results:
        if r.details or r.warnings:
            lines.append("")
            lines.append(f"== {r.title} [{r.status}] ==")
            for d in r.details:
                lines.append(f"  {d}")
            if r.warnings:
                lines.append(f"  -- Advisory warnings ({len(r.warnings)}) --")
                for w in r.warnings:
                    lines.append(f"  WARN: {w}")

    lines.append("")
    lines.append(f"Detailed report directory: {out_dir}")
    return "\n".join(lines) + "\n"


def parse_args(argv: Sequence[str]) -> argparse.Namespace:
    ap = argparse.ArgumentParser(
        description="Run BeeMemoryBank pre-PR verification checks.",
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    ap.add_argument("--base", default=None, help="Base release ref (default: newest release-* branch or v* tag)")
    ap.add_argument("--head", default="HEAD", help="Target ref to check (default: HEAD)")
    ap.add_argument("--linux", default="auto", help="Linux node mode: auto, none, or <node name> (default: auto)")
    ap.add_argument("--linux-runner", default=None, help="Path to Linux runner script (or set BMB_LINUX_RUNNER)")
    ap.add_argument("--linux-label", default="prepr", help="Remote runner label (default: prepr)")
    ap.add_argument("--linux-timeout", type=int, default=1200, help="Remote runner timeout in seconds (default: 1200)")
    ap.add_argument("--private-rules", default=None, help="Path to private JSON hygiene rules file")
    ap.add_argument("--patterns-file", default=None, help="Path to line-based regex patterns file (prints rule numbers only)")
    ap.add_argument("--no-patterns-file", action="store_true", help="Ignore BMB_PATTERNS_FILE / --patterns-file")
    ap.add_argument("--strict-hygiene", action="store_true", help="Treat advisory kitchen-term warnings as failures")
    ap.add_argument("--github-rehearsal", action="store_true", help="Include full 4-shard CI rehearsal mirroring build.yml")
    ap.add_argument("--dry-run", action="store_true", help="Print --github-rehearsal commands without running them")
    ap.add_argument("--out", default=None, help="Directory for detailed reports (default: temporary directory)")
    ap.add_argument("--repo", default=None, help="Repository root (default: auto-detected from current/script git root)")
    return ap.parse_args(list(argv))


def main(argv: Optional[Sequence[str]] = None) -> int:
    try:
        args = parse_args(sys.argv[1:] if argv is None else argv)
        repo = detect_repo_root(args.repo)
        head_sha = resolve_commit(repo, args.head)
        if args.base:
            base_label = args.base
            base_sha = resolve_commit(repo, args.base)
        else:
            base_label, base_sha = resolve_default_base(repo, head_sha)

        dirty_out = git_stdout(repo, ["status", "--porcelain"]).strip()
        dirty_count = len(dirty_out.splitlines()) if dirty_out else 0

        out_dir = Path(args.out) if args.out else Path(tempfile.mkdtemp(prefix="bmb-prepr-"))
        out_dir.mkdir(parents=True, exist_ok=True)

        private_rules_path = Path(args.private_rules) if args.private_rules else None
        if args.no_patterns_file:
            patterns_file_path = None
        elif args.patterns_file:
            patterns_file_path = Path(args.patterns_file)
        elif os.environ.get("BMB_PATTERNS_FILE"):
            patterns_file_path = Path(os.environ["BMB_PATTERNS_FILE"])
        else:
            patterns_file_path = None

        linux_mode = args.linux.strip()
        if not linux_mode or linux_mode.startswith("-"):
            raise UsageError(f"Invalid --linux value: {args.linux!r}")

        linux_runner_path = resolve_linux_runner(args.linux_runner)
        checked_out_head = resolve_commit(repo, "HEAD")

        if linux_mode not in ("auto", "none"):
            if linux_runner_path is None:
                raise UsageError(f"--linux {linux_mode} requested, but Linux runner was not found (pass --linux-runner or set BMB_LINUX_RUNNER)")
            if head_sha != checked_out_head:
                raise UsageError(f"--linux {linux_mode} requires --head ({head_sha[:8]}) to match checked-out HEAD ({checked_out_head[:8]})")

        # Fast local checks
        res_a = check_test_namespaces(repo, head_sha)
        res_c = check_released_migrations(repo, base_sha, head_sha)
        res_e = check_diff_hygiene(repo, base_sha, head_sha, private_rules_path, patterns_file_path, args.strict_hygiene)

        # Linux checks (b) and (d)
        if linux_mode == "none":
            res_b = CheckResult("b_linux_shard_coverage", "Linux shard coverage (coverage 0 + self-test)", "SKIP", "--linux none")
            res_d = CheckResult("d_linux_every_os", "Linux every_os tests (suite.json)", "SKIP", "--linux none")
        elif linux_runner_path is None:
            reason = "Linux runner not configured (pass --linux-runner or set BMB_LINUX_RUNNER)"
            res_b = CheckResult("b_linux_shard_coverage", "Linux shard coverage (coverage 0 + self-test)", "SKIP", reason)
            res_d = CheckResult("d_linux_every_os", "Linux every_os tests (suite.json)", "SKIP", reason)
        elif head_sha != checked_out_head:
            reason = f"--head {head_sha[:8]} != checked-out HEAD {checked_out_head[:8]} (runner pushes HEAD)"
            res_b = CheckResult("b_linux_shard_coverage", "Linux shard coverage (coverage 0 + self-test)", "SKIP", reason)
            res_d = CheckResult("d_linux_every_os", "Linux every_os tests (suite.json)", "SKIP", reason)
        else:
            every_os_targets = discover_every_os_targets(repo)
            res_b, res_d = run_linux_checks(
                repo, linux_runner_path, linux_mode, args.linux_label, args.linux_timeout, every_os_targets, out_dir
            )

        # Optional rehearsal (f)
        res_f = check_github_rehearsal(
            repo,
            args.github_rehearsal,
            args.dry_run,
            linux_mode,
            linux_runner_path,
            args.linux_label,
            args.linux_timeout,
            out_dir,
        )

        results = [res_a, res_b, res_c, res_d, res_e, res_f]
        report_text = format_report(base_label, base_sha, args.head, head_sha, dirty_count, results, out_dir)
        (out_dir / "summary.txt").write_text(report_text, encoding="utf-8")
        (out_dir / "summary.json").write_text(
            json.dumps(
                {
                    "base": {"ref": base_label, "sha": base_sha},
                    "head": {"ref": args.head, "sha": head_sha},
                    "dirty_count": dirty_count,
                    "checks": [
                        {
                            "key": r.key,
                            "title": r.title,
                            "status": r.status,
                            "summary": r.summary,
                            "duration_secs": round(r.duration_secs, 3),
                            "details": r.details,
                            "warnings": r.warnings,
                        }
                        for r in results
                    ],
                },
                indent=2,
            ),
            encoding="utf-8",
        )
        sys.stdout.write(report_text)
        return 1 if any(r.status == "FAIL" for r in results) else 0
    except UsageError as exc:
        sys.stderr.write(f"prepr_check error: {exc}\n")
        return 2


if __name__ == "__main__":
    sys.exit(main())
