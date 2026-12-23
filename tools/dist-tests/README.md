# dist-tests — the whole test suite over several machines, one command

`dist_tests.py` runs every test project of one commit on whatever machines answer over SSH and writes one
merged report. Plain `ssh`/`scp` and Python 3.9+ (stdlib only) on both ends; no CI runners, nothing is pushed.

```
python tools/dist-tests/dist_tests.py run --machines <private machines.json> [--commit <rev>]
python tools/dist-tests/dist_tests.py probe --machines <private machines.json>     # who answers now
```

The report is `<out_root>/<run-id>/report.md` (+ `report.json`, `integration-classes.tsv`, `plan.json`,
`jobs/<job>/` with each shard's TRX and console log). Exit code 0 = no real failure, every listed class ran.

## How it works

1. **Snapshot.** `git archive` of ONE commit, plus a tiny `.git` that holds only the blobs listed in
   `suite.json` → `git_blob_lists` (Storage's LegacyChain tests read the pre-squash migrations with
   `git cat-file`; without them those tests would skip), plus a generated `disttests.slnx`: the main solution minus
   `build_exclude` (mobile apps that need a workload, the Windows-only desktop project) plus every test project.
   The tests start some tools as processes (e.g. `bmb-release.dll`), so building only the test projects is not enough.
2. **Each machine** gets the snapshot in `<workdir>/<sha8>/src` (with an `_about.txt`) and builds it once (Debug).
   A changed build list makes a new snapshot key and a new build. Shipping the built output instead is not worth it:
   `bin/` is ~9 GB (every test project copies its dependencies for all runtimes).
3. **Listing.** The first built machine of each OS lists the tests (`dotnet test <dll> --list-tests`).
4. **Plan.** Classes are bin-packed (first fit decreasing) into shards of ~`total / (slots × per_slot)` seconds by
   their past durations (`timings.json` here is the seed; every run writes measured, speed-normalised ones to
   `<out_root>/timings.json`, which wins next time). Small projects run whole. Classes matching `locks` (mDNS, LAN)
   never run two at a time on one machine; classes matching `needs` (Node.js page scripts) go only to machines with
   node while one is up (with node the run sets `BMB_REQUIRE_NODE=1`, so a missing node is a failure, not a skip).
   Classes matching `every_os` (goldens and inventories whose result can depend on the OS) run once more on every OS
   that takes part — otherwise a Linux-only failure (the full node's DI golden) shows only when its shard lands on Linux.
5. **Queue.** One queue, longest first. Every machine has N slots and pulls the next shard when a slot frees.
   A shard is one `dotnet test <dll> --filter ...` process, started detached on its machine by `dt_agent.py` with its
   own short TEMP folder, `--blame-hang-timeout 300s`, English output and `xUnit.MaxParallelThreads` from `suite.json`.
   Each machine's speed is learned from its finished shards: a machine much slower than the fastest takes the
   *shortest* shards and only those it can finish before the fast machines would empty the queue; once the queue is
   empty, a fast idle machine also runs a shard that a slow one is still on (backup, first result wins, the other
   attempt is stopped). A watchdog switches these soft rules off if the queue ever stalls.
6. **Failure handling.**
   - a machine that stops answering for `dead_after_secs` (sleep, reboot, Wi-Fi) → its shards are re-queued; it is
     probed again later (also at other addresses: `hosts`, and a `scan_subnet` ssh scan matched by `hostname`);
     when it answers again, its stale copies of re-queued shards are stopped;
   - a file `PAUSE-<NAME>` in `pause_dir` whose text starts with `PAUSE` (or is empty) → that machine's shards are
     stopped (by their own PIDs) and re-queued, nothing new starts there; any other text (`LIFTED ...`) lifts it
     (files are never deleted, so the text is the switch);
   - an aborted shard (`Test Run Aborted`, host crash, hang timeout, fewer results than listed for any class,
     console Total ≠ TRX results) is run once more, on another machine when there is one;
   - every failed test that is not a known environment failure is re-run once, on the same OS, one re-run at a time
     per machine: passes → **flaky**, fails again → **real failure**.
7. **Report:** per project listed/total/passed/failed/skipped and where it ran; every Integration class with listed and
   executed counts (`integration-classes.tsv` — the proof that each class ran); failures split into real, flaky and
   each machine's **known environment failures**; wall time per machine and in total, summed shard time.

Only processes the run started are ever stopped: each job runs in its own process group (POSIX) / process tree
(Windows) and is stopped by those PIDs; a container job by its own container name.

## The machines file (private — keep it out of the repository)

See `machines.example.json`. Per machine: `host` (or `hosts` + `hostname` + `scan_subnet` for a laptop whose address
floats), `user`, `os` (`macos` / `linux` / `windows`), `python`, `dotnet` (SDK folder; a user-folder SDK is fine),
`node_dir`, `slots`, `speed` (starting guess, seconds per planned second; learned during the run), optional `nice`,
`min_free_gb`, `max_load`, `keep_awake` (macOS: `caffeinate -i` around each job — no settings change), `reprobe_secs`,
`env`, `caps`, `exclude_shards`, `container`, `known_env_failures` (`{"match": "<regex on the test name>",
"message": "<optional regex on the error>", "reason": "..."}`), `disabled`. `"local": true` runs the agent directly.
Top level: `repo`, `out_root`, `workdir` (default work folder on every machine), `pause_dir`, `about` (lines of
`_about.txt`), `progress_log`, `poll_secs`, `dead_after_secs`.

**Container mode** (`"container": {"image": "mcr.microsoft.com/dotnet/sdk:10.0", "cpus": 2, "memory": "4g"}`): each
shard runs in a throw-away container with its own network namespace (no port collisions between shards), CPU and
memory caps, the snapshot/job/TEMP folders mounted at the same paths and the host user's uid. Shards with a lock
(mDNS/LAN — real multicast) or a need the image lacks (node) still run as plain processes.

## Options

`--only A,B` (machines), `--slots NAME:N,...`, `--projects Integration,Core`, `--retries 1` (aborted shards),
`--rerun-failed 1`, `--backup 1`, `--max-hours 4`, `--timings <file>`; test hooks for the failure paths:
`--simulate-outage NAME:start_s:length_s` (the machine "stops answering"), `--simulate-pause NAME:start_s:length_s`.

## Things learned (keep)

- `--blame-hang-timeout` below 300 s aborts long CPU-bound tests and `dotnet test` still prints `Passed!` for what ran:
  the dispatcher compares the results with the listed tests of every class, it does not trust the summary line.
- Linux allows 128 inotify instances per user: `DOTNET_hostBuilder__reloadConfigOnChange=false` and
  `DOTNET_USE_POLLING_FILE_WATCHER=1` (in `suite.json`) keep many parallel test hosts under it.
- A non-English OS prints localized summaries: jobs run with `DOTNET_CLI_UI_LANGUAGE=en`.
- Culture: jobs run with `LANG`/`LC_ALL=C.UTF-8` (invariant culture, as on GitHub's ubuntu runners). Under `en_US`
  five BlindDesktop `AccountNotificationsTests` fail (they expect the invariant "42 %", en-US prints "42%").
- macOS limits unix socket paths to ~104 bytes: with a long TEMP the Mac single-instance tests fail
  ("no socket path is short enough"); shard TEMP folders are `<workdir>/t/<run><seq>`.
- The desktop tests that drive `launchctl` (`BMB_MAC_TEST_ROOT`) stay skipped: the dispatcher never sets that variable.
- More slots than the machine can feed only adds load-sensitive flakes (measured on an 18-core M5 Max: 8 slots
  11:54, 12 slots 10:36, 16 slots 10:46 for the test phase; the serial run on one PC took 117 min).
