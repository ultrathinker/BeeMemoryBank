# Database migrations

Read this before touching `libs/BeeMemoryBank.Storage/Migrations/`.

## The rules

- **A released migration never changes, not by one byte** (line endings included). `MigrationManifestTests`
  (`tests/BeeMemoryBank.Storage.Tests`) pins the bytes; `docs/migrations.golden.txt` lists the chain.
- **A new migration is additive** and takes the next free number that the maintainer reserved for the change. Numbers
  may have gaps (048 was never released); never reuse one. Two changes in flight never pick a number on their own.
- A new migration also updates the runner's list, the schema dump, `docs/migrations.golden.txt`, and
  `tests/shared/ExpectedMigrations.cs` (the single literal list every migration-chain test derives counts, highest
  version, filenames, resource names, and ledger rows from); a new table also goes into the snapshot's table lists, and
  a step that runs when the database opens is ordered after the migrations.
- Comment clean-ups and formatting passes skip this folder.

## One baseline, old ledgers adopted

Since 2.6.2 the folder starts with `040_baseline.sql`, generated from the real final schema of the old 39-file chain by
`BaselineGenerator` in `Storage.Tests/LegacyChain/` (`BMB_UPDATE_BASELINE=1` rewrites it, `BaselineTests` keeps it
exact — never edit it by hand). It is numbered **40** on purpose: `migrationVersion` in snapshots, join archives and blind
packages is a schema number, and 2.6.1 and 2.6.2 have the same schema. Additive migrations follow it (listed in `docs/migrations.golden.txt` and `tests/shared/ExpectedMigrations.cs`;
no hardcoded latest number is kept here).

`MigrationRunner` reads the ledger before it writes:

- a new database gets the baseline;
- a ledger of this program takes the normal path;
- EXACTLY the 39 rows of 2.6.0/2.6.1 (`LegacyMigrationChain`, data, never executed) is adopted by `LegacyChainAdoption`:
  structure compared with the baseline, missing tables/indexes/views/triggers/FTS repaired, extras tolerated, rows
  replaced in one transaction, no migration SQL runs. A difference only in UNIQUE is tolerated; any other repair of a
  unique index runs in a SAVEPOINT and is rolled back on a constraint error (an early node had a non-unique index with a
  duplicate row);
- anything else (2.2–2.5, a half-run chain, unknown rows, tables with no ledger) is refused with
  `MigrationRefusedException` and not written to.

There is no ghost hunter: the old runner deleted ledger rows it had no file for and re-applied "the file with that
number", which over a baseline would skip every column an old migration added. A later squash adds a recognised chain
the same way; it never guesses. A trigger on `tbl_migration` (`DowngradeGuardSql`) stops the runner of 2.6.1 from
deleting the baseline row as a ghost and re-running its chain over a live vault — a release that must delete ledger rows
drops it first. Two processes starting together both read the ledger inside one IMMEDIATE transaction, so only one
applies a migration. `SnapshotService.RestoreAsync` asks the same question (`JudgeLedger`) of a backup before it
replaces anything.

The old files are only in git history; tests that need a real database of an old release read them from git blobs
(`LegacyChain/blobs.txt`) with the frozen runner (`LegacyMigrationRunner`) and skip when the history is not there
(`tools/dist-tests` ships those blobs with its snapshot).

## Checking

- `dotnet test tests/BeeMemoryBank.Storage.Tests --filter "FullyQualifiedName~MigrationManifestTests|FullyQualifiedName~BaselineTests"`
- `python tools/prepr/prepr_check.py` compares every released migration with the last release, byte for byte.
- Upgrades from older releases are checked on a seeded test fleet of every released version, not on hand-made nodes.
