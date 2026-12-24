# BeeMemoryBank — start here

Self-hosted, end-to-end encrypted knowledge base with a native MCP interface for AI agents. One person or a small team
keeps articles in a bank that lives on their own server and devices; AI agents read and write it through MCP with the
same folder rights as the person who owns them. .NET 10 everywhere: server, desktop (Avalonia), phones (Android, iOS).

This file is the entry point for anyone changing the code — people and AI coding agents alike. It holds what the code
does not tell you by itself. Keep it short and true (see the last section).

## 1. Nodes and people

A **node** is a copy of the bank on some device.

| Node | Where it runs | What it is for | Holds the master key |
|---|---|---|---|
| **Accounts node** (the web site) | a server, web app | everyone signs in here through a browser; accounts, roles and folder rights live here | yes |
| **Full copy** | Windows and macOS app, Android and iOS app, a second server | all data at hand, works offline | yes |
| **Blind copy** | a server, phone, Windows, macOS — possibly someone else's device | a backup store: keeps ciphertext, cannot read it | no |

| Person | Works where | Key | Can |
|---|---|---|---|
| **Superadmin** | the web site and their own full copies | yes | everything: people, roles, folders, devices, the key |
| **User** (and custom roles = sets of folder rules) | the web site only | no | sees the folders allowed to them; may create AI agents and a mirror with the same rights |

- A full copy joins only with a superadmin's password and receives the key and admin rights in the network. A blind copy
  joins by a superadmin's invitation and gets no rights. A **mirror** is not a node: it is a user's own bank that copies
  the folders allowed to that user.
- A one-superadmin bank is the simple case; a second superadmin is what makes removal hard (they hold the key and their
  own full copies). See `docs/adr/0014-people-and-shared-nodes.md`.

## 2. Ideas you must hold

- **Keys.** Content is encrypted (AES-256-GCM) under a key hierarchy rooted in the vault's master DEK
  (`docs/encryption.md`). The DEK is wrapped per person and per device in *key slots*, under an Argon2id KEK from a
  password or under a device key. "Unlocking" = deriving the KEK and caching the unwrapped DEK in memory; the password
  and DEK never touch the disk (`MasterKeyManager`, `KeyDerivation`).
- **Sealed database.** The database file itself is encrypted (SQLite3MC); a node is locked until someone unlocks it,
  and code that runs **before** unlock must not read the vault (`docs/sealed-database.md`).
- **Sync is events.** Writes travel as signed events ordered by a Lamport clock plus `SourceNodeId`, never by wall-clock
  time (`libs/BeeMemoryBank.Sync/`, `docs/sync.md`). Every event type is registered in `EventClasses` and
  `EventAuthorization`.
- **Access is folder-scoped, and an agent's scope is its owner's.** An agent key resolves to a `tbl_agent` row; the scope
  is built from the owning user's allow-list, deny-list and read-only paths (`CallerScopeMiddleware`). An agent owned by
  a superadmin has no restrictions; an agent whose owner is missing fails closed to deny-everything.
- **Mixed versions meet.** Nodes of different releases share one network during an update; a new event or message must
  have a defined behaviour on an old node.

## 3. Product decisions you cannot see in the code

- **A node is encrypted from its first day** (since 2.6.2). There is no "encrypt this database" button and no encryption
  step at sign-in; do not add one.
- **A superadmin is the person who holds the key.** Users never install nodes.
- **Removing a superadmin is a process with its own status** ("being removed, N steps left"): the sign-in closes at once,
  then personal devices are revoked, shared nodes drop the person's door, the server's identity and the master key
  rotate. The person shows as removed only after the last node confirms. It cannot be closed half-done.
- **Four rules of people and nodes:** personal things are tied to a person and go with them; shared nodes belong to
  nobody and outlive anyone's departure; no shared node has a password known to one person; the master key rotates by
  itself, and nobody who stays has to redo anything.
- **What counts as a leak:** new data, a way back in, a way to do harm. What was already handed out is not a leak.
- **Recovery keys** are issued per superadmin and revoked one by one, explicitly (`docs/account-recovery.md`).
- **A one-person bank notices none of the removal machinery.**

## 4. Where things are

