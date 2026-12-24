# Encryption & Key Management

## Overview

The entire encryption system solves one problem: article texts must be unreadable without the master password. At the same time: title-based search works without the password, synchronization between nodes works without the password, and changing the password does not require re-encrypting all articles.

This is achieved through **envelope encryption** — three levels of keys, where each level encrypts the next.

## Three Levels of Keys

```
Level 1: Master password (in the user's head)
    │
    ▼ Argon2id(password, salt, 64MB, 3 iter, 4 threads)
    │
Level 2: KEK → decrypts → Master DEK (one per entire node network)
    │
    ▼ AES-256-GCM unwrap
    │
Level 3: Master DEK → decrypts → Article DEK (unique per article)
    │
    ▼ AES-256-GCM unwrap
    │
    Article DEK → decrypts → article plaintext
```

**Why three levels instead of one?**
- Password change: re-encrypt a single Master DEK (one AES-GCM operation), articles are untouched
- Per-article DEK: compromising one article does not expose the rest
- Agents: a **superadmin's** agent stores the Master DEK encrypted with its API key — another "entry point" to the same DEK, no more privileged than that superadmin's own web login. An ordinary user's agent stores no such thing at all (see the Agent section below) — it is not an "entry point" to the vault, only to whatever content the vault already has decrypted for someone else.

