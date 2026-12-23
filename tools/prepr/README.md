# prepr — Pre-PR Verification Tool

`prepr_check.py` runs fast local checks and optional Linux build/test checks in a single command before opening a pull request or merging into the release branch. It uses Python 3.9+ standard library only.

## Usage

```bash
python tools/prepr/prepr_check.py \
  [--base <ref>] \
  [--head HEAD] \
  [--linux auto|none|<node name>] \
  [--linux-runner <path>] \
  [--private-rules <file.json>] \
  [--patterns-file <patterns.txt>] \
  [--github-rehearsal] [--dry-run] \
  [--out <dir>]
```

### Linux Runner Contract

Pass `--linux-runner <path>` (or set `BMB_LINUX_RUNNER`) to point to your private runner — a script that runs a command on a Linux machine:

```
<runner> <label> <clone> [--node <name>] -- <command>
```

Use `--linux auto` (default), `--linux none` to skip Linux checks, or `--linux <node name>` to pass `--node <name>` through to the runner.

### Default `--base`

When `--base` is omitted, `prepr_check.py` resolves the latest release commit by semantic version across:

1. `refs/remotes/origin/release-*`
2. `refs/heads/release-*`
3. `refs/tags/v*`

Among matching refs, ancestors of `--head` are preferred; otherwise the highest semantic version is selected.

### Exit Codes

- `0`: Every check returned `OK` or `SKIP` (with an allowed reason).
- `1`: One or more checks returned `FAIL`.
- `2`: Invalid CLI arguments, missing git refs, or invalid rule configuration.

## Checks

| Check | What it catches | Why it exists |
|---|---|---|
| **a. Test namespaces** | Every test class under `tests/BeeMemoryBank.Integration.Tests` must be declared directly in `namespace BeeMemoryBank.Integration.Tests` (no nested namespaces) and contain `Tests` in its class name. | `scripts/run-test-shard.sh` filters Integration tests with a strict namespace regex; a test class in a nested namespace is never run by CI and fails the "Verify test-shard coverage" step. |
| **b. Linux shard coverage** | Restores and builds `tests/BeeMemoryBank.Integration.Tests` as in `.github/workflows/build.yml`, then runs `scripts/run-test-shard.sh coverage 0` (and `self-test` if present) on a remote Linux node via `--linux-runner` / `BMB_LINUX_RUNNER`. | Catches shard-discovery, project-ownership, and filter-coverage failures on Linux before pushing to CI. |
| **c. Released migrations** | Compares every file in `libs/BeeMemoryBank.Storage/Migrations/` (and entries in `docs/migrations.golden.txt`) present at `--base` byte-for-byte with `--head` (including raw `\r`/`\n` line endings), verifies new migration numbers come after the last released migration with no duplicates (a gap is a warning: a number reserved for a branch may never ship), and checks `docs/migrations.golden.txt` consistency. | Editing even a single byte or line ending of a released migration breaks `MigrationManifestTests` and on-disk database ledger verification. |
| **d. Linux `every_os` tests** | Discovers all classes matching `every_os.classes` in `tools/dist-tests/suite.json`, builds their projects in `Release` on Linux, runs them with `--blame-hang-timeout 300s`, and verifies `executed >= listed` per class with zero failures and no aborted runs. | Goldens and inventories (such as the full-node DI baseline) differ between Windows and Linux because Linux has no OS secret store. |
| **e. Diff hygiene** | Scans added lines and non-deleted paths in `--base..--head` for Cyrillic outside `RU_ALLOWED`, internal-process path/word patterns, `--private-rules`, and `--patterns-file`. | Prevents internal notes, non-English source comments, and private environment strings from entering the public repository. |
| **f. `--github-rehearsal`** | Optional full 4-shard CI rehearsal matching `.github/workflows/build.yml` (`run-test-shard.sh run 0..3`, `coverage 0`, tools build on shard 3, and blind publish + `PublishedFolders` scan on shard 2). Use `--dry-run` to print the exact shard commands without executing them. | Exercises the exact GitHub CI shard matrix on Linux nodes before opening a release PR; kept opt-in because running all four shards takes the full CI runtime. |

## Private Rules & Patterns Files

Private rules stay outside the public repository. Pass them at runtime with:

- `--private-rules <path>`: JSON file with a `rules` array:
  ```json
  {
    "version": 1,
    "rules": [
      {
        "id": 1,
        "purpose": "Short description kept in the private file only",
        "pattern": "\\bexample-private-token\\b",
        "ignore_case": true,
        "scope": "both"
      }
    ]
  }
  ```
  `scope` may be `"both"`, `"line"`, or `"path"`. `"severity": "warn"` makes a rule advisory: it is reported as a
  warning and fails the check only with `--strict-hygiene` (default `"error"`). Project-specific word lists (names of
  people, machines, tools, process notes) belong here, not in the public script.
- `--patterns-file <path>` (or env `BMB_PATTERNS_FILE`): Line-based regex file (`#` comments and `allow-cyrillic` lines are ignored).

When a private rule or patterns-file rule matches, `prepr_check.py` prints **only** the rule number/id and `file:line` (or `in path <file>`). Rule text, purpose descriptions, and matched line content are never printed or written to reports.

## Self-Tests

```bash
python -m unittest discover -s tools/prepr -p "test_*.py"
```
