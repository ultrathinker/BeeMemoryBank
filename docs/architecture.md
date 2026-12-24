# Architecture Overview

## What is BeeMemoryBank

BeeMemoryBank is a knowledge base for individuals and teams, with end-to-end encryption, multi-user access control, and native AI agent integration. It runs on multiple devices simultaneously and synchronizes data between them automatically.

**Problem:** Notes, documentation, and technical decisions are scattered across dozens of places — Notion, Google Docs, local files, chat apps. Nothing is searchable, nothing is protected, and everything depends on third-party servers.

**Solution:** A self-hosted knowledge base that:
- **Encrypts content, not metadata** — AES-256-GCM per article/media; even if the database file leaks, article, version, and media content are unreadable without the master password. Titles, folder paths, tags, and timestamps stay in plaintext by design — that's what keeps search, folder ACLs, and sync working as ordinary, fast SQL instead of a decrypt-then-filter pass over every row (see [ADR-0005](adr/0005-plaintext-metadata.md) for the full split)
- **Synchronizes** — multiple nodes (home server, VPS, laptop) exchange events, work autonomously, and merge without conflicts
- **Integrates with AI** — a built-in MCP server lets AI agents (Claude Code, etc.) read, write, and search articles as if it were a regular knowledge base
- **Works everywhere** — Web UI in the browser, CLI in the terminal, mobile app on Android
- **Fully under your control** — self-hosted, no SaaS dependency, data lives only on your servers

**Target audience:** Individuals, small teams, and companies who want a single place for all their information — from project documentation to team knowledge base — with encryption and no cloud lock-in. Multi-user with role-based access control (superadmin, user), per-user folder restrictions, and per-user AI agent connections via MCP.

## Technology Stack

| Category | Technology | Rationale |
|---|---|---|
| Language | C# / .NET 10.0 | Unified stack with other projects |
| API | ASP.NET Core Minimal APIs | Lightweight, no controllers, sufficient for REST + MCP |
| Web UI | Razor Pages | Server-side rendering, simple deployment |
| Database | SQLite (the SQLite3 Multiple Ciphers build, used without a key: plain SQLite files, [docs/sqlite-engine.md](sqlite-engine.md)) | Embedded, zero-config, `VACUUM INTO` for snapshots |
| ORM | Dapper | Explicit SQL, full control, micro-ORM |
| Body encryption | AES-256-GCM | Authenticated encryption — both confidentiality and integrity |
| Event signatures | Ed25519 (BouncyCastle) | Fast signatures, small keys (32 bytes), tamper-proof sync |
| KDF | Argon2id (Konscious) | PHC winner, memory-hard — resistant to GPU brute-force |
| MCP | ModelContextProtocol.AspNetCore v1.0.0 | Standard protocol for AI integration |
| CLI | System.CommandLine v2.0.0-beta4 | Typed commands with parsing |
| UI | Shoelace 2 + EasyMDE + markdown-it + Tagify | Web components + Markdown editor/renderer + tag input |
| Tests | xUnit + WebApplicationFactory | Unit + integration tests |

## Building and Running

```bash
# Build (requires .NET 10 SDK)
dotnet publish server/BeeMemoryBank.Api/ -c Release -o publish/api
dotnet publish server/BeeMemoryBank.Web/ -c Release -o publish/web
dotnet publish server/BeeMemoryBank.Cli/ -c Release -o publish/cli

# Option A: New network (the password and the mandatory password hint are asked for; or --password-stdin
# reads its first line from stdin, and --hint gives the hint without the prompt. --password "..." still
# works, but sits in the process list and the shell history)
bmb init --data /var/lib/beememorybank --name "MyNode" --hint "the blue folder by the window"

# Option B: Join an existing network (same: asked for, or --password-stdin and --hint). Only a node that has metadata encryption on can be joined.
bmb join --remote https://bmb.example.com --name "MyNode" --data /var/lib/beememorybank --hint "the blue folder by the window"
# Either way the new node is encrypted from its first day (2.6.2): an encrypted database under the master password, locked until the first sign-in.

# Run (two processes)
BMB_DATA_PATH=/var/lib/beememorybank ASPNETCORE_URLS=http://localhost:5300 ./BeeMemoryBank.Api
BMB_API_URL=http://localhost:5300 ASPNETCORE_URLS=http://localhost:5301 ./BeeMemoryBank.Web
```

## Module Structure