**A fourth key joins once metadata encryption is switched on (2.6.0).** Activating metadata encryption
creates the **metadata key (MEK)**: 32 random bytes, wrapped by the Master DEK (with the key id, its
generation and the DEK's fingerprint bound in as additional data), replicated as a clear control event
that blind copies store but cannot open. It encrypts the *metadata* of sync events — the payload that
otherwise travels as plaintext JSON — and exists only in memory while the vault is unlocked. **Every
DEK rotation creates the next MEK generation**, so it inherits the rotation's property of locking out
a peer the rotation left out. See [sync.md](sync.md#metadata-encryption-protocol-4) for what it
protects and what a relay still learns.

**A fifth key seals the disk itself, once the node is encrypted ("Encrypt this node", 2.6.0).** An
encrypted — *sealed* — node's database files are page-encrypted (SQLite3 Multiple Ciphers / SQLCipher
4) under a per-node **database key (DBK)**: 32 random bytes, node-local, reached through one more link
in the chain. A *door* (a copy of a key slot kept in a small plaintext boot store) unwraps the Master
DEK, the Master DEK unwraps the DBK (AES-256-GCM, node id and generation bound in as additional
data), and the DBK derives the per-page keys with HKDF-SHA256. The DBK exists on disk only wrapped and
in memory only while the node is open; a DEK rotation re-wraps its wrapper and rewrites no encrypted
page. See [sealed-database.md](sealed-database.md) and
[ADR-0010](adr/0010-database-closed-until-unlock.md).

## Database Storage

### Key Slots (`tbl_key_slot`)

Every entry point that can unlock the vault — each user, each recovery key — owns one row in `tbl_key_slot` (a *door*) containing the Master DEK behind a key derived from that entry point's secret.

```sql
-- One slot per unlock pathway
slot_type:           "user"          -- per-user slot; tbl_user.key_slot_id → tbl_key_slot.slot_id
                     "recovery"      -- recovery key slot (personal since 2.12: belongs to the superadmin who issued it)
                     "password"      -- legacy single-slot type, only on pre-A2 nodes
                     "os_auto_unlock", "server_auto_unlock", "quick_unlock"   -- secret-keyed doors (no salt, no Argon2)
encrypted_master_dek: BLOB           -- door v1: AES-256-GCM(master_dek, kek), 48/49 bytes; door v2: the 93-byte sealed box
iv:                  BLOB            -- v1: 12 bytes (GCM nonce); v2: a copy of the box nonce (not used to open)
salt:                BLOB            -- 32 bytes (Argon2id salt, unique per slot)
argon_memory:        65536           -- 64 MB
argon_iterations:    3
argon_parallelism:   4
door_version:        1 | 2           -- migration 046: 1 = a wrap under the KEK, 2 = a sealed box
door_public_key:     BLOB            -- v2: the door's X25519 public key
dek_fp:              TEXT            -- DekFingerprint of the DEK the door yields; NULL = unknown
owner_user_id:       INTEGER         -- the person the door belongs to (user slots kept by the database; recovery slots since 2.12)
created_by_user_id:  INTEGER         -- who made the door, when known
label:               TEXT            -- e.g. the device of a quick-unlock door, or a recovery key's memory aid
```

**Door format v2 (sealed doors, 2.12, [ADR 0012](adr/0012-sealed-doors.md)).** The KEK is derived as always; it then derives an
X25519 key pair (`HKDF-SHA256(KEK, door salt, "bmb-door-x25519-v1")`, clamped), and the Master DEK is *sealed* to the public key:
`box = 0x02 || eph_pk(32) || nonce(12) || AES-256-GCM(key, dek)`, where `key = HKDF-SHA256(X25519(eph_sk, door_pk), door_pk || eph_pk,
"bmb-door-v2\0" || kind)` and the additional data is `0x02 || door_pk || eph_pk`. Opening is KEK → door key → shared secret → AES-GCM, then
the sentinel check as before. Unlike a wrap, a box can be written to a door from its public key alone, without the secret. Every new door is
v2 (`Doors` in the Vault is the one place that opens either format and writes v2); a v1 door is opened for as long as it exists and becomes
v2 at the first successful use of its secret (a password or recovery door at an unlock, a password check, a recovery reset or a
superadmin's sign-in on an open node; the auto-unlock doors and agents as described in their sections; the lazy rewrap writes v2). The
legacy single `password` slot stays v1 until it is migrated to a `user` slot (a box is bound to its kind). Each replacement keeps the slot
id and follows the door-replacement order below. A node with a v2 door cannot be downgraded. The *device recovery box* a superadmin's door
publishes for the blind copies is a byte copy of a v1 door, and for a v2 door `wrapped = 0x02 || door_pk(32) || box(93)` beside the same salt
and Argon2 preset; a restore opens either with the password. Nodes advertise the capability `door-box-v1`.

**`quick_unlock`** is a secret-keyed door like the auto-unlock ones, for a phone that keeps only a 32-byte secret in its key store
(`QuickUnlockDoors`: create, open, open while closed, remove). No password path tries it (it has no salt). The iPhone's Face ID unlock
is such a door (`mobile/BeeMemoryBank.FullIos/Services/QuickUnlock.cs`, `docs/full-node/IOS.md`): one per phone, owned by the phone's
administrator, the secret in the Keychain behind the biometry; the older Keychain-wrapped master key is converted at the next unlock.

**Important:** The salt is randomly generated per slot. Even with the same password on two nodes, the KEK will differ. The Master DEK is the same across the network (transferred during `join`).

**Multi-user model:** every active user with login access has a `tbl_user.key_slot_id` pointing to their personal slot. This lets two superadmins unlock the same vault with different passwords. Adding a user creates a new `tbl_key_slot` row wrapping the same Master DEK with the new user's KEK.

**Recovery keys are personal (2.12).** A recovery key belongs to the superadmin who issued it, for themself: its slot records `owner_user_id` and `created_by_user_id` (and an optional `label`). The forgot-password reset it powers (`UserService.ResetPasswordWithRecoveryKeyAsync`) resets only that owner's password — naming another superadmin is refused exactly like a wrong key, after the same Argon2id work, so it is no oracle for who owns which key. A key issued **before 2.12** has no owner on record and keeps the older rule (it resets any active superadmin); such keys, the un-migrated legacy `password` slot, and agents with no owner form the *unknown-owner set* (`UnknownOwnerDoors`) that a removal revokes by default. Unlocking the vault with a recovery key is unchanged — the door opens for whoever holds the key. Revoking a key (one, or all with no owner) is refused if it would leave no door a person can open (`SlotDoors.EnsureAPersonDoorRemainsAsync`); auto-unlock doors are machine secrets and do not count. Demoting or deleting a superadmin revokes that person's recovery keys with their other doors (`PersonDoors`). See [account-recovery.md](account-recovery.md).

**Legacy "password" slot:** before the password unification (Phase A2), every node had a single shared `slot_type='password'` row. New nodes initialize directly with `user`-type slots; existing nodes are migrated transparently on the first successful unlock by `LegacyPasswordSlotMigrationService`. See [Password Unification](#password-unification) below.

### Article Body (`tbl_article_body`)

```sql
article_id:    TEXT  -- FK → tbl_article
ciphertext:    BLOB  -- AES-256-GCM(plaintext, article_dek)
iv:            BLOB  -- 12 bytes
encrypted_dek: BLOB  -- AES-256-GCM(article_dek, master_dek)
dek_iv:        BLOB  -- 12 bytes
```

Each article has its own random DEK (32 bytes). On creation: `article_dek = SecureRandom(32)` → encrypt body → wrap DEK.

### Article Version History (`tbl_article_version`)

Each article version stores its own DEK, separate from the current article's DEK. This allows the full version history to remain decryptable even as the current article's DEK changes over time.

```sql
article_id:    TEXT  -- FK → tbl_article
version_number: INTEGER -- monotonically increasing
encrypted_body: BLOB  -- AES-256-GCM(plaintext, version_dek)
iv:            BLOB  -- 12 bytes
encrypted_dek: BLOB  -- AES-256-GCM(version_dek, master_dek)
dek_iv:        BLOB  -- 12 bytes
updated_by:    TEXT  -- actor who made this version
```

Versions are created automatically on every article update. The same envelope encryption pattern applies: master DEK → unwrap article version DEK → decrypt body. Source references: `libs/BeeMemoryBank.Core/Models/ArticleVersion.cs` and `libs/BeeMemoryBank.Sync/EventApplier.cs`.

### User Key Slots (`tbl_user`)

```sql
role:               TEXT  -- "superadmin", "user"
password_hash:      TEXT  -- Argon2id hash for login authentication
encrypted_dek:      BLOB  -- AES-256-GCM(master_dek, kek_from_user_password) — only for superadmin
dek_iv:             BLOB  -- 12 bytes
dek_salt:           BLOB  -- 32 bytes (Argon2id salt)
```

Each superadmin has their own key slot wrapping the Master DEK with their password. This allows multiple people to unlock the system independently. Users with the "user" role can only log in when the system is already unlocked — they have no key slot.

**Replicated superadmin doors on shared nodes (2.12, [ADR 0014](adr/0014-people-and-shared-nodes.md)).** A shared non-home node that applies `superadmin_doors_set` from the accounts node creates `replicated = 1` superadmin rows with an empty `password_hash` and a v2 `user` door sealed from the account holder's `{salt, argon_memory, argon_iterations, argon_parallelism, door_public_key}` via `Doors.SealTo` (neither password, private key, nor Master DEK ever leaves the accounts node in the event). Authentication opens that specific slot via `TryOpenUserDoorAsync` (or reuses the slot already opened during closed-sealed startup in `OpenSessionForLoginAsync`), keeping 1 Argon2id derivation parity across unknown/wrong/foreign/valid credentials and rejecting password, hint, role, or delete mutations on replicated rows (`ReplicatedUserException`, naming the accounts node).

**Promotion is deferred, not instant.** Building a key slot requires the target user's *plaintext* password, which the admin doing the promoting does not have. So promoting an existing user to superadmin only changes their role: `key_slot_id` stays `NULL`, and the slot is created at the promoted user's next successful login (`UserService.ProvisionMissingKeySlotAsync`, called from `/api/session/login`), or earlier if an admin resets their password. Provisioning commits through a conditional `UPDATE … WHERE key_slot_id IS NULL AND role = 'superadmin' AND is_active = 1`, so two concurrent logins cannot each leave a slot behind — an orphaned slot would keep answering to that password forever, surviving every later rotation.

**A demotion is one transaction and says what the person may see afterwards.** `UserService.DemoteSuperadminAsync` changes the role, deletes
the person's key slot (its boot-store copies are retired first, as for every slot deletion), writes the per-user folder rules, deletes the remote
tokens, revokes the agents and bumps the security stamp together: there is no moment at which the person is an ordinary user who can see every
folder. A demotion that carries no explicit access choice is refused: a role that lists folders (access mode `listed`), per-user
`folderRules` (built-in `user` role only, the same limit `/api/restrictions/user` has; they replace any rows left from before a promotion), or
`allowOpenRole = true`, the caller saying out loud that the open built-in role is meant. The built-in open role is never the default. The person's own
`access_mode` is `all` only with that `allowOpenRole` on an open role and without an allow rule of their own; every other demotion leaves them `listed`. `PUT /api/users/{id}`
with a superadmin target and a different role takes these fields (`allowOpenRole`, `folderRules`); `UpdateUserAsync` itself refuses to demote.

Because "another superadmin exists" no longer implies "another superadmin can unlock", demoting or deleting a user refuses to drop their slot unless some **other active superadmin still holds one** (`EnsureAnotherSuperadminHoldsAKeySlotAsync`). Counting rows in `tbl_key_slot` is not equivalent and was the earlier, weaker check: a `recovery` slot opens only with the recovery key, and an `os_auto_unlock` slot has no KDF parameters at all so `UnlockAsync` skips it — either one pads the count past the guard while leaving nobody able to unlock with a password. For the same reason, `KeyManagementService.RemoveSlotAsync` clears `tbl_user.key_slot_id` for the slot it deletes: a dangling id makes the user look provisioned and silently suppresses re-provisioning at their next login. Since 2.12 the transition also revokes the person's **recovery keys** (a recovery key is personal): `PersonDoors.RevokeAllOfAsync` retires and deletes their user door, their recovery keys and their auto-unlock agents' doors in the same transaction, in the boot-store order.

### Agent (`tbl_agent`)

```sql
key_prefix:     TEXT  -- "bee_a1b2c3d4" (first 12 characters for UI display)
key_hash:       TEXT  -- SHA256(full_api_key) — for database lookup
encrypted_dek:  BLOB  -- AES-256-GCM(master_dek, derived_key); NULL unless owner is a superadmin
dek_iv:         BLOB  -- 12 bytes; NULL alongside encrypted_dek
salt:           BLOB  -- 16 bytes (v1 and v2); NULL for legacy v0 agents, and NULL alongside encrypted_dek
kdf_version:    INT   -- 0 = legacy SHA256, 1 = HKDF-SHA256, 2 = sealed door (2.12), 0 also when there's no wrapped DEK at all
door_public_key: BLOB -- v2: the agent door's X25519 public key
dek_fp:         TEXT  -- DekFingerprint of the DEK the door yields
```

**KDF v2 (sealed agent door, 2.12):** the KEK is the v1 derived key below; `encrypted_dek` holds a 93-byte box sealed to the door's public key
(kind `agent`, [ADR 0012](adr/0012-sealed-doors.md)). New auto-unlock agents are always v2; a v0/v1 agent is sealed again at its first
authenticated request while the vault is open.

**H6 fix — wrapping is opt-in by owner role, not universal.** Every agent used to get a wrapped
Master DEK regardless of who owned it, which made an ordinary, folder-restricted user's
self-service agent key (limit 20 per user) cryptographically a key to the *entire* vault — the
folder ACL and read-only flag are enforced only in software over already-decrypted content, not
by the key material itself. Now `encrypted_dek`/`dek_iv`/`salt` are only populated when the
agent's owner is a superadmin at creation time (`AgentEndpoints.MapPost "/"`,
`AgentCommand.HandleCreateAsync`) — a superadmin can already unlock the vault through the web UI,
so their agent doing it too adds no capability an attacker didn't already have by compromising
that person. Every other owner gets `NULL` in all three columns: `Agent.CanAutoUnlock` is false,
`AgentAuthMiddleware` never attempts to decrypt anything for that row, and the key authenticates
exactly as before — it just can't unlock a locked vault, and a stolen copy of the database file
yields nothing usable from its row alone. Migration `014_agent_dek_optional.sql` retroactively
clears these three columns (and resets `kdf_version` to 0) for every pre-existing agent whose
owner isn't a superadmin; this is irreversible (there is no way to re-wrap without the plaintext
API key, which is shown only once at creation). Demoting a superadmin
(`UserService.DemoteSuperadminAsync`) and deleting any user (`UserService.DeleteUserAsync`) do the same
clearing live, for the same reason, and go further: every agent the person owns is **revoked** (`status = 'D'`, whether or not it
carried a wrapped key) and their remote API tokens are deleted, in the same transaction as the role change or the deletion
(release 2.12). **Promoting** a
user to superadmin does NOT retroactively wrap their existing agents' keys either, for the exact
same reason (no plaintext API key to derive from) — only a newly created agent, made after the
promotion, gets wrapped.

**KDF v1 (current):** `derived_key = HKDF-SHA256(api_key, salt=tbl_agent.salt, info="bmb-agent-dek-v1")` with a per-agent random 32-byte salt. The salt prevents pre-computation: an attacker who steals the database AND a leaked api_key from one agent cannot precompute keys for any other agent.

**KDF v0 (legacy):** `derived_key = SHA256(api_key || "bmb-encrypt")`. Still accepted on read for agents created before the migration; new agents are always v1. `AgentAuthMiddleware` dispatches by `kdf_version` so a single API surface handles both — but only ever for a row that has a wrapped DEK at all (see the H6 note above).

**Key point:** `key_hash != derived_key`.
- `key_hash = SHA256(api_key)` — for lookup
- `derived_key = HKDF(api_key, salt, info)` — for AES-GCM (v1)

Even with database access (key_hash + salt), the derived key cannot be reconstructed without the original api_key (SHA256 is irreversible, key has 128 bits of entropy).

### Node Identity (`tbl_node_identity`)

The Ed25519 private key used to sign sync events is stored encrypted under the master DEK:

```sql
ed25519_public_key:    BLOB  -- 32 bytes, plaintext (used for verification by peers)
ed25519_private_key:   BLOB  -- v=0: raw 32-byte seed (legacy); v=1: AES-256-GCM(seed, master_dek)
ed25519_private_key_iv: BLOB -- 12 bytes (v=1 only)
ed25519_private_key_v:  INT  -- 0 or 1; 2 = the seed lives outside the database, in a device key store (blind nodes, phones)
```

**Why encrypted:** Without it, a rooted attacker who exfiltrated `beememorybank.db` could sign arbitrary sync events as this node and propagate hard-deletes / restore-network across the cluster.

**Migration:** `UpgradePrivateKeyToV1Async` runs on every successful unlock — fresh nodes are always created v=1 (`InitializationService` and the mobile `NodeSetupService.JoinAsync` both call `NodeIdentityCrypto.EncryptPrivateKey` before persist). Legacy v=0 nodes get upgraded the first time the user unlocks. The `SignWithIdentity` helper dispatches by `Ed25519PrivateKeyV`.

**A new identity key (2.12).** The identity seed is inside every full backup of the node, protected only by the master key,
so a person who kept an old backup and an old password could sign as the node; changing the master key does not change it.
A re-key ([ADR 0013](adr/0013-identity-rekey.md)) writes a new seed wrapped under the current master DEK in the same
transaction as the `node_key_rotated` event, with SQLite `secure_delete` on so that the old wrapped seed is overwritten rather
than left in a free page; the seed buffers are cleared afterwards. The retired public keys are kept in
`tbl_node_key_history` (newest 16 per node) so that old events and packages still verify; they never authenticate again.
A node whose seed lives in a device key store (`ed25519_private_key_v = 2`, blind nodes and phones) **cannot be re-keyed
from here** — this release has no re-key path for an external key, and the attempt is refused with the advice to remove
the node on another superadmin's device and set it up again as a new node. When a peer re-keys, the Android ingest key
store enrols the seed again if the enrolled one is not the seed of the current key.

### Node data keys (`tbl_node_data_key`) and chat.db

Data a host keeps **outside** `beememorybank.db` is sealed under a random 32-byte *node data key*
rather than under the Master DEK, and only the wrapped key lives in the vault database (migration
026):

```sql
key_name:    TEXT  -- primary key; 'chat' is the Api's chat.db key
wrapped_key: BLOB  -- DekManager.WrapDek framing, AAD = "bmb-node-data-key-v1:" || key_name
iv:          BLOB  -- 12 bytes
created_at:  TEXT
```

**Why:** chat.db (AI chat transcripts, tool-call arguments, attachments, stored LLM provider keys) is
a separate SQLite file. DEK rotation is one transaction in the vault database and cannot re-encrypt
another file, so chat rows sealed directly under the Master DEK became permanently undecryptable
after every rotation. Now the rotation re-wraps each `tbl_node_data_key` row inside its transaction
(initiator and peer alike) and chat.db is never touched: the chat key itself never changes.

**Row markers in chat.db.** Every ciphertext column has a sibling key-version column
(`content_key_v`, `tool_calls_key_v`, `chat_attachment.key_v`, `chat_api_key.key_v`): `1` = chat
key; `NULL` = legacy (Master-DEK ciphertext, or plaintext from before chat encryption); `-1` = legacy
ciphertext that no available Master DEK opened when it was migrated (left intact, never rescanned).
`ChatHistoryBackfillProcessor` moves legacy rows onto the chat key in the background, and
`ChatDekRotationHook` runs the same migration to completion right before every rotation. Until a
row is moved, readers open it with the current or a retired Master DEK.

**Node-local.** Never synced, not in `SnapshotTables.Replicated` (so a peer/join package carries an
empty table — a joiner creates its own key), wiped by a node reset. The unwrapped chat key is cached
in memory while unlocked and wiped on `SessionService.Locked`.

**Restores.** A local snapshot restore (the "this node only" kind, which also gives the node a new node id and
Ed25519 key pair — the new identity key is wrapped under the restored database's master DEK, see
[snapshot-restore.md](snapshot-restore.md)) brings back the key row as it was when the snapshot was
taken — the same key if the snapshot post-dates its creation. Restoring a snapshot from before the
key existed (or a database whose key row is damaged) makes the Api create a fresh key on next use;
chat rows sealed under the previous key then read as `[unable to decrypt …]` placeholders (blank
attachments, skipped provider keys) instead of failing. A network restore only imports replicated
tables, so the local key row survives it.

**On a sealed node, chat.db is sealed at the page level too.** "Encrypt this node" page-encrypts
both database files under the DBK; the chat file's page key comes from the same DBK with its own
HKDF purpose. The row-level scheme above is unchanged and stays the layer DEK rotation works
through — a rotation re-wraps the node data key and the DBK's wrapper, and touches no page. What a
sealed node changes for backups and restores (the boot store, file-level copies of a stopped node)
is in [sealed-database.md](sealed-database.md#backing-up-and-restoring-an-encrypted-node).

### Sentinel (`tbl_node_identity.sentinel_value`)

```sql
sentinel_value: BLOB  -- AES-256-GCM("BeeMemoryBank", master_dek)
```

**Purpose:** Allows verifying Master DEK compatibility between nodes without decrypting data.
- During join: the sentinel is transferred along with the key slot
- During sync: can verify that the local DEK is compatible with the remote sentinel
- `decrypt(sentinel, local_master_dek) == "BeeMemoryBank"` → DEK matches

The `sentinel_value` column is part of the initial schema (`001_initial_schema.sql`).

A vault can have **no sentinel**: NULL (a vault older than the check) or an empty value. They are one thing (`MasterKeyManager.IsSentinelMissing`, the
only place that decides it). The doors that cannot verify a key without it (the update hand-off, a phone's quick-unlock key) refuse such a vault; the
others (a password, the server and OS auto-unlock, an agent door, the key of a restored snapshot) have a slot or a session that already proved the key and
open it. A password unlock and "Encrypt this node" make the missing sentinel from the key they proved, with one conditional statement (it stores only while
the value is still missing, so a sentinel another unlock or a rotation stored in the meantime is never replaced).

## SessionService — Master DEK Lifecycle in Memory

```csharp
public class SessionService
{
    private byte[]? _masterDek;  // null = locked
    private readonly object _lock = new();

    // Unlock via password (Web UI Login)
    public async Task<bool> UnlockAsync(string password)
    {
        // Argon2id(password, salt) → KEK → unwrap Master DEK → _masterDek
    }

    // Unlock via agent (Bearer token → encrypted DEK)
    public void UnlockWithDek(byte[] masterDek)
    {
        lock (_lock) { _masterDek = masterDek; }
    }

    // Lock
    public void Lock()
    {
        lock (_lock) { Array.Clear(_masterDek!); _masterDek = null; }
    }

    // Get DEK (returns a copy — caller zeroes it out)
    public byte[] GetMasterDek() => _masterDek?.ToArray()
        ?? throw new InvalidOperationException("Session locked");
}
```

**Security:** The Master DEK exists only in RAM. `Array.Clear()` zeroes the bytes. On process restart, the DEK is lost and a new unlock is required.

## Password Unification

Before the unification (legacy nodes), every BeeMemoryBank install had a single shared key slot of `slot_type='password'`. Anyone who knew the master password could unlock the vault, but there was no per-user separation: the database had no concept of "Bob's slot" vs "Alice's slot".

Phase A introduced per-user slots:

- **A1 (server-side migration).** `LegacyPasswordSlotMigrationService` runs on the first successful `UnlockAsync` call. If the node still has a legacy `slot_type='password'` row, the service either (a) deletes it when a `user`-type slot already exists, or (b) promotes the legacy slot by creating a synthetic admin user (`tbl_user` row with role=superadmin, `key_slot_id` pointing at the existing slot). The migration runs OUTSIDE the password-mismatch catch path, so a migration failure surfaces as a 500 error rather than being silently misclassified as "wrong password".
- **A2 (fresh nodes never create legacy slots).** `InitializationService.InitializeAsync` now creates a `slot_type='user'` slot directly bound to the initial superadmin user, plus the corresponding `tbl_user` row. New nodes never carry the legacy slot at all. The `tbl_migration_marker` table records a `legacy_password_unified` marker so the A1 migration is a no-op on these nodes.

After unification:

- Each active user with login access owns one `tbl_key_slot` row of type `user`.
- `KeyManagementService.ChangePasswordAsync` rotates a user's slot in place: derives a new KEK from the new password, wraps the existing Master DEK with it, swaps the slot's `encrypted_master_dek`/`iv`/`salt`. The Master DEK itself is unchanged. Other users' slots are untouched.
- Recovery keys live as separate `slot_type='recovery'` rows. They're issued via the Admin UI **for the issuing superadmin** (the slot records its owner); the user receives the key once and stores it offline. A recovery slot can be used like a password slot to unlock the vault (the `bmb` command line), and — without signing in — to set a new password for **its owner's** superadmin account: the Sign In page's **Forgot your password? Use a recovery key** (`/RecoverAccess`) and `bmb user reset-password`. Both open only `recovery` slots, never touch the shared session, and re-wrap the master key under the new password in that user's own slot; other users' slots and every recovery key stay as they were. A pre-2.12 key has no owner and keeps the older rule (any active superadmin). See [account-recovery.md](account-recovery.md).

`AddPasswordSlotAsync` is whitelisted to the `user` slot type only — it cannot create the legacy `password` type, and a recovery key must be issued with an owner via `IssueRecoveryKeyAsync` (2.12), not as an ownerless slot here.

## DEK Rotation

DEK rotation replaces the Master DEK — the single key that wraps all per-article and per-media DEKs. Reasons to rotate:

- **Key compromise:** if the Master DEK is suspected leaked, rotation re-encrypts every wrapped DEK with fresh key material.
- **Periodic key hygiene:** limits the blast radius of an undetected compromise.

### Confidential per-peer envelopes (ADR 0006, since 2026-09-04)

The new DEK is no longer wrapped under the *old* DEK for transport — that scheme meant every
current **and revoked** peer already had the material to unwrap every future rotation, since
`tbl_event.payload` is plaintext JSON replicated to every node (see "What is NOT Encrypted" below).
The initiator now seals the new DEK once per currently-trusted peer, in a per-peer X25519 envelope
derived from the Ed25519 identity keys every node and whitelist row already carries — no new key
material needed, and a revoked peer simply receives no envelope it can open:

```
DekEnvelope.Build (per trusted peer):
  peer Ed25519 seed/pubkey → X25519 (birational map; BouncyCastle
                                      Ed25519.ValidatePublicKeyFull rejects any
                                      off-curve/small-order/garbage key rather than
                                      silently deriving a usable-but-wrong secret)
  HKDF-SHA256(shared_secret, salt=rotation_id, info=recipient_node_id) → envelope_key
  AES-256-GCM(newDek, envelope_key) → this peer's envelope
```

The old `AES-256-GCM(newDek, oldDek)` field survives only as a fallback for a peer that hasn't
upgraded past this change; it is nullable and omitted on an all-upgraded mesh. See
`docs/adr/0006-confidential-dek-rotation-x25519-envelopes.md` for the full design rationale,
including what this does and does not fix (a rotation whose commit already shipped under the old
scheme is not retroactively protected).

**On an activated mesh (2.6.0), a rotation also rotates the metadata key.** The initiator creates
the next MEK generation in the same transaction as the DEK swap and publishes it as a
`metadata_key_set` event right after; until it is published, writing new sealed content is briefly
refused (`metadata_key_publish_pending`), and a peer the rotation left out can no more open the new
metadata than the new content. The details are in
[sync.md](sync.md#metadata-keys-and-dek-rotation).

**On a sealed node, a rotation re-wraps the database key's wrapper.** The DBK itself never changes
and no encrypted page is rewritten — the rotation's re-wrap work is exactly as on an unencrypted node.
Since 2.12 the `server_auto_unlock` door is sealed to the new DEK like every other v2 door and its
enable record follows it (below), so "Start unlocked after a restart" stays on; only a v1 server
door (one never used since the update) is deleted, which switches the option off as before. The
record is written before the rotation commits; if that write fails it is written again right after
the commit. Only when it cannot be written then either, or the node stops between the commit and
that write, does the next start find a record that names a door that is gone: it switches the
option off and the node waits for a password (it never opens with the old record). See
[sealed-database.md](sealed-database.md#key-rotation).

**The quiet rotation (2.12, [ADR 0012](adr/0012-sealed-doors.md#the-quiet-rotation)).** Nobody who
stays has to do anything after a rotation. Inside the rotation transaction, on the initiator and on
every peer, every v2 door is sealed to the new DEK from its public key and names it (`dek_fp`): the
superadmins' doors, recovery keys, OS and server auto-unlock, quick unlock, and the v2 auto-unlock
agents; each re-sealed door goes to the boot store as pending before the commit. No door of somebody
who stays is deleted and `tbl_user.key_slot_id` is never cleared. What cannot be re-sealed is a v1
door (only its secret can write it): a v1 password or recovery door is **kept**, and reaches the new
DEK at its next use through the *bridge* below; a v1 OS/server/quick-unlock door and a v1 (kdf 0/1)
auto-unlock agent hold the old DEK under a secret the rotation does not have and are deleted as
before. Right before the rotation the node seals a v1 OS or server door whose secret it can read
(`IUnlockedDoorUpgrade`), so those are re-sealed rather than deleted. The server's enable record names
the old and the re-sealed door (and both DEKs) before the commit and only the new ones after it; a
crash leaves the server armed and the next unlock settles the record.

**The bridge and H10.** The chain row (`tbl_dek_rotation_state.chain_encrypted_new_dek`, NEW under
OLD) is what lets a v1 door reach the current DEK — and what lets somebody with the OLD DEK and a
later copy of the database reach the NEW one. Since 2.12 a rotation writes it **only while the node
has a v1 door**; without one every chain row is cleared in the rotation transaction. The change that
removes the node's last v1 door (its upgrade at first use, or its delete) clears every chain row in
the same transaction (`DekBridge`). The Master key page shows a bridge that is still there (whose
doors, since which rotation) with a button that removes it at once: the v1 doors are deleted and
their owners set their passwords again, as after a rotation before 2.12. Never purged: the retired
links (`tbl_dek_retired_link`) and the retired-DEK store (`retired-master-dek:<commit>` node data
keys), both OLD under NEW: late data and restores need them.

**The rotation's own retired link.** Inside its transaction every node writes the link OLD under NEW
into `tbl_dek_retired_link` (author = itself) with a marker; the reconciler publishes it as
`retired_link_set` after the commit (also after a crash) and removes the marker. The reconciler's
chain walk stays for rotations applied before 2.12.

**What an attacker with the OLD DEK can and cannot do after a rotation.** With a copy of the database
made *before* the rotation: everything that copy held, as before (data already given). With a copy
made *after* the rotation, on a node without v1 doors: nothing new — no row yields the NEW DEK from
the OLD one (the chain is gone, the retired material is OLD under NEW, the doors are sealed to keys
derived from secrets, the node identity seed is under the NEW DEK so the per-peer envelopes of the
commit stay closed). On a node that still has a bridge, the chain row yields the NEW DEK: the bridge
is visible on the Master key page and can be removed. Commit events of pre-ADR-0006 rotations in an
uncompacted log keep NEW under OLD for those old rotations (honest limit).

### Three-Step Flow (Initiator Node)

The rotation is initiated by a superadmin on one node and propagates to all peers via sync events.

**1. Propose** (`POST /api/dek-rotation/propose`)

- Verifies the master password against the current DEK.
- Generates a new random 32-byte DEK.
- Builds a per-peer X25519 envelope for every currently-trusted peer (see above); a peer with an
  unusable/malformed identity key is excluded from *this* rotation's envelope set — loudly logged —
  rather than aborting the rotation for the entire mesh. The initiator itself is never excluded.
- Reads current `dek_epoch` from `tbl_node_identity`, increments by 1.
- Emits a `dek_rotation_proposed` sync event carrying the envelopes, the new epoch, and a 24-hour expiry.
- Immediately emits a `dek_rotation_commit` event referencing the proposed event ID (MVP: no quorum wait).

**2. Accept** (`POST /api/dek-rotation/accept`)

Returns `202 Accepted` immediately; the destructive work runs in the background. Progress is polled via `GET /api/dek-rotation/progress`.

The rewrap has the node to itself. It takes, in this order, the key-operation lock (never waited for), the heavy-operation lock,
the sync loop paused and every sync session finished, the authoring barrier (local writes finish, new ones wait) and the
event-write gate (`ExclusiveVault`; wipe and seed of a blind node, a network restore and encrypting the node use the same
order). Each gate is closed only when whoever is waited for at it can still finish: a compaction holding the heavy-operation lock
and a sync cycle may still author. Pausing the sync loop is shared, not exclusive. A rotation takes the heavy-operation lock before
it reads or checks the state of the bank (an auto-accept verifies the commit's signature first), so that no restore or compaction
runs between the check and the rewrap. Each wait is limited to two minutes; one that
runs out changes nothing and leaves the commit pending.

The accept phase:

1. Creates a **pre-rotation snapshot** automatically (`VACUUM INTO`).
2. `DekRotationMaterial.ResolveNewDek` opens this node's own envelope from the commit payload (or,
   for a legacy pre-ADR-0006 sender, unwraps the fallback `encrypted_new_dek` with the old DEK).
3. Verifies the admin's password a second time (prevents a typo from destroying the vault).
4. **Re-wrap** inside a single SQLite transaction:
   - Walks `tbl_article_body`, `tbl_article_version`, `tbl_conflict_version`, `tbl_media`, the
     embedding projection matrix, and the node's own Ed25519 identity seed — for each row, tries the
     old DEK first (the normal case: unwrap and re-wrap with `newDek`), then the new DEK (the row was
     already re-wrapped by a peer that raced ahead — left alone), and only if neither opens it is the
     row counted as unreadable and skipped, rather than aborting the whole transaction. Rows framed
     before DEK versioning existed (pre-`v1`, no AAD) keep that original framing instead of being
     silently relabelled `v1` and permanently corrupted. Uses keyset pagination (500 rows/batch) for
     linear performance. A completion tally reports rewrapped / already-on-new-key / unreadable counts
     by name, rather than a bare pass/fail. A row still sealed under a key that an earlier rotation retired (it arrived late) is
     opened with that key and moved to the new one, not counted unreadable.
   - Re-wraps every node data key in `tbl_node_data_key` (see "Node data keys" below) — the only
     thing chat.db needs from a rotation.
   - Re-encrypts every remote-account bearer token (`tbl_remote_account.encrypted_token`, sealed
     directly under the Master DEK by `RemoteAccountService`) under the new DEK. A token write that
     raced the rotation cannot slip past this: `RemoteAccountService` writes tokens in a
     `BEGIN IMMEDIATE` transaction that re-checks the sentinel against the DEK it sealed with, and
     re-seals under the swapped-in DEK if the rotation committed in between.
   - Seals every v2 door and every v2 auto-unlock agent to the new DEK (the quiet rotation above). Deletes the `tbl_agent`
     rows that still carry a v0/v1 wrapped Master DEK: their wrap is keyed by the plaintext API key, which the server never
     stores, so it cannot be re-wrapped; they must be re-issued. Every other agent holds no key material
     (`Agent.CanAutoUnlock` is false) and keeps working unchanged. Deletes v1 OS/server/quick-unlock doors.
   - Re-seals the initiator's key slot with the new DEK (as a v2 door for the same password, naming the new DEK). Since
     2.12 no other key slot is deleted.
   - Persists the chain material `LazySlotRewrapService` needs to walk this rotation later (see below), inside the same
     transaction that marks the rotation `Applied` — only while the node has a v1 door (the bridge).
   - Writes the rotation's own retired link (OLD under NEW) with its publication marker.
   - Updates `tbl_node_identity`: new sentinel + new `dek_epoch`.
   - Marks the rotation state as `APPLIED` inside the same transaction.
5. Swaps the in-memory Master DEK in `SessionService`.
6. Runs a post-rotation compaction (log cleanup, non-fatal if it fails).

Every registered `IDekRotationHook` runs while the session still holds the old DEK — once at
propose (before any event is published) and again immediately before step 4. The Api's hook moves
any chat.db row still sealed directly under the Master DEK onto the node chat key, then re-counts and
requires zero such rows. Hooks are **mandatory**: any failure (vault locked, an I/O error, rows left
over) aborts with `DekRotationPreconditionException` before the transaction opens, with nothing
changed. On the initiator a refusal at propose is a 400 with nothing published; a refusal at
accept (after the COMMIT is public) leaves the commit `Committing` — marking it `Failed` would split
the initiator from peers that already applied it — and the same commit is accepted again, with the
master password, once the cause is gone. A commit that is already `Applied`, `Cancelled` or
`Rejected` is refused by accept. On a peer the rotation also stays `Committing`; it is retried on the
next unlock and, while the node stays unlocked, by a bounded automatic retry (30 s doubling up to
30 min, 10 attempts; reset after a successful apply; exactly one retry outstanding at a time, so
retries never overlap) — never by the immediate post-apply sweep, which would re-dispatch it in a
tight loop. Every apply path (initiator accept, server auto-accept, the mobile/CLI applier) treats
a commit that is already `Applied`, `Cancelled` or `Rejected` as settled, checked under the same
locks as the rewrap: a re-delivered COMMIT is a no-op.

**Temporary or final.** A failure that can pass (the session or the encrypted database closed, SQLite busy, locked, full or an I/O
error, any `IOException`) is a deferral: the commit stays `Committing` and is retried as above. A constraint violation, a damaged
database or an envelope that does not open is recorded as `Failed`. A `Failed` rotation of another node that this node would
apply by itself is tried once more at every unlock (releases before this one recorded temporary failures there too), and one that
a later rotation has overtaken is closed as `Cancelled`. The server's pending-rotation banner lists `Failed` rotations with an
Apply button.

The progress endpoint reports `Completed` only after the accept path has left maintenance mode, run the clean-up and released its
locks, so a caller acting on it is never answered 503 or 409.

**Not carried by a rotation, by design:** `bee_continue` continuation files (`McpResponseManager`,
temp files sealed under the Master DEK). They expire after 24 hours; one written before a rotation
simply answers "could not decrypt — re-run the original tool call" afterwards.

**Why a single transaction?** A partial state where some rows genuinely needing a rewrap end up
split between the old and new DEK is unrecoverable — the sentinel can only verify one DEK. Atomic
commit-or-rollback ensures consistency for those rows; a row that turns out to already be on the new
key (or unreadable under either) no longer forces the whole transaction to roll back, which is what
used to make a single stale/raced row brick the entire rotation permanently.

**3. Cancel** (`POST /api/dek-rotation/cancel/{eventId}`)

Cancels a proposed or committing rotation before the destructive phase completes. Sets state to `Cancelled`.

### `dek_epoch`

A monotonic integer in `tbl_node_identity` (starts at 1, incremented on each rotation). Purpose:

- **Replay shield — partially implemented.** `EventLogger` now writes the node's real
  `tbl_node_identity.dek_epoch` into `ArticleEventPayload`/`MediaEventPayload` (fixed 2026-09-04;
  it used to write the literal `1` on every event regardless of the node's actual epoch). No
  applier acts on the field yet, though — nothing today detects or rejects an event encrypted under
  a different epoch than the receiver's, which is why a peer that receives a post-rotation article
  before it applies the rotation itself still stores a DEK it cannot later unwrap. Treat "applier
  enforcement" as a design intent, not yet a property of the running system.
- **Progress indicator:** the UI shows "Epoch 3 → 4" during rotation.

### Sentinel and `VerifySentinel`

The sentinel is `AES-256-GCM("BeeMemoryBank", masterDEK)` with a **fresh random IV on every `ComputeSentinel` call**. This means:

- `ComputeSentinel(dek) == ComputeSentinel(dek)` is **always false** (different IVs).
- Comparison must use `MasterKeyManager.VerifySentinel(storedSentinel, candidateDek)`, which decrypts the sentinel with the candidate DEK and checks if the plaintext matches "BeeMemoryBank".

During login, the sentinel is used to detect whether the user's key slot is wrapped with a DEK that differs from the current node DEK — triggering lazy slot rewrap.

### Lazy Slot Rewrap

Since 2.12 a rotation re-seals every v2 door on every node, so a lazy rewrap is needed only for a **v1** password or recovery door that
the rotation kept (a straggler, whose owner has not used it since the update), on the initiator as on a peer. When such a door is used
after a rotation, the system detects a sentinel mismatch:

- `LazySlotRewrapService.TryRewrapAsync()` walks `tbl_dek_rotation_state` rows with state `Applied`, sorted by creation time.
- For each rotation, it unwraps the next DEK from the commit event payload using the current candidate DEK.
- After each step, it calls `VerifySentinel(currentSentinel, candidateDek)`. When this returns true, the chain has reached the current DEK.
- The user's key slot is re-written with the current DEK — since 2.12 as a sealed (v2) door, through `SlotDoors` (pending boot door, the row
  only while it still holds the door that was opened, the rewrite), and naming the new DEK. Transparent — no user action required.

**Chain persistence (2026-09-04).** This walk used to read every link out of the
`dek_rotation_commit` event in `tbl_event` — but event-log compaction deletes exactly those rows
(the initiator runs a compaction right after its own rotation), and once the commit row was gone
the walk could never start: the affected user could never unlock that node again, no retry, no
recovery short of restoring a backup. Migration 020 adds `chain_encrypted_new_dek`/`chain_iv` to
`tbl_dek_rotation_state` — a local table that is never synced and that compaction never touches —
and the rewrap writes them in the same statement that marks a rotation `Applied`. The read side
prefers this local copy and falls back to the event log only for a rotation applied before this
migration existed.

### Rotation State Machine

Stored in `tbl_dek_rotation_state`:

| State | Meaning |
|---|---|
| `Proposed` | PROPOSED event received, waiting for COMMIT |
| `Committing` | COMMIT event received, waiting for accept |
| `Applied` | Rotation completed successfully |
| `Cancelled` | Admin cancelled before destructive phase |
| `Failed` | The destructive phase failed for good (see "Temporary or final"); it can be applied again |
| `Rejected` | Peer admin rejected the rotation |

### Audit Trail

Every rotation action is logged to `tbl_audit_log`: propose, accept, cancel, peer-accept, peer-reject, auto-accept. Entries include the commit event ID, initiator user, and pre-rotation snapshot filename.

## An Encrypted Node: the Database Key and the Boot Store

Everything above describes what every node does: bodies, comments and media are encrypted, and titles, paths and tags are plain
columns in a plain SQLite file. The node can go one step further and encrypt the database file itself, page by page
(SQLCipher 4 pages, written by SQLite3MC), so a stolen disk shows no title, path, tag, user name, agent name, audit line or
SQLite schema; `chat.db` is encrypted the same way, under its own key. A node set up since 2.6.2 is encrypted from its first
day. A node set up by an earlier version that is still plain **encrypts itself** since 2.12: right after the next unlock, once
the network has metadata encryption on, the same migration runs in the background (`AutoSealService`, one attempt per unlock,
no button). `bmb vault seal` remains for the command line. Phones encrypt themselves too, right after a create or a join,
and at the next sign-in when that was cut short (see "Phones" in [sealed-database.md](sealed-database.md)); a plain phone
copy left by an older build is set up again, not converted.

### A fourth key: the database key (DBK)

The pages are encrypted under keys derived from a **database key** that is not the master key and not a password:

```
door: password KEK | recovery KEK | OS or server secret | agent key      (the same ways in as always)
    │  AES-256-GCM unwrap
    ▼
Master DEK
    │  AES-256-GCM unwrap of the stored wrapper (boot store, `tbl_boot_db_key`)
    ▼
Database key (DBK): 32 random bytes, one per node, never sent anywhere
    │  HKDF-SHA256, info = "bmb-db-page-v1:" + "vault" | "chat"
    ▼
Page keys → the pages of beememorybank.db and chat.db (SQLCipher raw key, never a passphrase)
```

- **Why a separate key.** A password change, a new user, a recovery key and a DEK rotation only change *doors* and wrappers; the
  DBK stays and **no page is rewritten**. A new DBK (generation + 1) is made only when the database file is rebuilt under a new key
  (the offline re-key).
- **The wrapper** is `AES-256-GCM(key = master DEK, nonce = 12 random bytes, plaintext = DBK)` stored as 48 bytes (ciphertext plus
  tag). Its additional data is `"bmb-dbk-v1:" + node id + ":" + generation + ":" + the master DEK's fingerprint`, with the node id
  in lowercase hyphenated form and the generation as a plain decimal number, so a wrapper cannot be moved to another node, another
  generation or another key. A wrapper that fails any check is "no wrapper", never an error, and every buffer that held a key is
  zeroed afterwards.
- **In memory only while the node is open.** A locked encrypted node holds no master DEK, no DBK, no page key and no metadata key.
  Locking closes the database and clears them.

### Why a second file: the boot store

The key slots, the users and the agents live *inside* the database, but a locked node must read them before it has a key to open
it. So an encrypted node keeps **copies** of the ways in in a small plain SQLite file, `beememorybank.boot.db` (the *boot store*).
The database stays authoritative; the boot store can be rebuilt from it at any time. It holds only allow-listed columns:

- the doors: each key slot's and each auto-unlock agent's wrapped or sealed master key with its iv, salt and Argon2 parameters, its door
  format and (v2) public key, the DEK fingerprint it names, and the agent's key hash. These are exactly as exposed as the same columns were in `tbl_key_slot` and `tbl_agent` (the Argon2id cost that
  protects a slot still stands between a thief and a password). No user name and no agent name is copied;
- the wrapped database key, one wrapper per master key some door can still yield;
- the node's id, display name and public key, and the list of peers (names, addresses, TLS pins, flags);
- what peers sent while the node was locked ([deployment.md](deployment.md#a-locked-node-still-receives-changes)): sealed events,
  ciphertext attachments and position reports. Never an article, title, tag, comment or any content event in the clear.

**How the copies are kept in step.** Every code path that adds, replaces or removes a door follows one order: a door that is
*added* is written to the boot store as *pending* **before** the database commit, a door that is *removed* is deleted from the boot
store **before** the database delete, and after the commit the whole boot store is rewritten from the database. A crash at any
point therefore leaves the node unlockable with the password it had and never with a door that was removed. As a backstop, a
trigger set in the vault (migration `040_sealed_unlock_material.sql`) bumps `unlock_material_version` inside the writing
transaction, and a watcher compares it with the boot store every 10 seconds and rewrites it when it is behind. The sole deliberate
exception to retire-before-delete is `superadmin_doors_set` replacement in `SharedDoorsApplier`: it adds pending replacement
doors before commit, deletes superseded local/removed doors inside the single SQLite transaction, and removes the old boot-store
entries immediately afterward in the post-commit `SlotDoors.RewriteAsync`. Retiring the old doors *before* that commit would risk
leaving a shared node with zero boot doors (un-unlockable) if it crashed mid-swap; this trades a narrow one-restart window in
which a crash before the post-commit rewrite leaves a stale boot-store copy until the next rewrite/watcher cycle reconciles it.
(By contrast, when a node transitions from `shared` to `personal`, `PurgeReplicatedForPersonalAsync` has local slots left and
follows the normal retire-before-delete rule.)

**The password-hint mirror.** One question is asked while the database is closed and cannot wait for an unlock: *what hint did this
person write?* The sign-in page reads a small derived file, `beememorybank.hints.json`, beside the boot store. It is rewritten from
`tbl_user` at every unlock and every close, and after every change to a user, a password or a hint (a deleted user disappears with the
next rewrite). It holds the hints in clear and an HMAC-SHA-256 of each lower-cased user name under a random salt; it does not list
the names. It is not part of a backup, a snapshot or a join archive: a restored database rebuilds it at the first unlock. Anyone who
can read the data folder can read the hints, which is why every hint form says never to put a secret in one.

**Wrappers and DEK rotation.** A door may yield an older master key (a peer that accepted a rotation rewraps each user's slot at that
user's next login). The boot store therefore keeps a wrapper for every master key some door may still yield, and no other. Since 2.12 each
door names its DEK (`dek_fp`), and the rule is exact: the boot store keeps the wrapper of the current DEK and of every DEK a door names;
while any door's DEK is unknown (a v1 door nobody has used since the upgrade) it keeps a wrapper for every DEK the session holds; and with
no DEK in the session (locked, closing) it prunes nothing. A sealed node opens its file before the database, so this is what guarantees that
a straggler's door, whatever older DEK it holds, still opens the node; its wrapper goes as soon as the door is rewrapped. After
a rotation on a node whose doors are all v2 (initiator or peer) there is exactly one wrapper, under the new key, so a node the
rotation left out, which still holds the old key, cannot open a stolen copy of this node's disk. A node that keeps a v1 door keeps the
old wrapper until that door is rewrapped or deleted; that equals the exposure the bridge already has on that disk.

### Auto-unlock and what a stolen disk then gives

Auto-unlock keeps a key next to the data, so with it on the encryption protects against much less. On a **desktop** the secret
is in the Windows or macOS key store (`os-auto-unlock.dat`); on a **server** the owner may switch on *Start unlocked after a
restart*, whose key lives in a file, preferably outside the data folder ([deployment.md](deployment.md#start-unlocked-after-a-restart-servers)).
Both are off by default, both are warned about twice, and neither is ever in a backup. Both write sealed (v2) doors (secret = KEK, no salt).
A v1 slot of either kind seals itself again as a v2 door after the next unlock, as soon as its secret is readable (`IUnlockedDoorUpgrade`, run
by the post-unlock catch-up). The server rewrites its enable record in the same step: while the door changes the record names the slot hash
before and after (`next_slot_sha256`), so a crash leaves the server armed rather than "stale".

### What encryption does not hide

File sizes and counts; the already-encrypted `media/*.enc` and `search-index-segments/`; free-space remnants of the plain files from
before the switch (SSD wear levelling and copy-on-write file systems keep old blocks: encrypt the volume as well); `os-auto-unlock.dat`
or a server key file when switched on; process memory, swap, hibernation files and crash dumps of an *unlocked* node; plain exports and
cold backups the owner made. (Up to 2.6.1 the migration also left an encrypted pre-encryption snapshot that opened with the master password of the
day it was taken; 2.6.2 keeps no such copy, and no restore takes an unencrypted database.) The decision is [ADR 0010](adr/0010-database-closed-until-unlock.md); the design is in [design/step-b-spec.md](design/step-b-spec.md) (sections 2, 3 and 4).

## What is NOT Encrypted (by design)

| Data | Why it's in plaintext |
|---|---|
| title | Navigation and search without unlock |
| tags | Search and filtering |
| treePath | Tree-based navigation |
| timestamps | Sorting, activity feed |
| media file name, content type, size | Attachment lists without unlock (the bytes are encrypted) |
| sync event metadata | Lamport clock, node_id, event_type |
| sync event payload | `tbl_event.payload` is plaintext JSON until metadata encryption is switched on — see below |

The table is the state of a node that has not been encrypted. On a node the owner encrypted ([above](#an-encrypted-node-the-database-key-and-the-boot-store)) none of these columns is readable from the database file; what stays in the clear is the allow-listed content of the boot store.

**Comments are encrypted**, and are deliberately not in the table above. `CommentService.CreateAsync`
encrypts every comment with the parent article's DEK and stores it as `tbl_comment.ciphertext` with
`encrypted = 1` (the legacy `text` column is left empty). Reading one costs exactly what reading the
article costs: an unwrapped master DEK.

**Until metadata encryption is switched on, the event log is plaintext, and it carries the same metadata the tables
do** (after the switch, see [Metadata encryption](#metadata-encryption-sync-protocol-4) below). `tbl_event.payload`
is a plain JSON string — nothing wraps it — so every metadata field a synced entity has travels in
the clear next to the ciphertext it describes. `article_create` / `article_update` payloads carry
`title`, `tree_path` and `concept_tags` (`ArticleEventPayload`); folder events carry the folder path
and name; `media_create` carries the file name and content type; concept-tag events carry the tag
names. Only bodies travel encrypted — as a `ciphertext_sha256` reference to a blob, or inline base64
on pre-protocol-2 events — and a comment event carries the comment's ciphertext, never its text.
Signing (Ed25519) protects the payload's integrity, not its confidentiality.

**Trade-off:** A leaked SQLite file reveals topics and structure, but NOT article texts. A leaked
event log on its own reveals the same, and so does a whitelisted peer that never does anything but
pull: the event stream alone is enough to reconstruct the whole tree, every title and every tag —
until metadata encryption is switched on.

## Metadata Encryption (sync protocol 4)

Off until the owner switches it on, once, for the whole network (operator guide:
[sync.md](sync.md#switching-metadata-encryption-on)). From then on:

- **What it covers.** Every content event (article, comment, folder, media, concept tag, hard delete) travels between
  nodes, and is stored in every event log, as a `sealed` event: title, tree path, tags, folder names, file names,
  content types and the shape of the tree are inside it. Bodies were already encrypted and still travel as blobs; the
  envelope lists their hashes so that a relay can fetch and ship them without opening anything. Blind copies (the
  Docker blind node, phones, desktop blind copies) store content only sealed or inside an encrypted baseline.
- **What stays readable.** The outer event (event id, node id, Lamport time, type `sealed`, protocol version 4,
  creation time, signature), the envelope's key id, nonce and blob hashes, and the payloads of control events:
  whitelist changes (including device display names), DEK rotation, recovery material, state anchors, checkpoints,
  network restore, the metadata key records and the activation itself. The exact list is
  `docs/design/protocol4-clear-fields.golden.txt`; a test fails when a field joins it, so that every addition is a
  decision. Sizes and timing of events stay visible.
- **What it does not cover.** A full node's own database still holds titles, paths and tags in its tables in clear: it
  shows and searches them. So does every backup or snapshot of a full node, and any blind copy made before the switch
  until it has taken its first encrypted baseline (see "retiring plaintext copies" in the operator guide).

### The metadata key (MEK)

- A random 32-byte key with a random 16-byte key id (32 lowercase hex) and a generation. Stored in
  `tbl_metadata_key` (migration 037) wrapped with AES-256-GCM under the master DEK, additional data
  `bmb-mek-v1:{keyId}:{generation}:{dekFingerprint}`, and replicated by the `metadata_key_set` control event. Rows are
  never rewritten: a node opens a row with any DEK its session holds (the current one or a retired one).
- Generation 1 is created by the superadmin who switches encryption on. Every DEK rotation creates generation g+1 on
  the rotation's initiator, wrapped under the new DEK; peers create nothing. A node the rotation left out (it got no
  envelope, ADR 0006) holds only the old DEK, cannot open generation g+1, and so cannot read metadata written after the
  rotation.
- Generation g+1 is created **inside the transaction that swaps the DEK**, together with a durable marker; the
  `metadata_key_set` event is appended and the marker deleted in one more transaction right after. Until that holds
  (it is retried every minute and at every unlock, also after a crash) the rotation stays "completing" and the
  initiator writes no sealed metadata at all: sealing with generation g would let the node the rotation left out read
  what is written now.
- Unwrapped MEKs live only in memory (`MetadataKeyRing`), opened on first use and wiped when the vault locks. A node
  seals with the highest generation it can open (ties: the ordinally greatest key id). It refuses to write content at
  all when it can open none: a write that cannot be sealed is never written in clear.
- The re-key (`bmb rekey`) drops every MEK with the old DEK and, on an activated vault, starts again with a new
  generation 1 under the new DEK.

### The envelope

```
{"v":1,"k":"<key id>","n":"<12-byte nonce, base64>","b":["<blob hash>", ...],"c":"<ciphertext || tag, base64>"}
```

The plaintext is `{"t":<inner type>,"a":<article id or null>,"p":<the protocol-3 payload>}`, zero-padded to a
multiple of 64 bytes. The cipher is AES-256-GCM with the event key `HKDF-SHA256(MEK, salt empty,
info "bmb-meta-event-v1")`, a fresh random nonce per event, and additional data that binds the envelope to its outer
event: `BMB-META-ENV-V1\0`, then event id, node id, Lamport time, type, creation time, protocol version, envelope
version, key id and every blob hash (integers little-endian, strings length-prefixed). The outer event is signed with
Ed25519 as before, so a relay checks the signature without any key. Changing the ciphertext, tag, nonce, key id, a
blob hash, an outer field or the padding makes the event refused at receipt or quarantined in the drain; it is never
applied and never read as protocol 3.

**What metadata encryption (2.6.0) changes about this table.** Everything above stays true for the
full node's **own database** — titles, paths, tags and the plaintext payload in `tbl_event` are still
stored unencrypted there, until the owner runs "Encrypt this node" (the same release): that
page-encrypts the database file itself and seals the metadata on the disk with everything else, so
this table then describes what a running, unlocked node serves — not what a closed node's disk shows
([sealed-database.md](sealed-database.md)). What the metadata-encryption switch removes is
the *spread*: once activated, the copy of that metadata that leaves the node is sealed. Sync events
carry it encrypted (the `sealed` envelope, see
[sync.md](sync.md#metadata-encryption-protocol-4)), blind copies store no structure at all, and the
packages nodes serve to each other carry an encrypted baseline instead of plain tables. A stolen
blind disk, a relaying peer, or a TLS-terminating proxy in front of the sync endpoint then learns
sizes, times and node ids — not titles. The residual (what still *is* visible there) is listed
honestly in ADR 0009 and in sync.md; and copies made **before** activation or encryption are not
retrofitted.

## Media Encryption (Images)

Images follow the same envelope encryption pattern as article bodies — each image gets its own random DEK.

### Storage Layout

```
{dataPath}/
  beememorybank.db         ← metadata (tbl_media: IV, encrypted_dek, dek_iv)
  media/
    {guid}.enc             ← AES-256-GCM ciphertext (includes 16-byte auth tag)
```

### Database Schema (`tbl_media`)

```sql
id              TEXT PRIMARY KEY    -- GUID
article_id      TEXT                -- FK → tbl_article (nullable: upload before save)
file_name       TEXT                -- original filename (sanitized)
content_type    TEXT                -- MIME type (allowlist: png, jpeg, gif, webp, svg+xml)
file_size       INTEGER             -- original plaintext size (max 5 MB)
encrypted_dek   BLOB                -- AES-256-GCM(media_dek, master_dek)
dek_iv          BLOB                -- 12 bytes (nonce for DEK wrapping)
iv              BLOB                -- 12 bytes (nonce for content encryption)
status          TEXT                -- 'A' (active) or 'D' (soft-deleted)
```

### Encryption Flow

1. `mediaDek = SecureRandom(32)` — unique 32-byte random key per image
2. `(ciphertext, iv) = AES-256-GCM(plaintext, mediaDek)` — encrypt image bytes
3. `(encryptedDek, dekIv) = AES-256-GCM(mediaDek, masterDek)` — wrap DEK
4. Write `ciphertext` to `media/{guid}.enc` on disk
5. Store `iv`, `encryptedDek`, `dekIv` in `tbl_media`
6. `Array.Clear(mediaDek)` — zero out key material

### Decryption Flow (on-the-fly, per request)

1. Load metadata from `tbl_media`
2. Read `media/{guid}.enc` from disk
3. `mediaDek = AES-256-GCM.Unwrap(encryptedDek, dekIv, masterDek)`
4. `plaintext = AES-256-GCM.Decrypt(ciphertext, iv, mediaDek)`
5. Return with `Content-Type` and `Cache-Control: private, max-age=31536000, immutable`

### Markdown Integration

In article markdown, images are stored as `![alt](/api/media/{guid})`. The Web UI proxy rewrites these URLs to `/api-proxy/media/{guid}` for browser access. MCP/CLI clients use the `/api/media/{guid}` URL directly.

### Sync

Media sync events carry Base64-encoded ciphertext in the JSON payload. A 5 MB image produces ~6.7 MB of Base64 data. This is acceptable for a knowledge base but not designed for photo albums.

### Cleanup

- **Soft-deleted media** (article cascade delete): purged after 30 days by CleanupService
- **Orphaned media** (uploaded but never linked to an article): purged after 24 hours

## Full-Text Content Search (Streaming Decryption)

When the session is unlocked and a user opts into content search, SearchService decrypts article bodies to search plaintext. The active-body set is scanned with a **single, streaming read** over one long-lived SQLite connection rather than windowed batches:

1. A single producer iterates `StreamActiveAsync()` — an unbuffered `DbDataReader` over the whole active-body set on one connection. SQLite in WAL mode pins a consistent snapshot for the life of that one statement/connection, so concurrent creates/soft-deletes on other connections can't shift a row out of the read (the failure mode the former `LIMIT`/`OFFSET` batches over fresh connections had).
2. Rows are pushed onto a bounded `Channel<EncryptedArticleBody>` (backpressure so the full ciphertext set is never materialized in memory ahead of decryption).
3. `ProcessorCount - 1` (min 1) worker tasks pull from the channel and do, per item: unwrap article DEK → decrypt → skip protected bodies → substring match. A per-item try/catch isolates corrupt/incompatible bodies — one bad body can't break the scan.
4. The master DEK is obtained once before the producer/workers start and cleared in `finally` after `Task.WhenAll(workers)` so it's wiped exactly once, only after every worker is done with it.

This keeps memory usage proportional to the channel capacity, not total article count.

## Cryptographic Files (BeeMemoryBank.Crypto)

| File | LOC | Purpose |
|---|---|---|
| `AesGcmHelper.cs` | ~50 | Encrypt/Decrypt with AES-256-GCM (12B nonce, 16B tag) |
| `DoorBox.cs` | ~220 | Sealed doors (format v2, 2.12): KEK → X25519 key pair, Seal/TryOpen of the 93-byte box ([ADR 0012](adr/0012-sealed-doors.md)) |
| `MasterKeyManager.cs` | ~40 | Generate (32B random), Wrap/Unwrap Master DEK |
| `DekManager.cs` | ~30 | Wrap/Unwrap per-article/media DEK |
| `KeyDerivation.cs` | ~35 | Argon2id: password + salt → 32B KEK |
| `ArticleEncryptor.cs` | ~50 | High-level: encrypt body + wrap DEK |
| `MediaEncryptor.cs` | ~15 | Thin wrapper over AesGcmHelper for image encryption |
| `Ed25519Signer.cs` | ~40 | Generate keypair, Sign, Verify (BouncyCastle) |
| `AgentKeyHelper.cs` | ~50 | API key generation (`bee_` + hex), hash, DEK encrypt/decrypt |
| `SecureRandom.cs` | ~15 | CSPRNG wrapper |
| `CryptoConstants.cs` | ~20 | Key sizes, default Argon2id parameters |
