# test-run - Run named BMB test classes without false greens

`run_tests.py` builds a test project once, discovers the matching tests with `--list-tests`, runs `dotnet test` with the same environment, culture, thread cap, and `--blame-hang-timeout 300s` settings as `tools/dist-tests/suite.json`, and verifies the TRX results against the listed test counts per class.

## Why

Running `dotnet test` by hand has three common failure modes:
1. Omitting `--blame-hang-timeout 300s` (or using a shorter timeout) aborts long tests while `dotnet test` can still print `Passed!`.
2. Running `BeeMemoryBank.Integration.Tests` without a filter runs ~5,000 tests for ~2 hours on one machine.
3. Prefix filters without a trailing dot (`FullyQualifiedName~FooTests` instead of `FullyQualifiedName~Namespace.FooTests.`) silently match extra classes, or an aborted run passes unnoticed when the summary is trusted alone.

## Examples

Run a whole small test project:
```bash
python tools/test-run/run_tests.py Crypto
```

Run one or more named classes in `BeeMemoryBank.Integration.Tests`:
```bash
python tools/test-run/run_tests.py Integration --class SyncContactStatusTests
python tools/test-run/run_tests.py Integration --class RekeyRowResealTests --class SyncContactStatusTests
```

Repeat a run without rebuilding (for flake checks):
```bash
python tools/test-run/run_tests.py Integration --class RekeyRowResealTests --repeat 10
```

Repeat under synthetic CPU load (for stability proof, stopping the worker processes by PID when done):
```bash
python tools/test-run/run_tests.py Integration --class RekeyRowResealTests --repeat 10 --load 4
```

Use a raw VSTest filter or a `.csproj` path:
```bash
python tools/test-run/run_tests.py tests/BeeMemoryBank.Sync.Tests/BeeMemoryBank.Sync.Tests.csproj --filter "FullyQualifiedName~TwoNode"
```

## What counts as a failure

A run exits `0` and prints `TESTS PASSED <executed>/<listed> in <secs>s` only when every check passes:
- `dotnet test --list-tests` found at least 1 matching test (0 listed tests fails).
- A valid TRX file was produced.
- Every listed test class executed at least as many tests in TRX as were listed (`executed >= listed` per class).
- No `Test Run Aborted`, test host crash, or blame hang-timeout occurred (checked in both console output and TRX `ResultSummary`/`Counters`).
- Console summary `Total` matches the number of TRX results (when a console summary is present).
- 0 failed tests in TRX, and `dotnet test` exited with code `0`.

Exit codes:
- `0`: all runs passed completeness and test checks.
- `1`: any test failed, run aborted/crashed/hung/incomplete, or 0 tests matched.
- `2`: invalid arguments, refused whole `BeeMemoryBank.Integration.Tests` run, or build failed.

## Guard on BeeMemoryBank.Integration.Tests

Running `Integration` (`BeeMemoryBank.Integration.Tests`) without `--class` or `--filter` is refused (exit `2`): the whole suite runs once through `tools/dist-tests`. The only override is `--whole-project` (only for a deliberate whole-project run).

## Flags

- `<project>`: short name (`Crypto`, `Integration`, `Sync`, `Core`, ...), full name (`BeeMemoryBank.Crypto.Tests`), or path to `.csproj`.
- `--class <ClassName>`: test class name (repeatable). Matched against `--list-tests` by exact simple or full class name and converted to `FullyQualifiedName~<Namespace>.<ClassName>.` so prefix-overlapping classes are excluded.
- `--filter "<expr>"`: raw `dotnet test --filter` expression (combined with `&` if `--class` is also given).
- `--no-build`: skip `dotnet build` and pass `--no-build` to discovery and test runs.
- `--repeat N`: run the test phase `N` times without rebuilding and report `Repeat summary: passed X of N`.
- `--load K`: run `K` background CPU worker processes during the test phase and stop them by their own PIDs on exit.
- `--threads N`: override `xUnit.MaxParallelThreads` (defaults come from `tools/dist-tests/suite.json`: `1` for `Integration`, `2` otherwise).
- `--configuration`, `-c`: build configuration (default `Debug` from `suite.json`).
- `--hang-timeout`: override `--blame-hang-timeout` (default `300s` from `suite.json`).
- `--out <dir>`: directory for `build.log`, `list.log`, `console.log`, and `.trx` (default: `TestResults/test-run/<timestamp>-<project>`).
- `--whole-project`: only for a deliberate whole-project run; allow running `BeeMemoryBank.Integration.Tests` without `--class` or `--filter`.
- `--dry-run`: validate arguments and print the build/list/test commands without running them.
- `-v`, `--verbose`: stream `dotnet` stdout/stderr live.

## Self-tests

```bash
python -m unittest discover tools/test-run
```