```
server/
├── BeeMemoryBank.Api/       — REST API (53 endpoint groups) + MCP server
│   ├── Endpoints/           — 66 files, 53 groups: Activity, Admin, Agent, Article, AutoUnlock, BeeImport, Blind, BlindBackup, BlindConsole, BlindInvite, BlindJoin, BlindNode, BlindNodeManagement, BlindPhone, BlindRestore, BlindStatus, Branding, Chat (main file plus 7 partial files), Comment, Compaction, ConceptTag, Copy, DekRotation, Download, Dream (main file plus 6 partial files), Favorite, Folder, HardDelete, Init, Join, Key, Media, ObsidianImport, PeerChannel, Recovery, RekeyReport, RemoteAccount, RemoteAuth, Restore, Restriction, Role, Search, SearchMetrics, Session, Snapshot, Sync, SyncActivation, Tree, Update, User, Vault, Version, Whitelist
│   ├── McpTools/            — 7 tool groups: Search (2 tools), Read (8), Write (10), Session (2), Upload (3), Audit (1), Concept (8) — 34 tools total
│   ├── Dream/               — sleep-time advice (docs/dream.md): Contracts, Storage (six tables in chat.db), Engine (runner, scheduler, corpus), Detectors (rules without a model), Model (the provider client over ModelRouter + pair/folder/tree tasks, versioned prompts in Dream/Prompts), Apply
│   ├── Middleware/           — AgentAuthMiddleware (bearer → auto-unlock)
│   ├── Services/            — SyncTokenStore, SnapshotService, HttpActorProvider, DekRotationService, LazySlotRewrapService; Providers/ (model providers: registry, approval, egress guard, protocol clients, router; docs/ai-providers.md)
│   └── Models/              — DTOs for endpoints
│
├── BeeMemoryBank.Web/       — Razor Pages Web UI (stateless proxy to API)
│   ├── Pages/               — Login, Tree, Folder, Article/View, Article/Edit, Admin (an index and a page per block, see below), Search, Activity, Users, Lock
│   └── Services/ApiClient   — HTTP client to API (folder download, invisible mode)
│
├── BeeMemoryBank.Cli/       — CLI (bmb)
│   ├── Commands/            — init, join, status, unlock, article, snapshot, agent
│   └── CliActorProvider     — IActorProvider for CLI (actor_type = "cli")
│
libs/
├── BeeMemoryBank.Core/      — Domain kernel. No ONNX, mDNS, DPAPI, image library.
│   ├── Models/              — Article, Comment, Agent, Folder, FolderInfo, Media, NodeIdentity, AuditLog,
│   │                          ArticleVersion, FolderAclEntry...
│   │                          (models in BeeMemoryBank.Core/Models/)
│   ├── Interfaces/          — 40 interfaces (incl. IMediaRepository, IFolderRepository, IArticleVersionRepository, IFolderAclRepository, IActorProvider, IEmbeddingGenerator, ISyncTrigger, ISyncPushPositionRepository, IDekRotationApplier, IDekRotationStateRepository, ILazySlotRewrapService, IAuditLogRepository, IImageTranscoder)
│   └── Embeddings/          — ModelUnavailableException (kept on Core as part of the embedding contract)
│
├── BeeMemoryBank.Embeddings/ — ONNX-backed embedding generator + tokenizer + projection matrix.
│                                Wave 2 A2 carved this out of Core so mobile / CLI / library consumers
│                                pay only for the embedding surface they actually use.
│   ├── OnnxEmbeddingGenerator, XlmRobertaTokenizer, ModelManager, ModelManifest, ModelResolution,
│   ├── EmbeddingModelWiring, EmbeddingProjectionService, HybridSearchService, ArticleChunker,
│   ├── ProjectionMatrix, Int8Quantizer,
│   ├── Models/sentencepiece.bpe.model  (embedded)
│   └── DependencyInjection    — AddOnnxEmbeddings / AddEmbeddingServices (HybridSearchService moved here)
│
├── BeeMemoryBank.Infrastructure/ — mDNS, DPAPI, firewall, local CA. Carved out of
│                                    Core in wave 2 A2 so hosts that only need the kernel no longer pull
│                                    any of these.
│   ├── Mdns/                 — MdnsAnnouncer (+Options), MdnsBrowser, MdnsConstants, MdnsNodeRecord
│   ├── Network/              — FirewallService, NodeNetworkSettingsStore (the per-profile "Devices on my network" setting)
│   ├── OsAutoUnlock/         — OsAutoUnlockService (DPAPI-backed, Windows-only)
│   ├── Tls/                  — LocalCaService (Windows trust store + DPAPI leaf/CA keys), CertificateKeyStorageFlags
│   └── DependencyInjection    — AddMdnsBrowser / AddMdnsAnnouncer
│
├── BeeMemoryBank.Media/     — SkiaSharp image transcoder + AddImageTranscoder(). Carved out of
│                                Infrastructure so consumers that only need transcoding (Mobile, Api)
│                                do not pull mDNS / DPAPI through the larger project.
│   └── SkiaImageTranscoder (the only implementation of the IImageTranscoder interface; see docs/adr/0008-image-library-skiasharp.md)
│
├── BeeMemoryBank.Crypto/    — Cryptographic primitives
│   └── AesGcmHelper, MasterKeyManager, DekManager, Ed25519Signer, KeyDerivation, ArticleEncryptor,
│       MediaEncryptor, AgentKeyHelper, SecureRandom, CryptoConstants, DoorBox (sealed doors, 2.12)
│
├── BeeMemoryBank.Storage/   — SQLite + Dapper
│   ├── Sqlite/              — 25 repositories (incl. MediaRepository, FolderRepository, FolderBootstrapper, ArticleVersionRepository, FolderAclRepository, SyncPushPositionRepository, DekRotationStateRepository, AuditLogRepository) + MigrationRunner
│   └── Migrations/          — `040_baseline.sql`: the whole schema in one file (the final schema of the 2.6 series, numbered 40), then the migrations after it (`docs/dev/MIGRATIONS.md`)
│
└── BeeMemoryBank.Sync/      — Distributed synchronization
    ├── SyncScheduler, SyncTrigger, SyncClient, EventLogger, EventApplier, LamportClock,
    │   ConflictResolver, CleanupService, PendingEmbeddingProcessor, EventPayloads, EventSignature
    └── Metadata/            — metadata encryption, the parts every host shares (no key material): event classes,
                               the sealed envelope's shape, the protocol policy, held-event status, the relay opener
                               a blind host uses, MetadataHostServices (a blind composition's registrations)

The Vault side of metadata encryption is `libs/BeeMemoryBank.Vault/Metadata/`: the in-memory key ring, MEK wrapping
and derivation, sealing and opening (`MetadataEnvelope`, `VaultEnvelopeOpener`), the readiness report, the activation,
the authoring of key and activation events, and the held-event drain. No blind host contains any of it
(`docs/vault-split/vault-types.txt`).

tests/                              — one test project per area (BeeMemoryBank.<Area>.Tests); Integration.Tests is the
                                      large one. How to run them: docs/dev/TESTING.md

tools/
├── BeeMemoryBank.Migrator/         — CLI for migrating from external formats (bmb-migrate)
├── dist-tests/                     — the whole suite over several machines
├── test-run/                       — named test classes with an honest result
└── prepr/                          — the checks before a pull request

mobile/
├── BeeMemoryBank.Mobile/           — Android client (full node)
├── BeeMemoryBank.BlindMobile/      — Android blind copy
├── BeeMemoryBank.FullIos/          — iOS client (full node)
├── BeeMemoryBank.Phone.Shared/     — what the two full phone apps share
└── BeeMemoryBank.BlindIos/         — iOS blind copy
```

