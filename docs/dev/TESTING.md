# Testing BeeMemoryBank

About 14,000 tests in 28 projects under `tests/`. `BeeMemoryBank.Integration.Tests` holds about 5,000 of them and takes
about two hours on one PC; everything else is minutes.

## Which tests to run

| When | What | How |
|---|---|---|
| While you work and when you finish a change | the classes your change touches, and the tests you wrote | `tools/test-run` |
| Before a pull request | the fast pre-PR checks | `tools/prepr` |
| Once, on the final commit of a release | the whole suite | `tools/dist-tests` |
| In the pull request | the whole suite on Linux, four shards | GitHub Actions (`build.yml`) |

Do not run `Integration.Tests` whole on one machine, and do not run the whole suite on intermediate commits.

## Running named classes

```bash
python tools/test-run/run_tests.py Integration --class RekeyRowResealTests --class SyncContactStatusTests
python tools/test-run/run_tests.py Sync                      # a small project whole
python tools/test-run/run_tests.py Integration --class FooTests --repeat 10 --load 6   # prove a fix of a flaky test
```

It builds once, runs with the settings below, lists the tests first and compares, class by class, the tests found with
the tests executed. It refuses `Integration` without `--class`/`--filter`, and its last line is either
`TESTS PASSED <executed>/<found> …` or `TESTS FAILED: <reason> …`. See `tools/test-run/README.md`.

By hand, the same settings are:

```bash
dotnet build tests/BeeMemoryBank.Integration.Tests -m:2 -nr:false
dotnet test tests/BeeMemoryBank.Integration.Tests --no-build --blame-hang-timeout 300s \
  --filter "FullyQualifiedName~BeeMemoryBank.Integration.Tests.SomeTests." -- xUnit.MaxParallelThreads=1
```

`Integration.Tests` runs with one xUnit thread, the other projects with two (`tools/dist-tests/suite.json`).

- `--blame-hang-timeout 300s`, not less: a shorter timeout aborts long CPU-bound tests, and `dotnet test` still prints
  `Passed!` for what ran. Look for `Test Run Aborted` and compare the counts.
- The class filter ends with a dot, so `FooTests` does not also select `FooTestsExtra`.
- English output (`DOTNET_CLI_UI_LANGUAGE=en`) and the invariant culture (`LANG`/`LC_ALL=C.UTF-8`, as on GitHub's
  runners): a few tests expect invariant formats such as `42 %`.
- `DOTNET_hostBuilder__reloadConfigOnChange=false` and `DOTNET_USE_POLLING_FILE_WATCHER=1` keep many test hosts under
  Linux's limit of 128 inotify instances.
- `libs/BeeMemoryBank.Embeddings/Models/model.onnx` (git-ignored, ~87 MB) is needed by the search and embedding tests;
  CI downloads it (see `build.yml` for the URL and checksum).

## The whole suite

```bash
python tools/dist-tests/dist_tests.py run --machines <private machines.json> --commit <sha>
```

Builds one snapshot of the commit on every machine that answers over SSH, bin-packs classes by their measured
durations, and writes one report: per project and per class, found and executed counts, real failures, flaky tests (failed
once, passed on a re-run) and known environment failures. Three machines (one 18-core Mac and two small Linux laptops)
run it in about 11 minutes. See `tools/dist-tests/README.md`. Keep an eye on the total time: a suite that grows by more
than a tenth in one release needs a look.

## CI shards

`scripts/run-test-shard.sh` splits the suite into four shards for GitHub (limit 60 minutes each): small projects by a
fixed list, `Integration.Tests` classes by a fixed table of large classes plus a stable hash of the class name.

- A test class in `Integration.Tests` must be declared in the namespace `BeeMemoryBank.Integration.Tests` itself.
  A class in a nested namespace is never assigned to a shard, and the coverage step fails.