| Folder | What |
|---|---|
| `libs/` | core logic: `Crypto`, `Vault` (keys, slots), `Storage` (SQLite, migrations), `Sync` (events, protocol), `Rekey`, `Search`, `Embeddings`, `Mdns`, `Hosting*`, `Blind.*` (what a blind copy links), `Platforms.Apple` |
| `server/` | `Api` (REST, MCP, auth middleware), `Web` (Razor pages, proxies to Api), `BlindNode` (links Api files), `Cli`, `BlindCli`, `BlindConsole` |
| `desktop/` | `Node` (the background server process; Api and Web run inside it), `Desktop` (Avalonia tray app that starts and watches the node), `BlindDesktop*` |
| `mobile/` | `Mobile` (Android full), `BlindMobile` (Android blind), `FullIos`, `BlindIos`; `Phone.Shared` is what the two full apps have in common (where they differ: `IPhoneLook` or a style, never `#if`) |
| `tests/` | one project per area; `Integration.Tests` is the large one (run it by class, never whole) |
| `tools/` | `dist-tests` (whole suite over several machines), `test-run` (named classes, honest result), `prepr` (checks before a PR), release and seed tools |
| `docs/` | subsystem docs, ADRs (`docs/adr/`), golden files (`*.golden.txt`), `docs/dev/` for contributors |

## 5. If you touch X, also do Y

| If you change | Also | Why |
|---|---|---|
| any file in `server/BeeMemoryBank.Api` | build `server/BeeMemoryBank.BlindNode` and run `BlindNode.Tests` | the blind node links Api files |
| a sync event type (new or changed) | `EventClasses`, `EventAuthorization`, golden lists; decide what an old node does with it | mixed versions meet |
| a migration | a new file with the number reserved for you; the runner list, the schema dump, `docs/migrations.golden.txt` | see `docs/dev/MIGRATIONS.md` |
| an already released migration | nothing — never touch a byte of it | `MigrationManifestTests` pins the bytes |
| a new table | the snapshot's table lists | snapshots and restore |
| a step when the database opens | order it after the migrations | an update once blocked on this |
| a hosted service, a route, a DI registration | regenerate `docs/full-node/*.golden.txt` / `docs/blind-node/*.golden.txt` with `BMB_UPDATE_GOLDEN=1`, review the diff; the result must match on Linux too | Linux has no OS secret store, its DI differs |
| a public type in a shared assembly | `docs/vault-split/shared-types.txt` / `vault-types.txt` (`BMB_UPDATE_GOLDEN=1`) | `VaultBoundaryListTests` |
| `.Message` of an exception shown anywhere | only through `BeeMemoryBank.Sync.FailureText`; update the exception-text inventory | no raw exception text on a screen or in an API answer |
| a site that sets a database key or builds a key string (`SqlCipherScheme.Password`, `VacuumIntoTarget`, `PRAGMA key`) | update `docs/design/key-string-sites.golden.txt` | `KeyStringSitesTests` pins the allow-list |
| a Razor page | no inline handlers; `[Authorize]` for superadmin pages; `asp-append-version` on scripts and styles | CSP and stale caches |
| an admin action | show the result in the card itself and return to that block | |
| a long operation | the shared "please wait" helper (`docs/long-operations.md`) | |
| code that runs before unlock | no vault reads; a test on a locked node; the same place in every app (desktop, Android, iOS) | an iPhone crashed at cold start this way |
| an MCP tool | `[McpServerTool(Name = "bee_xxx")]`, `[Description]` on every parameter, `[RequiresUnlockedSession]` if it touches content | see invariants |
| a "newest wins" counter | it must survive a key rotation and a restore | |
| a bug fixed in one app | look for the same place in the other apps (desktop, Android, iOS, blind) and fix or record it | the same defect was found app by app in 2.12 |
| a test class in `Integration.Tests` | namespace exactly `BeeMemoryBank.Integration.Tests`, no nested namespace; unique theory row names | CI shards discover classes by that name |
| behaviour described in `docs/*.md` | fix the doc in the same commit | |
| a place that deletes or replaces a database file, or clears connection pools, without the factory's own barrier (`BeginQuiesce`, `CloseForSealAsync`) | call `ReceiveBatch.ReleaseIdle()` first | a receive batch holds connections open that no pool clearing closes |

## 6. Non-obvious invariants (found the hard way)

- **Session lock is global, not per caller.** `SessionService.IsUnlocked` is one process-wide flag shared by the web UI
  and every MCP agent. An MCP tool called while locked (or with a revoked `bee_...` key) returns empty results unless it
  is marked `[RequiresUnlockedSession]` and routed through `McpSessionGuardMiddleware`.
- **MCP auth identity ≠ "no token".** A `bee_` key that resolves to no `tbl_agent` row leaves `ctx.Items["AuthAgent"]`
  unset — distinct from no token at all. Handle both.
- **MCP parameters.** Every parameter needs `[Description]`, or `McpToolRegistry` skips it in the schema and the
  "reject unknown parameter" check in `McpParameterValidationMiddleware` silently stops working.
- **Access exceptions.** A deny or read-only violation throws `UnauthorizedAccessException` /
  `ReadOnlyAccessException`; a new write path catches and translates them like the existing tools — never a bare 500.