The map of all projects is `AGENTS.md`, section "Where things are".

## Module Dependencies (unidirectional)

```
Core ← Crypto
Core ← Search
Core ← Embeddings   (Embeddings owns IEmbeddingGenerator's concrete impl + ProjectionMatrix + HybridSearchService; Core stays free of ONNX/Tokenizers)
Core ← Infrastructure  (Infrastructure owns the mDNS/DPAPI/firewall/local-CA surface; Core stays free of all of those)
Core, Embeddings, Infrastructure, Storage, Crypto ← Sync
Core, Embeddings, Infrastructure, Storage, Crypto, Sync ← Api
Core, Embeddings, Infrastructure, Storage, Sync ← Cli
Core, Embeddings, Infrastructure ← Web
Core, Embeddings, Infrastructure, Storage, Crypto, Sync ← Mobile
```

No circular dependencies. After wave 2 A2 Core no longer references ONNX, mDNS, DPAPI, an image library or Makaretu.Dns.Multicast — every consumer that needs them now depends on Embeddings (for ONNX/Tokenizers) or Infrastructure (for the rest), keeping the kernel light.

## Node Topology

Nodes are physical copies of the data across different locations and devices — not separate login sites for different people.

**Primary node (public site)** is where the system lives: regular users and agents are created here, and this is where people log in day-to-day. There is typically one primary node per network, hosted on a server or VPS that is always online.

**Replica nodes** (mobile phone, tablet, personal desktop, backup server) are superadmin-only, accessed via the master password. They exist purely to duplicate data in additional physical locations for availability and offline access. Regular users are never created on replica nodes and do not log in there.

**Sharing with another person** means creating another user account on the primary site node — not handing them a node of their own. Every team member connects to the same primary node; every device syncs a full copy of the data.

**Users, agents, and folder ACL restrictions are node-local.** They are created on the node where they belong and are not propagated through the event stream. A user created on the primary node does not exist on a replica, and vice versa.