- Theory row names must be unique, keeping in mind that xUnit cuts long string arguments to 50 characters.
- Check locally on Linux: build the Integration project in Release, then `bash scripts/run-test-shard.sh coverage 0`.
  `tools/prepr` does this for you.

## Golden files and inventories

Golden files pin what must not change by accident: `docs/full-node/*.golden.txt` and `docs/blind-node/*.golden.txt`
(DI registrations, routes, iOS app contents), `docs/vault-split/*.txt` (types of the shared assemblies),
`docs/design/*.golden.txt` (exception-text sites, key-slot writers, peer-address writers, protocol-4 clear fields, boot
store), `docs/migrations.golden.txt`.

- Regenerate with `BMB_UPDATE_GOLDEN=1` on the owning test, then read the diff: every line must be intended.
- The full node's DI differs on Linux (no OS secret store). Golden and inventory classes that can depend on the OS are
  listed under `every_os` in `tools/dist-tests/suite.json` and run on every OS of a distributed run; `tools/prepr` runs
  them on Linux.

## Flaky tests

A test that fails now and then is fixed, never re-run until green.

1. Find the cause in the log: almost always a race with background work the test does not control, or a dependence on
   time.
2. Make it red on purpose first (trigger the background work at the bad moment), so the fix is proven.
3. Fix the test with the established switch, not with a longer wait:
   - pause the node's `SyncScheduler` (`await …GetRequiredService<SyncScheduler>().PauseAsync()`) when the test drives
     syncs itself and does not call `/api/sync/check-now` (a paused scheduler answers it `409 busy`);
   - when the test needs the manual calls but no background cycle, remove the scheduler's `IHostedService` descriptor in
     the factory's `ConfigureServices` before the host is built (`NoBackgroundSyncFactory`, or its `DropSyncScheduler`
     for a host made another way); the same for `BlindBackupScheduleService`. Do not call `SyncScheduler.StopAsync` from a test: it
     disposes the host's service provider;
   - `RecoveryTriggers.PauseBackground = true` when a sign-in would publish recovery boxes behind the test's back;
   - classes that take or read `HeavyOperationLock.Instance`, or expect it free (a compaction, a Dream run), belong to
     `[Collection(HeavyOperationCollection.Name)]`: nothing runs beside it, because every node that encrypts itself holds
     that lock;
   - a class with other process-wide state joins its named collection.
4. Prove it: 10 of 10 in a row and 10 of 10 under CPU load (`tools/test-run --repeat 10 --load N`), and on Linux if it
   failed there.
5. If the cause is in the product, it is a bug: report it with the scenario instead of bending the test.

## Known environment failures

- On a machine where Bee Memory Bank itself is running, `NodeFrontHttpsTests` fail: the app holds port 5311.
- mDNS round trips (`MdnsRoundTripTests`, `LanDirectSyncTests` … mDNS sighting) can fail where multicast loopback is not
  delivered (some Macs, some Windows network setups).
- Tests that run page scripts need Node.js; with `BMB_REQUIRE_NODE=1` a missing Node.js is a failure instead of a skip.
- `BlindMobile.Tests` read the Android apps' Release build output: they need the Android workload and a Release build.
- macOS-only projects (`Platforms.Apple`, `BlindDesktop.MacOS`, `MacFullPackage`, `BlindIos`, `FullIos`) run on a Mac.

## Writing tests

- A test goes with the code it covers; for a bug, the test fails before the fix, on the line that states the claim.
- No dependence on wall-clock time or on background work the test does not control (see above).
- A test with process-wide state joins a named collection.
- Never pick a free port and hand it back: another server can take it before it is bound. When a test needs an address
  where nobody listens, use `DeadPort` (`tests/shared/DeadPort.cs`, port 1 on loopback — refused at once on Windows,
  Linux and macOS). When a test must name the port of its own server before binding it, use `PortBinding`
  (`tests/shared/PortBinding.cs`).
- Fakes of external APIs reject what the real API rejects.
- A Linux-specific fix is verified on Linux.