- **Canonicalize tree paths from untrusted input** with `TreePathCanonicalizer`. `ArticleService.CreateAsync` does it;
  lower-level primitives such as `IFolderRepository.EnsureExistsAsync` do not.
- **`Process.Kill(entireProcessTree: true)` races on Linux/macOS** — always follow it with a bounded
  `WaitForExitAsync`.
- **`File.Move(src, dst, overwrite: false)` is not atomic on Linux/macOS.** Where two writers may race for one name, use
  `OwnerOnlyFile.MoveNoReplace`.
- **Never open a database file (or its `-shm`) past SQLite with `FileStream`/`File.*`.** On Linux and macOS closing any
  descriptor drops the process's SQLite locks and another process's writes are lost. Use `DatabaseFileReader`
  (`docs/sealed-database.md`, "Reading a database file past SQLite"); a guard test lists the exceptions.
- **Article history is capped at 50 versions**, and `Protect`/`ChangePassphrase` suppress the pre-protection snapshot —
  check why before adding a new snapshotting path.
- **One baseline migration; old ledgers are adopted, not replayed** — see `docs/dev/MIGRATIONS.md` before touching
  `libs/BeeMemoryBank.Storage/Migrations/`.
- **Verify Linux-specific fixes on Linux** (a Linux machine or `mcr.microsoft.com/dotnet/sdk:10.0` in Docker), not only on
  Windows.

## 7. Build and test

```bash
dotnet build BeeMemoryBank.slnx
dotnet run --project server/BeeMemoryBank.Api      # port 5300
dotnet run --project server/BeeMemoryBank.Web      # port 5301, proxies to Api
python tools/test-run/run_tests.py Integration --class SomeTests   # named classes, honest pass/fail
```

- Some tests need `libs/BeeMemoryBank.Embeddings/Models/model.onnx` (git-ignored, ~87 MB; CI downloads it).
- `tests/BeeMemoryBank.BlindMobile.Tests` reads the Release output of both Android apps (without them, 43 tests fail);
  publish both first (needs the `maui-android` workload, not `model.onnx`: the ordinary app packs
  `mobile/BeeMemoryBank.Mobile/Resources/Raw/model.onnx` only when it is there; see `.github/workflows/build-mobile.yml`):
  `dotnet publish mobile/BeeMemoryBank.Mobile/BeeMemoryBank.Mobile.csproj -f net10.0-android -c Release` and
  `dotnet publish mobile/BeeMemoryBank.BlindMobile/BeeMemoryBank.BlindMobile.csproj -f net10.0-android -c Release`.
- Never run `tests/BeeMemoryBank.Integration.Tests` whole on one machine (about two hours); the whole suite runs once,
  on the final commit, with `tools/dist-tests`.
- Always `--blame-hang-timeout 300s`: a shorter one aborts long tests while `dotnet test` still prints `Passed!`.
  Trust the counts, not the summary line.
- A flaky test is fixed, never re-run to green.
- Before a pull request: `python tools/prepr/prepr_check.py`.
- Details: `docs/dev/TESTING.md`.

## 8. Where to tread carefully

Bigger blast radius — extra scrutiny and a test that fails without the change:
`libs/BeeMemoryBank.Crypto/`, `libs/BeeMemoryBank.Vault/`, `libs/BeeMemoryBank.Rekey/`,
`libs/BeeMemoryBank.Storage/Migrations/`, `libs/BeeMemoryBank.Sync/`, `server/BeeMemoryBank.Api/Middleware/`,
snapshot and restore, sign-in and session, removal of people and nodes.

## 9. Git

`origin` = the private server, default branch `master`, full history. `github-remote` = the public repository
(`ultrathinker/BeeMemoryBank`), default branch **`main`**, one commit per release, made from the private release head and
merged through a pull request after CI is green. Push to it only explicitly (`git push github-remote <sha>:refs/heads/…`) —
a plain push once created a stray `master` branch there.

## 10. Conventions

- Code, comments, commit messages, UI text and docs are in English (Russian only in the phone apps' translation files).
- No names of tools, models, people or machines in code, comments or commits.
- Smallest complete change; no behaviour nobody asked for; no new package without a reason.
- Fail closed; no secret in a log line, URL or exception text; constant-time comparison of secrets; never weaken an
  existing check.
- `CHANGELOG.md` and `VERSION` change only at release.

## 11. Read next

`docs/dev/GLOSSARY.md` (words), `docs/dev/TESTING.md` (tests), `docs/README.md` ("Quick Links by Task"),
`CONTRIBUTING.md` (setup, style, PRs), the ADRs in `docs/adr/`.

## 12. Keeping this file true

Change it in the same commit as the code that makes it wrong. No counters, no "next number", no dates of the moment —
they go stale; point to the place that knows. Keep it under about 15 KB; detail belongs in `docs/`.