**Accounts node and shared nodes (2.12, [ADR 0014](adr/0014-people-and-shared-nodes.md)).** When a network has more than one person (more than one active superadmin) and more than one shared server node, the superadmins can designate one shared node as the **accounts node** (`accounts_home` in `tbl_accounts_home`, synced via `accounts_home_set`). Each time a superadmin is created, promoted, demoted, deleted, or changes password on the accounts node, `SuperadminDoorsPublisher` encrypts the list of active superadmin v2 public doors (`{person_id, username, display_name, password_hint, salt, argon_*, door_public_key}`) in an X25519 identity envelope (`DekEnvelope`) addressed only to trusted shared peers and emits `superadmin_doors_set`. Every other unlocked shared node runs `SharedDoorsApplier`, seals its own Master DEK to those public keys (`Doors.SealTo`), deletes removed mirror rows and non-replicated local superadmins, disambiguates colliding non-superadmin usernames, and keeps replicated superadmin rows (`replicated = 1`, `password_hash = ""`) that authenticate directly through their doors — so removing someone on the accounts node revokes their sign-in and `/api/join` access on every shared node without touching personal devices or blind copies. Only a node that reports a superadmin account of its own can become the accounts node by a take-over or a first designation (the current accounts node may hand over to any shared node); `accounts_home_changed` is acknowledged on the Devices page.

This is a deliberate design choice. It rules out partial-sync topologies (a worker node syncing only `/Public`) and cross-node user provisioning for ordinary users or personal nodes. For small teams and families, the gain in simplicity outweighs the flexibility lost.

## The Admin area (Web)

`/Admin` is an index; every block of administration is a page of its own, `/Admin/<Name>` (`server/BeeMemoryBank.Web/Pages/Admin/`), all on one template.

- **The list.** `AdminPageCatalog.All` (`Pages/Admin/AdminPageCatalog.cs`) has one row per page: route, section, icon, title and the short description. The index renders it
  under the section headings, the template takes a page's title and icon from it, and the tests enumerate it. Adding a page is a row there plus `Pages/Admin/<Name>.cshtml`
  and its `.cshtml.cs`.
- **The template.** `Pages/Admin/_AdminPage.cshtml`, chosen for the whole folder by `_ViewStart.cshtml` (a page does not set a layout): the Back button to the list, the icon
  and the title, the message of the last action, the page's own `@section About { ... }` (required: what this is and what it is for, in plain words, who should touch it and what
  cannot be undone), then the content. `_AdminMessage.cshtml` is the message area.
- **The base class.** `AdminPageModel` holds the superadmin gate (`[Authorize(Roles = "superadmin")]`) in one place, `Back(msg, err)` for the end of a handler (the message shows
  on the page where the button is) and `Info`, the page's catalog row. A page model loads only what its page shows; the list loads only what it warns about (a master password
  another node changed, data-key rotations waiting for this node, devices a restore left waiting).
- **Old bookmarks.** A fragment such as `/Admin#card-snapshots` never reaches the server, so the script of the index (`wwwroot/js/pages/admin-index.js`) moves a known one to the
  page of its block (`AdminPageCatalog.LegacyAnchors`).
- **Guards.** `AdminPagesTests.cs`: the catalog and the files agree, every page uses the template and has a description, every handler of every page is posted by a test, and
  nothing in the Web project links to an anchor of the old page. The rate limit of the node wipe follows its page (`/Admin/ResetNode`, `RateLimitPath`).

## Key Architectural Decisions

