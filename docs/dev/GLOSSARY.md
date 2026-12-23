# Glossary

Words as this project uses them. Where a document explains more, it is named.

**People and nodes**

- **Node** — one copy of the bank on one device. Kinds: accounts node, full copy, blind copy (`AGENTS.md`, section 1).
- **Accounts node** — the node where people sign in through the browser; accounts, roles and folder rights live here.
- **Full copy** — a node with all data and the master key (desktop and phone apps, a second server). Joins with a
  superadmin's password.
- **Blind copy / blind node** — a node that stores ciphertext it cannot read; joins by invitation, has no rights
  (`docs/blind-node/`).
- **Hub** — the full node a blind copy calls home to.
- **Mirror** — a user's own bank that copies the folders allowed to that user; not a node of the network.
- **Personal / shared node** — personal belongs to one person and goes when they go; shared belongs to nobody
  (`docs/adr/0014-people-and-shared-nodes.md`).
- **Superadmin** — a person who holds the master key. **User** — signs in on the accounts node only, has no key.
- **Role** — a named set of folder rules (allow, deny, read-only).
- **Agent** — an AI agent that works with the bank through MCP with a `bee_…` key; its rights are its owner's.
- **Removal (offboarding)** — the process that takes a superadmin's rights away step by step; the person shows as removed
  only when every step is confirmed.

**Keys and locking**

- **Vault** — the encrypted content of a bank and the code that guards it (`libs/BeeMemoryBank.Vault`).
- **DEK** — the master data-encryption key of the vault. **KEK** — a key derived (Argon2id) from a password that wraps the
  DEK.
- **Key slot** — one wrapped copy of the DEK: per person (password), per device, per recovery key.
- **Unlock** — deriving a KEK and holding the unwrapped DEK in memory; **locked** — no DEK in memory.
- **Sealed node / sealed database** — the database file itself is encrypted; nothing reads it until unlock
  (`docs/sealed-database.md`).
- **Door** — a way to open a sealed node: a password, a recovery key, an agent key, OS or server auto-unlock.
- **Boot store** — the small file a locked node reads before anyone unlocks it.
- **Recovery key** — an offline key of one superadmin that can reset a password and open the vault; revoked one by one
  (`docs/account-recovery.md`). **Recovery box** — sealed material that lets a recovery key or a device open the current
  master key.
- **Re-key / key rotation** — replacing the DEK (or a node's identity key); everybody who stays gets the new key without
  doing anything.
- **Security stamp** — a per-user value whose change ends all web sessions of that user.

**Sync**

- **Event** — one signed change that travels between nodes; ordered by a **Lamport clock** plus `SourceNodeId`, never by
  wall-clock time (`docs/sync.md`).
- **Whitelist** — the list of paired peers with their Ed25519 identity keys.
- **Pairing / join** — making a node a member of the network; **invitation**, **pair code**, **match code** — the
  one-time line and the codes used for it.
- **Protocol 4** — the current sync protocol: metadata travels encrypted; **clear fields** are the few that stay readable
  (`docs/design/protocol4-clear-fields.golden.txt`).
- **Capability** — a feature flag a peer announces in the handshake (e.g. `identity-rekey-v1`); old peers lack new ones.
- **Snapshot / restore** — a full backup of a node and bringing it back (`docs/snapshot-restore.md`).
- **Compaction** — dropping old events that every peer already has (`docs/compaction.md`).

**Storage**

- **Migration** — a numbered SQL file in `libs/BeeMemoryBank.Storage/Migrations/`; **baseline** — `040_baseline.sql`;
  **ledger** — `tbl_migration`; **adoption** — accepting an old release's ledger without replaying it
  (`docs/dev/MIGRATIONS.md`).

**Features**

- **Dream** — the sleep-time pass that gives advice about the bank (`docs/dream.md`).
- **Providers** — the AI model providers the node can call (`docs/ai-providers.md`).
- **Long operation** — anything that makes the user wait; it uses the shared "please wait" helper
  (`docs/long-operations.md`).

**Development**

- **Golden file** — a checked-in file that pins generated output (DI, routes, type lists); regenerated with
  `BMB_UPDATE_GOLDEN=1` (`docs/dev/TESTING.md`).
- **Inventory test** — a test that lists every place of one kind in the code (e.g. every `.Message` shown to a user) and
  fails when the list changes.
- **Shard** — one of the four CI parts of the suite (`scripts/run-test-shard.sh`).
- **Flaky test** — a test that fails now and then; it is fixed, never re-run to green.
- **Test fleet** — seeded reference installs of every released version, used for upgrade and mixed-version checks.