| Decision | Rationale |
|---|---|
| SQLite, not PostgreSQL | Embedded, no separate server, `VACUUM INTO` for atomic snapshots |
| Per-article DEK | Isolation: compromising one DEK does not expose the rest |
| Lamport clocks, not HLC | Sufficient for causal ordering; HLC adds complexity without benefit for this use case |
| Pull-sync with push-on-save | Pull-based works behind NAT. Push-on-save (SyncTrigger) signals immediate sync after every write, reducing delay from 60s to near-instant for public nodes |
| Metadata in plaintext | Search and navigation without decryption. Trade-off: a database leak reveals structure but not content (unless the owner has encrypted the node's database, next row) |
| Encrypted database file (2.6.0; a plain node seals itself since 2.12) | `VACUUM INTO` a SQLCipher-4 copy of `beememorybank.db` and `chat.db` under page keys derived (HKDF) from a per-node database key (DBK) that only the master key unwraps; a plain `beememorybank.boot.db` beside them holds the wrapped DBK, the doors (password, recovery, agents, auto-unlock), the whitelist mirror and the relay inbox. A node set up since 2.6.2 is encrypted from its first day; a still-plain node runs the same migration by itself after its next unlock once the network has metadata encryption on (`AutoSealService`, one attempt per unlock, the same journal and maintenance mode; `bmb vault seal` remains). `VaultGate` (Vault) is the one place that holds the keys: Closed, Opening, Importing, Open, Closing; connection factories throw `VaultSealedException` while it is not usable; hosted loops wait on it; `SealedVaultMiddleware` answers 503 `vault_sealed` for every route but a short allow-list and the relay set. The start passes `VaultStartup` / `SealSwapResolver` and `VaultStoreFiles.Diagnose` before anything opens a file. `SealMigrationService` is journalled (`seal-journal.json`), verified before the swap and idempotent at every kill point. Operator guide: `docs/sealed-database.md`; design: `docs/design/step-b-spec.md` |
| Metadata encrypted in transit and on blind copies (2.6.0, one-way switch) | Sync protocol 4 seals every content event (title, path, tags, names, tree shape) under a metadata key wrapped by the master DEK; control events stay readable. Blind hosts relay sealed events without opening them; a locked full node holds them and applies them at unlock in log order. A full node's own tables stay readable (Step B). See docs/sync.md "Metadata Encryption (Protocol 4)" |
| Per-media DEK | Images use the same envelope encryption as articles — per-file random DEK, wrapped by Master DEK. Encrypted .enc files stored on disk (not in SQLite) to avoid bloating the database |
| Concept tags only | Articles have concept tags only (`tbl_concept_tag` + `tbl_article_concept_tag`). Legacy keyword tags (`tbl_tag` + `tbl_article_tag`) were removed in an earlier schema migration |
| Search state (migration 052) | `tbl_search_state`, local to a node and never in an event or a snapshot, records the article version (`lamport_ts`, `source_node_id`, `remote_version`) and a keyed fingerprint of the text behind each keyword-index entry and vector. Waiting = the version differs, so sync, mirrors and restores mark nothing; a changed title or tag only moves the mark. An index mark counts only for the in-memory index that wrote or confirmed it, so after a restart or a rebuild the content search reads the waiting bodies instead of trusting an empty index. Failed rows back off (up to an hour); a backlog is processed batch after batch with a short pause. Code that replaces the database under a running process calls `SearchIndexLifecycleService.ResetAfterDatabaseReplaced()`. The old `index_pending`/`embedding_pending` columns stay 1 for older nodes and are not read |
| Batched content search | Full-text body search decrypts articles in batches of 50, not all at once — controls memory usage at scale |
| Two processes (API + Web) | Web is a stateless proxy, can be replaced or removed. API is the sole data owner |
| Sentinel value | AES-GCM("BeeMemoryBank", masterDEK) — verifies DEK compatibility before synchronization |
| Event actor tracking | Every event is tagged with actor_type (web/agent/cli) for auditing; `via_agent_name` records which agent initiated the request (NULL for direct human actions). These fields (with `entity_id`) are local-only: stripped from everything the node serves or pushes (2.5.2), so actor metadata never crosses the network |
| Agent ownership | Every agent has `owner_user_id NOT NULL` (FK → tbl_user, ON DELETE RESTRICT). Agents inherit their owner's effective folder restrictions — the owner's role rules and their own per-user rules. MCP ACL calls use `owner_user_id`, not `agent_id`. |
| Agent auto-unlock is superadmin-only | Only an agent owned by a superadmin carries a wrapped Master DEK and can auto-unlock a locked node (`Agent.CanAutoUnlock`, see docs/encryption.md's Agent section) — a non-superadmin's agent authenticates and works normally whenever the vault is already unlocked, but cannot unlock it itself, closing what used to be a de-facto whole-vault key hidden behind a folder-scoped ACL |
| tbl_folder instead of tree_path parsing | Folders as first-class entities with CRUD, synchronization, and Lamport timestamps |
| Multi-user with key slots | Each user's password wraps the Master DEK as a separate key slot. Adding a user doesn't re-encrypt articles |
| Role-based access | Two system roles (`superadmin`, `user`) plus any number of custom roles, all in `tbl_role`. Superadmins manage users and roles, unlock the vault, and bypass every folder restriction; every other role is unprivileged — each authorization check tests for the literal `"superadmin"` — and differs only in the folder rules attached to it. Regular users can only log in when the vault is already unlocked by a superadmin (directly, or via that superadmin's own agent auto-unlocking on their behalf — a regular user's own agent cannot do this) |
| Role-level folder rules | `tbl_role_folder_acl_entry` mirrors the per-user ACL table, keyed by role. A user's effective rules are the **union** of their role's rules and their own; deny-wins prefix matching then runs unchanged over the merged sets. Roles do not inherit from one another. Rules are resolved live on read, never copied onto users at assignment time — copying would mean editing a role could not reach the users who already hold it, which is the problem the feature exists to solve |
| What "no rules" means is said, not counted (migration 053) | `tbl_user.access_mode` and `tbl_role.access_mode` are `all` (the whole vault, less deny rules) or `listed` (only what allow rules list; nothing when there is none). A person is restricted when their role **or** their account says `listed`. The first allow rule makes its subject `listed` in the same transaction (database triggers), and no removal of a rule, by hand, by a purge or by a restore, turns it back (a restore of one node also keeps the limits set after its snapshot was taken): only an explicit choice does ("Open the whole vault" in the rules dialog, which removes the subject's allow rules, or "The whole vault" in a role's editor, which is refused while the role has an allow rule). Accounts are created `listed` unless the caller says `all`; changing a person's role never opens the vault. `tbl_role.base_policy` follows the mode (`open` = `all`) |
| Folder rules outlive their folders | An allow rule grants only while the folder it was given for is live: a folder deleted and made again at its path is another folder, and an administrator confirms the allow for it in the rules dialog. A deny and a read-only mark stay with the path: they apply to a folder made there by themselves and follow it when it is renamed (the deny as a rule of the new folder, the read-only mark as a row kept by path). A permanent deletion moves them to `tbl_folder_acl_path` / `tbl_role_folder_acl_path` when no live folder has the path; such a row only forbids, is listed under the folder it was on, and removing it touches no rule of another folder. Removing the rules of a folder that is there also removes what earlier folders of its path left. All rule tables are node-local |
| Centralized Media ACL | Access to images (`/api/media/{id}`) automatically checked against the ACL of the article they are linked to |
| Orphan Media Auto-linking | On article save, any referenced images are automatically linked to the article in the database for proper ACL enforcement and sync |
| DEK rotation | Replace the Master DEK across all nodes. Since ADR-0006, the new DEK is sealed once per currently-trusted peer in a confidential X25519 envelope (derived from existing Ed25519 identity keys) instead of being wrapped under the old DEK and shipped in the clear — a revoked peer holds no envelope it can open. Single-transaction re-wrap of all encrypted_dek columns plus the embedding projection matrix and the node's own identity seed; a row already re-wrapped by a faster peer is recognized and skipped rather than aborting the transaction. Peer-acceptance model (auto-accept per-whitelist toggle). Since 2.12 the **quiet rotation** (ADR 0012): every v2 door and v2 auto-unlock agent is re-sealed to the new DEK inside the transaction on every node, so nobody who stays redoes anything; only a v1 straggler door needs the lazy slot rewrap (chain material persisted locally so event-log compaction can't strand it), and a removal rotation (`reason = offboarding:<id>`) applies by itself. State machine: Proposed → Committing → Applied / Cancelled / Failed / Rejected. See `docs/adr/0006-confidential-dek-rotation-x25519-envelopes.md` and `docs/adr/0012-sealed-doors.md` |
| Content-addressed blob store | Article/media ciphertext lives in `tbl_blob`, addressed by the SHA-256 of its own bytes; sync events carry `ciphertext_sha256` instead of embedding the ciphertext itself (the hash sits inside the Ed25519-signed payload, so the signature still transitively covers the body). Whichever side opened the sync connection pushes/pulls the blobs it's missing over dedicated endpoints; an hourly GC sweeps unreferenced blobs after a grace window |
| Authority on join | A node that joins with the master password is recorded as a superadmin on both sides (`JoinAuthority.ForPasswordPeer`; a deliberate decision, see [sync.md](sync.md)): the master password is the whole gate. A blind node is never a superadmin and cannot use `/api/join`. A peer that the joiner only learns about from the host's whitelist keeps exactly the flag the host reports (`JoinAuthority.ForInheritedPeer`). `PUT /api/whitelist/{nodeId}/superadmin` promotes or demotes a peer afterwards. `tbl_whitelist` itself is version-stamped like other replicated tables, so a stale `whitelist_add` from an out-of-date peer can't resurrect a node that was since revoked |
| One node-side public surface | `PublicSurface` is the single, code-level list of what a caller without `BMB_INTERNAL_KEY` may reach; a reverse proxy (Apache, the desktop node's YARP front) is an outer layer on top of it, not the only gate. A single `RequireSuperadmin()` endpoint filter replaces what used to be four different ad-hoc ways of writing the same role check |
| The API decides who the caller is | A request that carries the internal key and an `X-User-Id` comes from the Web layer for a signed-in person. The Web layer vouches for WHO; the API reads WHAT that person is (role, active flag) from its own `tbl_user` on every call (`CallerIdentityMiddleware`; a few seconds of `CallerStateCache`, dropped by every `UserService` change of that user: role, active flag, password, security stamp, deletion) and **does not read `X-User-Role`** for such a request. A cookie that was issued to a superadmin is therefore a superadmin's only as long as the row says so: the very next call after a demotion or a deletion is the demoted or deleted person's. An inactive or missing user is not a superadmin and not authenticated (no person to scope folders for). A caller that holds the internal key and names nobody (the tray's lock and alarms, `NodeFrontClient`, the CLI, the blind console) keeps stating its role in the header, as before. While a sealed database is closed there is no table to read: nobody named by `X-User-Id` is a superadmin then, except on the one superadmin route a closed node still serves (the progress poll of the encryption migration); every other route answers 503 before identity matters. The Web layer sends `X-User-Id` for every signed-in person and never a role without it, and checks the cookie's security stamp against the API on EVERY request to a superadmin page or superadmin proxy route (`PrincipalStampValidator`, `SuperadminRoutes`): no cache, and a check that cannot be answered (API unreachable, 5xx) rejects the cookie, so the person signs in again. Other routes keep the five-minute cache and fail open on an API hiccup; what they may do is the API's call. |
| Removing a superadmin is a process (2.12, ADR 0014) | `OffboardingService` (`server/BeeMemoryBank.Api/Services/Offboarding/`) owns the demotion and the deletion of a superadmin for the Users page, `PUT`/`DELETE /api/users/{id}`, `/api/offboarding` and the CLI (`bmb user remove-superadmin`, `bmb offboarding status|continue`): S0 lock-out in one transaction on the accounts node (`UserService.LockOutForRemovalAsync`), S1 identity re-key (`IdentityRekeyStep` on `NodeIdentityRekeyService`: this node re-keys with reason `offboarding:<id>`, shared full nodes are asked with the signed control event `node_rekey_request` and serve it from the driver's pass, `ServeRekeyRequestsAsync`; a seed kept outside the database is said in node_state as `identity_rekey = external`), S2 shared doors (`SharedDoorsStep` on `SuperadminDoorsPublisher.PublishForRemovalAsync`, only while this node is `accounts_home`; confirmed by `applied_doors_event` — a list the accounts node wrote itself, at or above the published version — with `local_superadmin_door_count` = 0 and `removed_mirrors` = 0 in node_state), S3 review, the administrator's check of every shared server (`ServerCheckAsync`, `/Admin/ServerCheck`, fingerprint typed on the driving node), S4 quiet rotation with reason `offboarding:<id>`, S5 close (`CloseRemovalAsync`). State in `tbl_offboarding` / `tbl_offboarding_node` (migration 051), confirmations from `tbl_node_state`, the process travels as `offboarding_state`, the tombstone as `person_removed` (`tbl_removed_person`, enforced by `RemovedPersonEnforcer` on apply, after a restore, at start and after a join). The driver (`OffboardingDriver`) runs open processes every 20 s; the page "People being removed" (`/Admin/Offboarding`) and a banner on the Admin index show them. The take-over is single-writer and makes the taking node the accounts node (ADR 0014). Tests: `Integration.Tests/Offboarding/` (process mechanics, the leaver's toolkit, those who stay, `RemovalWiringTests` with the real S1 and S2). |
| Taking access away is one transaction | `UserService.DemoteSuperadminAsync` (role change, the person's key slot, per-user folder rules, remote tokens, agents, security stamp) and `UserService.DeleteUserAsync` (account, key slot, remote tokens, agents, stamp) each commit together or not at all; since 2.12 the frame also refuses to delete a password door unless another active superadmin holds a sealed (v2) door on the node, so the device box never stays a copy of the leaver's door; the folder-rule and caller caches are dropped before the call returns. Every agent the person owns is revoked (`status = 'D'`, wrapped key wiped), every remote token deleted, and — since 2.12 — every recovery key they own revoked with their other doors (`PersonDoors`): nothing personal outlives the person's rights. A demotion with no explicit access choice (a role that lists folders, per-user folder rules, or `allowOpenRole = true`) is refused; the person's own `access_mode` becomes `all` only with `allowOpenRole = true` on an open role and no allow rule of their own, so there is no window in which a former superadmin sees every folder; `PUT /api/users/{id}` carries the choice, `UpdateUserAsync` no longer demotes, and `/api/restrictions/user` still refuses a superadmin target. The Users page never crosses the line with a role dropdown: the Edit dialog shows a superadmin's role and offers an ordinary user no `superadmin` option, and two separate actions of the row do the crossing - "Make superadmin..." (a confirmation that says in plain words what the person gets: the key to all data, every folder, the right to connect full copies of the bank, and that taking it back is a multi-step removal) and "Remove superadmin rights..." (a dialog with a warning mark that says what is taken away now and what is not, and whose button stays off until the access choice is complete: folders, a role that shows only listed folders, or the open role with an explicit tick). Nobody removes their own rights from the page, and the last superadmin's button is off. Tests: `UsersPageSuperadminActionsTests` (the markup), `UsersPageScriptTests` with `JsHarness/users-page-harness.js` (what the dialogs do). |
| Dream is node-local and inert until a person clicks | The sleep-time advice pass (docs/dream.md) writes only its own six `dream_*` tables in `chat.db` — sealed columns under the chat key, never in a snapshot, never in a sync event, absent on a blind node — so its records survive a DEK rotation and never reach another node. It changes content only through the ordinary article/tag/folder services, in the HTTP session of the superadmin who pressed Apply, under that person's access scope; the model, when switched on, has a fixed input, a schema-checked JSON answer, a per-run budget, and no tools |

## New Models & Services

### Models

| Model | Fields | Purpose |
|---|---|---|
| **ArticleVersion** | `Id`, `ArticleId`, `VersionNumber`, `Title`, `TreePath`, `Ciphertext`, `IV`, `EncryptedDek`, `DekIV`, `UpdatedBy`, `CreatedAt` | Encrypted version history entry: a save that changes the text keeps the previous one; a text replaced by another node's edit is kept too (`replaced_kind`, see sync.md) |
| **FolderAclEntry** | `Id`, `UserId`, `FolderId`, `Effect` (Allow/Deny), `IsReadOnly`, `CreatedAt` | Per-folder ACL entry — each row is self-describing (allow or deny). Mixing allow+deny rows for one user is allowed (deny wins) |
| **Role** | `Name`, `DisplayName`, `Description`, `IsSystem`, `AccessMode`, `BasePolicy`, `CreatedAt`, `UpdatedAt` | A node-local role. `Name` is immutable identity (it is the value in `tbl_user.role`) and is stored `COLLATE NOCASE` — a role differing from `superadmin` only in case would be unprivileged to `CallerIdentity`'s ordinal check and privileged to the Web layer's case-insensitive one. `AccessMode` (`all`/`listed`) says whether holders see the whole vault or only listed folders; `BasePolicy` (`open`/`closed`) is the same value in the words of the older column |
| **RoleAclEntry** | `RoleName`, `FolderId`, `Effect` (Allow/Deny), `IsReadOnly`, `CreatedAt` | The same rule shape as `FolderAclEntry`, attached to a role instead of one user |

### Services

| Service | Purpose |
|---|---|
| **FolderAccessService** | Enforces per-folder access control for users and agents. Resolves the caller's role, then merges that role's rows from `tbl_role_folder_acl_entry` with the caller's own rows from `tbl_folder_acl_entry`; provides `IsAccessDenied()` and `FilterArticles()`/`FilterFolders()` helpers used by all MCP tools and API endpoints. Deny wins over allow. A `listed` role or account with no allow sees nothing. The calculation from rules to paths is one place (`FolderRuleResolver`), used by Dream's move advice too. Fails closed on an unresolvable user or role. Results are cached per user (60s TTL, namespaced by database); `InvalidateRoleAsync` fans a role edit out to every holder |
| **RoleService** | Every guard around roles, in one auditable place: name validation (lower-case `[a-z0-9_-]`, reserved names refused), system-role protection, refusing to delete a role users still hold, refusing folder rules on `superadmin` (superadmins bypass them, so the rule would be silently inert), and the cache invalidation each mutation must trigger |
| **TreePathCanonicalizer** (in `BeeMemoryBank.Core.Services`) | Single source of truth for folder-path normalisation. `Canonicalize` collapses `//`, strips trailing `/`, rejects `..` / `.` / control chars / NUL. Wired into `FolderService.NormalizePath`, `ArticleService.CreateAsync/UpdateAsync`, and the `EventApplier` payload validation gate. Cosmetic non-canonical input is allowed at sync apply (forward compat with pre-canonicalisation peers); strictly illegal segments are silently dropped |
| **InvisibleModeService** | Controls whether this node is visible to sync partners. When invisible, the node does not advertise itself during sync handshakes, useful for maintenance or testing without affecting the sync network |
| **HardDeleteService** (in `BeeMemoryBank.Sync`) | Permanently purges an article or one folder row with what was below it. The rows, the purge audit and the `hard_delete` sync event are written in a single SQLite transaction; media files are removed after the commit. Receivers compare versions (see `docs/sync.md`, Hard Delete) |
| **ObsidianImportService** (in `BeeMemoryBank.Core`) | Parses an Obsidian vault ZIP stream: strips frontmatter, normalizes Windows backslash paths, skips `.obsidian/` config, rewrites `![[image.png]]` / `![alt](image.png)` embeds to encrypted media URLs, and creates one article per `.md` file. Per-article errors are isolated and surfaced in the import report |
| **DekRotationService** (in `BeeMemoryBank.Api`) | Orchestrates DEK rotation: Propose (generate new DEK, emit sync events) → Accept (pre-rotation snapshot, destructive re-wrap of all DEKs in a single transaction, update sentinel + epoch). Also handles auto-accept for peer rotations and retry of deferred auto-accepts after unlock. Implements `IDekRotationApplier` |
| **LazySlotRewrapService** (in `BeeMemoryBank.Api`) | Walks the chain of Applied DEK rotations to transparently re-wrap a user's key slot when their slot was wrapped with a previous DEK. Triggered automatically on unlock when sentinel mismatch is detected. Since 2.12 only a v1 straggler door needs it (the quiet rotation re-seals every v2 door); the walk re-writes the slot as a v2 door through `SlotDoors` |
