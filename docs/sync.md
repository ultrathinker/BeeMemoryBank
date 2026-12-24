# Multi-Node Synchronization

## Overview

Synchronization allows you to have a copy of the knowledge base on multiple devices (VPS, laptop, desktop). Each device is a full-fledged node with a complete data replica. Changes on any node automatically appear on the others.

**Why not just git / Dropbox?** Articles are encrypted, the event log is signed with Ed25519, and conflicts are resolved automatically. Standard file synchronization tools cannot handle atomic operations and conflict resolution.

**Model:** Event Sourcing. Every operation (creating/editing/deleting an article, adding a node, commenting) is recorded as an event in a linear log. Nodes exchange events over HTTP.

## Trust Model

Worth reading before you invite a second node. The security-policy version of the same facts is in
[SECURITY.md](../SECURITY.md#trust-model).

**A node joins by presenting the master password.** `POST /api/join` tries it against every
password-bearing key slot on the bootstrap node and, when one opens that belongs to an active
superadmin (or to a legacy pre-user-table `password` slot), hands back the wrapped Master DEK and a
copy of the whitelist. There is no invite token and no approval step — the password is the whole
gate.

Since 2.12 the join also says **whose device it is** (ownership). An optional `login` names the person
whose password is being entered, so that person's slot is tried first and the new row is attributed to
them; `ownership` (`shared` / `personal`) rides along. Without a `login`, every slot is tried, and if
several open (two superadmins sharing a password) or only a legacy slot opens, the person is left empty
and the row is marked for review rather than guessed. `personal` without an owner person id resolves to
`unknown` + review. The host's own ownership travels back in the answer (`JoinResponse.RemoteNode`). A
node may not change its own ownership afterwards. See "Node-Local Entities" and the Devices page.

**A node that joins with the master password is a superadmin** (a deliberate decision).
`JoinEndpoints` creates the entry with `is_superadmin = 1`, and every join flow (web, CLI, phone)
records the node it joined through the same way — one rule, `JoinAuthority`. `EventApplier` checks
the flag before applying `whitelist_add`, `whitelist_revoke`, `whitelist_update`, `hard_delete`,
`restore_network` and `master_password_changed`; an event of one of those types signed by a peer
without the flag is rejected with `UnauthorizedAccessException`. Article/folder/comment events are
never gated on it. A blind node (NodeId with the blind mark) is never a superadmin and cannot use
`/api/join` at all.

Only a node whose `is_superadmin` bit is set on the *receiving* node's own whitelist row can:

- **Revoke another peer** — `ApplyWhitelistRevokeAsync` flips the target's row to `Status = "R"` on
  every node that receives and accepts the event, and purges cached sync bearer tokens (`SyncTokenStore`),
  local channel rows (`tbl_peer_channel`), contact/reachability state (`PeerContactLog`, `PeerReachability`),
  and queued relay inbox events/reports authored by that peer (`RelayInbox`, including on sealed nodes when a
  superadmin-signed `whitelist_revoke` arrives). A node ignores a revoke aimed at itself, so the
  revoked peer keeps its own data; it just stops being accepted anywhere else. Who is a peer, and what
  each node holds about it, no longer depends on the order the whitelist events arrive in. Each row
  has six concerns, each with the version of the newest event that wrote it (migrations 045 and 047):
  membership (a `whitelist_add` makes it active, a `whitelist_revoke` revoked), `is_superadmin`,
  `display_name`, `api_address`, the TLS trust (`tls_spki` with `tls_trust`), and device ownership
  (`ownership` + `owner_person_id` + `owner_label`). Each concern is
  last-writer-wins by (Lamport time, node) on its own. An add writes all six (omitting `ownership` when it is
  still `unknown`), a revoke membership only, an update the fields it names (`WhitelistEventConcerns`). Self-authored
  ownership changes are refused by both `EventLogger` and `EventApplier`. On upgrade to 2.12.0, blind rows
  default to `shared` without review and existing active full-node rows start as `unknown` with `needs_review = 1`
  until reviewed or repaired from replayed events (`WhitelistOwnershipRepair`). So a revoke is never undone by an update,
  whatever the update's version: an update made by a node that had not seen the revoke yet cannot write
  membership. A re-add newer than the revoke still wins. Two updates of different fields that crossed
  (a demotion and a rename) both stand on every node; before, a node that got the newer one first
  dropped the older, and kept a demoted peer as a superadmin. A revoke that finds no row (it came before
  the add, as when a new node pulls the history from several peers) leaves a revoked row at its version,
  a tombstone; its fields have no version until an event names them. An update applies to a revoked row
  as to an active one: its fields wait there, judged field by field, for a re-add. An update that finds
  no row is applied after the event that writes the row. A tombstone is a revoked row like any other: nothing
  that lists, dials or counts peers reads revoked rows, and a revoked row has no authority whatever its
  `is_superadmin` says. Events signed by a node known only from such a revoke (no add has named its key)
  wait, as from a node never heard of. A local write stamps the concerns its own event carries, so a
  rename made here does not hide a demotion that crossed it.
  Two exceptions, both decided by the events alone, never by the order they arrive in. A row revoked
  before versioning refuses every remote add. And a field whose writer this node cannot name is
  *undated* (`undated_fields`, a bit per field; its version stays the real one, so an update is compared
  with it exactly as before, ties included). That covers a value a join from a 2.7.5 host, the host's own
  row on a joiner, a restore (an unconfirmed row too), a blind package, a backup or an older build wrote,
  and every field of a row from before migration 045 until the repair dates it. An update newer than its
  version changes it and dates it. A re-add changes it too: an add newer than a revoke of the peer that
  is itself newer than the value (newer than its version; for a value at version 0, newer than this
  node's last join or restore), whether that revoke is in the log or is the one the row stands revoked
  at. Any other add does not: what the source said cannot be dated against an add delivered late from an
  old log, as an older build never let an add change an active row, and a revoke and re-add long before
  the value was written are history it already reflects. The adds of the log are run again when a revoke
  or a dating update arrives (also when it arrives again after a crash), so the result does not depend on
  which came first. An add still dates membership. A node raising its own `is_superadmin` is refused
  whatever its row says.
  At its first start a node of this version runs its log through these rules once (`WhitelistOrderRepair`)
  and logs every row it changes. Before that, a concern of an active row written by an older build (all
  five at the row's one version, the fields undated) is dated where the log shows which event wrote its
  value: a field the event that gave the row its version wrote takes that version, and otherwise the
  concern takes the version of the event that wrote it. A revoke or a demotion that a crossing update made an older build drop then
  applies. This needs four things: the event that gave the row its version is in the log and did not
  write that concern; the row is younger than the last compaction, join and restore of this node (so
  the log holds its whole history); the dropped event arrived after a newer event the log holds; and
  the value is one that raises trust (active, superadmin) or a plain field. The repair never adds or
  promotes. A row whose history the log does not hold keeps its version, and a revoke or demotion held
  back that way is logged as a warning, for an admin to decide.
- **Hard-delete an article or folder everywhere** — `hard_delete` routes to
  `HardDeleteService.ApplyRemoteAsync`, which physically purges the rows and deletes the `.enc`
  media files. It is not a tombstone and there is nothing to restore from afterwards.
- **Restore the whole network from its own snapshot** — see "Network-Wide Snapshot Restore" below.
  Peers with `auto_accept_restore` apply it unattended.

For a while joins were recorded content-only (`is_superadmin = 0`). That protected nothing: the
master password already hands over the DEK, and a node that knows it can do everything a
superadmin can on its own copy. What it did do was split the mesh — such a node applied its own
hard delete or password-change notice locally while every peer refused the event, and nothing ever
reconciled the two. The flag can still be cleared (or set) deliberately:
`PUT /api/whitelist/{nodeId}/superadmin` changes `is_superadmin`, and the new value rides in a
`whitelist_update` event. Because each node decides
from *its own* whitelist row, a promotion or a demotion only binds the nodes the event actually
reaches — and a peer running a build from before this field existed deserialises the payload
without it and leaves the row exactly as it was. The affected node is also not informed of a
change made about it elsewhere (it holds no whitelist row for itself), so a node that thinks it
became a superadmin, or that lost the role, may go on emitting cluster-state events that every
other node quietly rejects. See "Initial Join: Snapshot-Based Bootstrap" below for the one place a
node's authority *is* inferred rather than announced: the immediate node a joiner dials into.

**One further consequence for the event log itself:** until metadata encryption is switched on, payloads are
plaintext JSON. A peer that only ever authenticates and pulls still learns every article title, tree path and tag name
in the vault, even though bodies stay encrypted — see [encryption.md](encryption.md#what-is-not-encrypted-by-design).
After the switch, content events travel sealed (a blind copy and anyone who only relays them learn none of it), while
control events (whitelist, rotations, recovery material, anchors, checkpoints, restores, the metadata keys and the
activation) stay readable; a full node still holds every title in its own tables. See
[Metadata Encryption (Protocol 4)](#metadata-encryption-protocol-4).

## How It Works in Practice

```
User creates an article on VPS (node-a.example.com)
    │
    ▼ ArticleService.CreateAsync() → EventLogger.LogArticleCreateAsync()
    │
    ▼ Event written to tbl_event (sequence=1042, lamport_ts=2089, actor_type="web")
    │
    ▼ EventLogger calls SyncTrigger.Signal() → immediate sync triggered
    │
    ▼ SyncScheduler wakes up (was awaiting signal or 60s timeout)
    │
Node B (node-b.example.com) receives push within seconds
    │
    ▼ SyncClient: GET /api/sync/events?afterSequence=1041 → receives event
    │
    ▼ EventApplier.ApplyArticleCreateAsync() → article appears in Node B's database
    │
    ▼ SyncPosition updated: VPS → last_sequence=1042
    │
    ▼ SyncPushPosition updated: NodeB → last_pushed_seq=1042
```

## Synchronization Protocol (4 Steps)

### Step 1: Authentication (Ed25519 challenge-response)

```
NodeB → NodeA: POST /api/sync/challenge
NodeA → NodeB: { challenge: "random_32_bytes_base64", serverNodeId: "..." }

NodeB: signature = Ed25519.Sign(privateKey, challenge_bytes)  // signs a V2 payload bound to serverNodeId

NodeB → NodeA: POST /api/sync/authenticate { nodeId, challenge, signature }
NodeA: verify signature vs whitelist[nodeId].publicKey
NodeA → NodeB: { token: "bearer_token_base64" }  (TTL 1 hour)
```

**A caller that re-keyed (2.12).** A node that gave itself a new identity key ([ADR 0013](adr/0013-identity-rekey.md)) signs
with the new key and sends its key transition chain (`KeyChain`, newest 16 links) with `authenticate`. A node that has not
applied the `node_key_rotated` event yet lets it in when the chain leads, through links both keys signed, from the key on
record to the key that signed; nothing on the whitelist row changes until the event arrives (the caller pushes it next). A
node in an open identity conflict is let in by the key on record only. `/api/sync/identity` returns the same chain, so a
caller that pinned an older key of the peer follows it (`PeerKey.Follow`).

**Why challenge-response instead of a simple API key?** The private key is never transmitted over the network. Even if someone intercepts the challenge and signature, they are single-use (TTL 60 seconds).

**The challenge is bound to who it was fetched from (2026-09-04, breaking).** A signed response used
to be redeemable against whichever node the audience field named — and that field came from the
*responding* peer's own self-reported node identity, not from anything the caller pinned in advance.
A hostile node could declare itself to be node C, relay a challenge fetched live from the real C, and
present the resulting signature there as if it came from the victim. The audience is now taken from
`tbl_whitelist` (pinned out-of-band when the peer was added) instead of the peer's own claim, and the
client signs and the server verifies only the audience-bound (`V2`) challenge format — the older,
unbound format is gone from both sides. **Every node in the mesh, including the Android app, must run
this build or newer to keep syncing with the rest of the network.**

**"This device was disconnected" (2.12).** A revoked whitelist row is refused like any other: `401`. When the caller's signature
verifies under the revoked row's key - so only the device itself is told - the 401 carries a body
`{ "refusal": "device_revoked", "proofB64": ... }`: the node's Ed25519 signature, with its own identity key, of
`"BMB-DEVICE-REVOKED-V1\0" || serverNodeId || callerNodeId || challenge` (`DeviceRevokedProof`). The caller believes it only when the
signature verifies under the key its whitelist row holds for that node and is bound to its own id and the challenge it just signed
(`PeerAuthenticator`, given the key by `SyncClient`), so neither a relaying peer nor a man in the middle of a plain-HTTP LAN call can make
a device believe it was disconnected; it then throws `ThisDeviceRevokedException` (a 401 `HttpRequestException`, so every caller that only
knows "refused" keeps working). A wrong signature, an unknown node, an older caller or a node that cannot sign now (its vault is locked)
gets the plain 401 with no body, as before. The sync loop (`SyncScheduler`, every node and the Android app's background service) says it
once per episode and asks that peer again only every `ClosedRetry` (an hour); the contact log and the status pages show
*"an administrator disconnected this device from the bank: what is already on it stays readable here, it no longer receives changes"*.
The phone apps show the same sentence, in English and Russian, on their sync screens instead of a sync error; the iPhone's own loop asks
again only every hour, a round the person starts always runs, and any session that goes through ends the state (the device was added back).

### Step 2: Pull (receiving events)

```
NodeB → NodeA: GET /api/sync/events?afterSequence=N
               Authorization: Bearer <token>

NodeA → NodeB: [
  { sequenceNum: N+1, eventId: "guid", nodeId: "node-a-id", lamportTs: 2089,
    eventType: "article_create", payload: "{...}", signature: "base64" },
  ...
]  (up to 1000 events per request)
```

**The actor fields never leave the node (2.5.2).** The example above has no `actorType`/`actorName`/`viaAgentName`/`entityId` on purpose: those are local metadata, and everything a node serves or pushes goes through `SyncWire.Strip`, which nulls them so the keys are absent from the JSON entirely. None of the four is covered by the event signature, so nothing on the wire needed them: a receiver stamps the actor fields from its own whitelist row and derives the entity id from the signed fields (see `EventEntityId`). Older peers read the missing keys as null, so 2.5.2 nodes keep syncing with 2.0.x–2.5.1 in both directions.

### Step 3: Applying Events

For each received event:
1. `Ed25519.Verify(publicKey, BuildPayload(event), signature)` — verify signature
2. Check: has `eventId` already been applied? → skip (idempotency)
3. `LamportClock.Update(event.lamportTs)` — update logical clock
4. `EventApplier` applies by type: article_create → INSERT, article_update → conflict check + UPDATE, ...
5. Event is saved to `tbl_event` (for further propagation to other nodes)

**When a received page reaches the disk.** A node does not wait for the disk after each event of a page (a pull, a
pushed batch, an upload of blobs, a blind phone's pull): the commits of content events are made with
`synchronous=NORMAL` and put on disk together by one full commit, before the cursor is written and before the sender is
answered (`ReceiveBatch`). A process that is killed loses nothing. A power cut may lose the newest commits of the page,
never an older one while a newer one stays, so an event that is recorded is applied, the cursor is not ahead of the
events, and the next sync brings what was lost; re-applying the one event the cut fell into adds nothing twice.
Control events, permanent deletions and every write made on this node are on disk at once, as before. While a page is
applied, a local write that has started goes first (the page waits for it, at most 250 ms).
On macOS and iOS "on disk" means here what it means for any other commit of the node: `fsync`, without flushing the
drive's cache.

### Step 4: Push (sending local events)

```
NodeB → NodeA: POST /api/sync/events
               Authorization: Bearer <token>
               Body: [ { eventId, nodeId, lamportTs, eventType, payload, signature }, ... ]
               (batch up to 500)
```

**Node ID filter:** Push only sends events originating from the local node (`WHERE node_id = localNodeId`). Events received from remote nodes are not echoed back — the remote already has them. This reduces wasted traffic.

**Push position tracking:** After a successful push, `tbl_sync_push_position` is updated with the last pushed sequence number. This enables the delivery status UI to show per-node sync progress.

**What became of each event.** The answer counts `applied`, `dropped` and `skipped` as before and adds an optional `outcomes` list,
one `{ eventId, outcome }` per pushed event: `applied` (taken: applied, already here or deliberately ignored), `held` (stored, applied
once the receiver can), `later` (not taken yet, send it again) and `rejected` (the receiver has used up its retries, keeps it in its
quarantine and will not take it from a push). The sender moves its position over everything but `later` and stops at the first `later`,
so one event that can never be applied does not hold the ones behind it, and one that only has to wait is not passed over. Without the
list (an older receiver) the sender keeps the old rule: it stops at the first batch with a `skipped` event. An older sender ignores the
list; for it a rejected event is counted as `dropped` inside the accepted part of the batch.

**What is owed to a peer (2.6.4).** A push carries everything but the events the peer wrote itself, so the delivery status counts the same rows (`unsyncedCount`, `IEventLogRepository.CountEventsToRelayAfterAsync`), not every event after the peer's position. When the push finds nothing left to send, the log after the peer's position can only be its own events; the position then moves to the head of the log that was read before the push (`ISyncPushPositionRepository.AdvanceCursorAsync`, only for a peer that already has a row, never after a stalled send) and `pushed_at`, which is "last delivery", is left as it was. Before this, such a peer showed "N changes not delivered" for ever and the stuck position looked like a gap to the compaction of the log.

### When an event cannot be applied

A failure is one of two kinds (`SyncFailureClassifier`). **Now** (quarantined after five attempts): the event is the same at the next
try - a bad signature, a payload that cannot be read, a UNIQUE or FOREIGN KEY failure. **Later** (retried for six hours before it is
given up on): the reason passes by itself - the database is busy or locked, the disk is full or fails (SQLite's busy, locked, full and
I/O error codes and an `IOException`, anywhere in the chain of causes), or the author of a superadmin-only event is not yet marked
as one here.

**Asking for one event again.** `GET /api/sync/events/{eventId}` gives one event of the log to an authenticated peer, with the same
filtering as the page of the log (a blind node gets no clear content after the metadata switch); `404 EVENT_NOT_HERE` means the peer
does not have it any more, or may not give it to this requester. The owner reaches it through **Try again** on the Devices page
(`POST /api/sync/quarantine/{eventId}/retry`, superadmin, not an agent): the node asks the device that wrote the event, then the other
peers, applies what it gets and takes it off the list; otherwise it says why (no device has it any more, none could be reached, it
failed again) and keeps it listed. Phones have no such page.

## Direct Sync on the LAN (channels)

Since 2.8.0 (ADR 0011, [design/lan-peer-sync.md](design/lan-peer-sync.md)) a desktop node answers its paired
devices directly on its LAN port (5311 by default, a setting; `BMB_LAN_PORT` overrides it), on trusted networks only (Windows:
Private and domain networks; a Mac: the networks the person trusted, the one a device was paired on included), and only the
peer sync routes: never the web UI. "Devices on my network" stays a separate switch for the web page.

A peer is reached over a list of **channels**, tried in order: the one that worked last, then its LAN addresses of a network this
computer is on (all at once, 2 s each), then its internet addresses, then an explicit LAN address of another network. The
sources: the replicated `api_address`, what the peer announces about itself in a signed `node_endpoints` event, what mDNS
shows on this network, and addresses typed for it on this node (Admin > Devices, the device page, "Ways to reach it"). Every request of
a session carries the TLS anchor of the peer it is for (its pinned leaf key, its local CA's key), so an address is accepted only
as that peer.

`node_endpoints` is a clear control event a node publishes about itself: at most eight https endpoints of trusted networks and its
TLS anchors. It reaches only nodes that advertise the capability `peer-endpoints-v1`: a 2.7.5 node is never served one on a pull
and never sent one on a push (the cursor moves over it), so a locked, encrypted 2.7.5 node cannot stall on a type it does not
know. Announcements therefore spread only through updated nodes; mDNS and typed addresses cover the LAN meanwhile.

`node_state` (release 2.12.0) is a clear control event a node publishes about itself (`author == subject`, any active peer —
including blind nodes when `dek_fp` is empty): app version, platform, runtime kind (`server`, `container`, `desktop`, `mobile`,
`blind`), identity key fingerprint, optional DEK fingerprint (for unlocked full nodes), attention flags, and extensible metadata.
`EventApplier` materialises the newest `(lamport_ts, event_id)` per node into `tbl_node_state` (`SnapshotTables.Replicated`);
`CompactionService` deletes superseded `node_state` events while retaining the latest per `node_id`. `NodeStateAnnouncer`
emits updates on change (and immediately on `VaultGate` open for locked sealed nodes). Unlike `node_endpoints`, `node_state`
is not withheld from peers that do not advertise `node-state-v1` so older relay nodes pass it through intact.
Its metadata carries `v1_doors` (how many v1 doors the node has) and `dek_bridge` (`1` while it keeps chain material of a rotation)
on full nodes (`DekBridgeNodeStateContributor`); the removal of a superadmin reads them at its close. `identity_rekey` says why the node
cannot give itself a new identity key when a removal asks (`external`: its seed is kept outside the database; or the code of its last
refusal: `devices`, `busy`, `events`; `IdentityRekeyNodeStateContributor`). The shared-doors contributor adds the attention flag
`shared_doors_apply_stuck` while a received list still waits after its automatic retries were spent.

**The removal of a superadmin (2.12.0, ADR 0014)** adds three superadmin-only control events. `person_removed` (person id, outcome
`deleted` | `demoted`, time; no names, no folders) is a tombstone kept for ever in `tbl_removed_person` (`SnapshotTables.Replicated`
and `.Monotonic`: a network restore merges it, never drops it); every full node enforces it on apply, after a restore, at start and at
the first sync after a join: the person's account is locked out, then deleted, or demoted where this node stored that demotion.
`offboarding_state` (process id, person id, accounts and driving node, target kind, step, times, outcome) is the process as the other
nodes see it: newest Lamport wins, accepted from the driving node (or from another node once that driver is revoked here — a
take-over), never over a process this node drives itself; a blind node ignores both.
`node_rekey_request` (process id, the reason `offboarding:<process id>`, the asked full nodes; ids only) is step S1 asking the shared
full nodes for a new identity key: superadmin-only, accepted only from the node that drives that process; an asked node re-keys itself
once for that process from the removal's background pass (never inside an apply), and a blind node only stores and relays it.

The status of a peer says how it is reached: directly on this network, over the internet, it calls this node, reachable through
another device (another peer saw it recently), not on this network, needs an update (a desktop of an older version on this
network), not answering, or silent for days (an alarm).

## Push-on-Save (SyncTrigger)

By default, SyncScheduler polls every 60 seconds. With push-on-save, saves trigger immediate synchronization:

```
EventLogger.AppendEventAsync()
    │
    ▼ SyncTrigger.Signal()  — sets flag + releases SemaphoreSlim
    │
    ▼ SyncScheduler.WaitAsync() returns immediately (was blocked on semaphore)
    │
    ▼ SyncAllAsync() runs — syncs with all public nodes
```

**Debounce:** 100 events per second → 100 Signal() calls → but `Interlocked.Exchange` ensures only one `SemaphoreSlim.Release()`. One sync cycle processes all accumulated events.

**Concurrent guard:** `SemaphoreSlim(1,1)` in SyncScheduler prevents timer-triggered and signal-triggered syncs from running simultaneously.

**Fallback:** If no signal arrives, SyncScheduler wakes up after the 60-second timeout and syncs normally.

## Event Relay (Gossip)

When a node pushes events to a sync partner, it now pushes **all known events**, not only those originating from itself. This ensures faster propagation across multi-node topologies where not every node has a direct connection to every other node.

Implementation: `SyncClient` uses `GetAllEventSequenceNumbers()` instead of filtering by local `node_id`. Events that originated from a third node are relayed onward, effectively implementing a gossip protocol. This eliminates the need for full mesh connectivity — a chain of nodes will eventually converge.

## Invisible Mode

A node can enable Invisible Mode to hide itself from sync partners. When invisible, the node rejects every incoming sync call (503) and its own sync loop makes none, so its partners see it as not answering.

Since 2.6.2 the switch is in **Admin > Invisible Mode** (superadmin only), no longer in the sync status of the header; while it is on, the sync icon of the header carries a badge and the status says so with a link to that page. `GET`/`POST /api/sync/invisible` are unchanged.

Controlled by `InvisibleModeService` (`libs/BeeMemoryBank.Core/Services/InvisibleModeService.cs`). Use cases include:
- **Maintenance:** operate without triggering sync alerts on partner nodes
- **Private operation:** read updates without revealing presence
- **Temporary disconnection:** step away from the sync mesh without alerting partners

The invisible node behaves normally from its own perspective — it receives events, applies them, and can push its own events when it chooses to become visible again.

## Lightweight Ping Endpoint

```
GET /api/sync/ping?afterSequence=<long>

204 No Content           — no new events (fast path, ~200 bytes roundtrip)
200 { "count": 3 }       — 3 new events exist → client should run full sync
```

No authentication required (does not expose content, only presence). Used by mobile clients to avoid full sync overhead on every poll.

## Delivery Status Endpoint

```
GET /api/sync/delivery-status
Authorization: via InternalKeyValidator (BMB_INTERNAL_KEY)

{
  "localNodeId": "guid",
  "nodes": [
    {
      "nodeId": "guid",
      "displayName": "VPS-1",
      "nodeType": "public",          // public (has apiAddress) | private (no apiAddress)
      "lastPushedSeq": 12345,
      "totalLocalEvents": 12348,
      "isSynced": false,             // lastPushedSeq >= totalLocalEvents
      "lastContactAt": "2026-04-09T12:30:00Z",       // the last successful CONTACT, either way (2.6.2; it used to be the last push of events)
      "lastContactDirection": "outbound",            // "outbound" = we -> it (this node called) | "inbound" = it -> us (it called this node)
      "lastPushAt": "2026-04-09T09:12:00Z",          // the last time events were delivered to it
      "lastOutboundAt": "...", "lastInboundAt": "...",
      "canBeCalled": true,           // it has an address: this node calls it; without one it calls this node
      "state": "answering",          // answering | not_answering | calls_us | unknown ("not checked since this node started")
      "online": true,                // contact within the window below, and not failing
      "notAnsweringSince": null, "notAnsweringReason": null
    }
  ]
}
```

**Contact is not events.** A contact is a completed session: this node's loop called the peer and the session ended well (`PeerContactLog`, "we -> it", with the pull position a finished pull leaves on disk as the trace that survives a restart), or the peer authenticated to this node or called it with a token ("it -> us", with the peer's last authentication on its whitelist row as the trace). The last push of events is its own field, because on a quiet network it grows old while the peers talk every minute. A node this one calls whose calls fail is **not answering** since the first failure of the streak, with the reason ("no answer: connection refused", "it answered 403: its door is closed to this node") - unless something was heard from it since, in which case it is alive and calls in. A node without an address is never asked; it **calls this node**, and the status shows when it last did. 

**What is remembered, and for how long.** The contact memory is per process and is not saved: after a restart a node this one calls is **unknown** (the status shows what the disk remembers as the last contact, and says "not checked since this node started") until the next cycle or the next check has called it; it is never shown as "answering" on the strength of a position on disk. What was learned by calling a peer belongs to the address it was called at: when a peer is given another address (here, or by a replicated whitelist update), is revoked, or is replaced, the pause for an unreachable peer, the closed-door window, the failure reason and the streak are dropped, the sync loop is signalled, and the new address is called in the next cycle (`IPeerStateResetter`, called by the writers of the whitelist; the loop also notices by itself at the start of every cycle and of every check). The log keeps only peers on the whitelist and none that nobody has touched for 30 days.

**Online** means contact within `2.5 x` the cadence the contact is expected at, and at least two minutes: this node's own sync interval (`BMB_SYNC_INTERVAL_SECONDS`, 60 s by default: 2.5 minutes) for a node it calls; the longer of that and five minutes for a node that calls in, a phone (12.5 minutes by default). A recorded time more than two minutes ahead of this clock is not believed (a peer's clock, a clock set back); a smaller lead is taken as "now".

**The reason is a closed set.** The sentence shown for a failure is chosen from a fixed list (no answer, refused, timed out, a certificate that does not match, a closed door `401/403`, another node answering at the address, an answer that cannot be read as a sync answer, a connection that broke, no sync server at the address, a peer that is behind this node's compaction (or the other way round), and one generic "the call failed (the details are in this node's log)"). The text of an exception - an address, a path, a header, a parser's message - never becomes part of it; the node's log has the type of the failure, not its text.

```
POST /api/sync/nodes/{nodeId}/check        (superadmin, internal key, never an agent)
{ "outcome": "answered" | "not_answering" | "calls_us" | "busy" | "invisible" | "unknown_node", "reason": "...", "applied": 0, "node": { ...the row above... } }
```

A double-click on a node of the sync status (the header dropdown and the "Sync Delivery Status" dialog), or the **Check now** button in its row (a real button: focus, Enter, Space, a tap), shows a spinner on the row and calls this: for a node with an address this node runs one session with it now (the loop's lock, the same session a cycle runs) and the row says "Alive - synced just now" or "Not answering" with the reason; for a node without an address nothing is asked and the row says it calls this node, with the time of its last call. `404` for a node that is not on the whitelist (or this node), `409` while Invisible Mode is on or a cycle is running. One check of one node runs at a time (a second request for it is answered `busy` at once, not queued behind the first), a node is checked at most once every five seconds, and a check waits at most 20 seconds for the loop's lock. The call makes this node call out, so the Web proxy accepts it only from a page of the site: the request must carry the page's anti-forgery token in the `RequestVerificationToken` header (and the cookie it pairs with), otherwise it answers `400` and nothing is forwarded.

`GET /api/whitelist/sync-status` (the Trusted Nodes "Last contact" column) answers from the same facts: `lastContactAt` is the last contact, with `direction`, `pushedAt`, `state`, `notAnsweringSince`, `notAnsweringReason`. `updatedAt` keeps the meaning it always had for a client of an earlier version - the later of the last pull from the node and the last push to it, `0001-01-01` when there is neither (a node that only calls in).

The same projection tells the blind nodes' contact: `GET /api/blind-nodes` carries `contact` for every node, the Blind nodes page shows its direction, the last delivery and "not checked since this node started", the host status of a blind node (`bmb blind status`, `/api/blind/status`) lists the additive fields `contact_at`, `contact_direction`, `last_push_at`, `last_outbound_at`, `last_inbound_at`, `state`, `online`, `not_answering_since`, `not_answering_reason` per peer (`last_contact` keeps its delivery meaning), and a blind node this PC cannot call for six hours is a `not_answering` banner on the Blind nodes page (a banner only; the desktop's notifications stay the `silent` and stale-baseline kinds'). This PC's own my-standing call to a blind node is outbound contact; the protocol column it also stamps is never read as the node calling in.

Protected by `InternalKeyValidator` — only accessible from the Web proxy (same server). Used by the sync status UI widget and post-save toast.

## Network Map Endpoint

```
GET /api/sync/network        (superadmin, internal key; the Web proxy route is /api-proxy/sync/network)

{
  "self":  { ...a node... },
  "peers": [ { ...a node... } ],
  "links": [ { "from": "guid", "to": "guid", "basis": "observed" | "expected", "state": "...", "scheme": "https", "host": "...", "port": 443,
               "seenFrom": "203.0.113.7", "lastOkAt": "...", "failingSince": null, "reason": null } ],
  "isInvisible": false
}
```

The page the header's **Sync Status** title opens (`/Network`) draws this: this node and the nodes of the whitelist on a circle (one in the middle, two on a line, three a triangle, four or more a circle), an arrow for each call. A node carries the fields of the delivery status plus `kind` (`full`: has an address and is called; `device`: has none, a phone or a node behind a NAT, it calls in; `blind`: a blind copy), `platform` (`windows`, `macos`, `linux`, `android`, `ios`), `inContainer`, the version and protocol it last showed, its address as `scheme`, `host` and `port` (never a path, a query or credentials), `seenFrom` (where its last call came from, as this node's server saw it), and for this node alone `notes`, `folders` and `changes`. A blind copy also carries `pausedText` ("Paused by the device's owner: daily traffic limit (until 21:00 UTC)", while its report that its limits stop it is fresh) and `leftAt` (its owner removed it from the device); the card says so in place of "quiet" (see "Paused, and removed by the device's owner" below).

**What is measured and what is expected.** A call is one direction: `from` calls `to`, at the address of `to`. This node can measure only the calls it is one end of: the ones it makes (`observed`, state `answering`, `not_answering` or `unknown`, with since when and why a failing call fails) and the ones it receives (`observed`, state `heard` within the time a call is expected in, `stale` after it). The calls between two other nodes are given as `expected`, by the rule of the network - every node calls every node that has an address, and a blind node calls only where nobody can call it - and are never drawn as seen.

**Where `platform` comes from.** A node says what it runs on in its sync identity (`GET /api/sync/identity`: `platform`, `inContainer`) and in the authentication it sends when it calls (`POST /api/sync/authenticate`). `NodePlatform` is a closed set; what a peer sends is read through `NodePlatform.Normalize` and anything else is dropped. A container is `DOTNET_RUNNING_IN_CONTAINER=true` or `/.dockerenv` (`/run/.containerenv` for Podman). Both are additive fields: a node of an earlier version sends nothing and is drawn from what is known of it (a server, a device, a blind copy) until it runs 2.6.4. What a node told is kept in memory, per process, with the rest of the contact memory (`PeerContactLog`): after a restart a peer is drawn without a platform until the next call, which is within a sync interval for a node this one calls and within the cadence of a phone for one that calls in.

## Node-Local Entities (Not Synced)

Agents, users, and folder ACL entries are node-local — they are created on the node where they belong and are **not** propagated through the sync event stream. A user created on the primary node does not exist on a replica, and vice versa. See `docs/architecture.md → Node Topology` for rationale.

**The shared-node exception (2.12):** a node marked `shared` belongs to the organisation, not to one person. The
accounts node publishes the current superadmins' doors as a replicated, versioned list (`superadmin_doors_set`), and a
shared node holds a mirror door per listed person — so the same superadmin passwords open it, while regular users,
roles and folder rules stay node-local as above. Password changes happen on the accounts node only. See
[Accounts node and shared-node doors](#accounts-node-and-shared-node-doors-212-adr-0014).

## Node Identity Re-key (2.12)

A full node can give itself a new identity key in place: Admin > Node identity key, `POST /api/node/identity/rekey`
(superadmin, never an agent) or `bmb node rekey --reason "..."`. The node keeps its id, data and peers; the decision record is
[ADR 0013](adr/0013-identity-rekey.md).

- **`node_key_rotated`** (control, superadmin-only, never sealed), signed by the OLD key: old and new key, a counter (one more
  than the node's rotations so far), both keys' signatures over the transition statement, the node's checkpoint and the ids
  of its own events above it (`own_event_ids`, at most 50 000). A receiver applies it only to an active row whose key is the
  old key; the row gets the new key, `tbl_node_key_history` gets the retired one, and the peer's tokens and channel rows are
  dropped. A counter gap is deferred; a second rotation of the same old key and counter with another new key is an identity
  conflict.
- **Retired keys** sign nothing new. `NodeEventVerifier` is the one helper every signature check goes through: in live sync a
  retired key signs only the node's own listed events between its checkpoint and its rotation; in a signed package, up to the
  rotation. Events of a re-keyed node signed by its retired key that the rotation does not list raise the attention flag
  `retired_key_unacknowledged_events` in `node_state`.
- **Events an older build stored** without knowing their type are replayed once at the first start of 2.12
  (`LateEventReplay`, after the whitelist repairs), in log order with the re-keys and their confirms first, so the rest is
  judged against the keys after them. An event only the package rule admits — a back-dated event signed by a key since
  retired — is quarantined and raises `retired_key_unacknowledged_events` rather than applied; a genuine event the author
  compacted away before its re-key can reach the same state (a narrow, acknowledgeable residual). An event 2.12 received
  live keeps the receipt rule.
- **`node_key_confirm`** (control, superadmin-only) settles an identity conflict: a superadmin's device names which of the two
  rotations carries the genuine key (`POST /api/node/identity/conflicts/{nodeId}/confirm`). Until then the node's events are
  refused (deferred).
- **Before a re-key** every active peer must advertise the capability `identity-rekey-v1`; the page names those that do not.
  The re-key holds the per-vault key-operation lock ("an identity re-key"): it never runs during a DEK rotation.
- **DEK rotation envelopes** sealed to a peer's retired key: the peer asks the rotation's author for a fresh one
  (`POST /api/sync/dek-envelope/{commitEventId}`, peer sync token) and completes the rotation with it.
- **Pins** of other devices (blind copies, channel rows, invitations) move along the chain (newest 16 links); a device that was
  away across more than 16 re-keys is paired or joined again. Android phone pairing records (`android-backup:<id>`) that name the
  node are signed again with the new key and re-sealed.

## Event Types

| Type | Payload | Synced? |
|---|---|---|
| `article_create` | title, treePath, tags (deprecated, empty), conceptTags, ciphertext, encrypted_dek, iv, dek_iv, timestamps; optional: `folder_id`, `folder_key`, `folder_base` | Yes |
| `article_update` | same (full replacement, not diff) | Yes |
| `article_delete` | deleted_at; optional: tree_path, folder_id, folder_key (the folder the article was deleted from) | Yes |
| `whitelist_add` | nodeId, displayName, publicKeyB64, apiAddress, canGenerateEmbeddings, **isSuperadmin**, tls_spki, tls_trust, ownership (2.12: `ownership`, `owner_person_id`, `owner_label`, optional) | Yes |
| `whitelist_update` | nodeId, displayName, apiAddress, canGenerateEmbeddings, isSuperadmin, tls_spki, tls_trust, ownership (2.12, optional) | Yes |
| `whitelist_revoke` | nodeId | Yes |
| `node_key_rotated` | node_id, old/new public key, counter, rotated_at, reason, old/new key proof, checkpoint_lamport_ts, own_event_ids (2.12) | Yes (control) |
| `node_key_confirm` | node_id, rotation_event_id, counter, confirmed_public_key (2.12) | Yes (control) |
| `comment_create` | commentId, articleId, text, createdAt | Yes |
| `comment_delete` | commentId | Yes |
| `folder_create` | folderId, path, name, parentPath | Yes |
| `folder_rename` | folderId, oldPath, newPath; optional: `kind` ("rename" or "move"), `folder_key` | Yes |
| `folder_delete` | folderId, path; optional: `folder_key` | Yes |
| `media_create` | mediaId, articleId, ciphertextB64, encrypted_dek, iv, dek_iv | Yes |
| `media_delete` | mediaId | Yes |
| `media_link` | mediaId, articleId | Yes |
| `concept_tag_rename` | oldName, newName | Yes |
| `concept_tag_merge` | source, target | Yes |
| `concept_tag_delete` | name | Yes |
| `hard_delete` | entity_type ("article"/"folder"), entity_identifier (article id; folder path for a live folder; folder id for a deleted one), deleted_at; folder only, optional: folder_path, folder_status ("A"/"D"), folder_ids, article_ids, dead_folders (id, path, lamport_ts, node_id of each deleted folder row) | Yes |
| `snapshot_checkpoint` | cp_seq, events_removed, snapshot_file_name, snapshot_sha256, prev_checkpoint_sha256, produced_at | Yes |
| `restore_network` | snapshot_hash, restore_point_ts, file_size_bytes, expires_at, source_url, filter_secrets | Yes |
| `dek_rotation_proposed` | peer_envelopes, encrypted_new_dek + iv (nullable legacy fallback), new_dek_epoch, rotation_ts, expires_at, originator_node_id, reason (2.12, optional) | Yes |
| `dek_rotation_commit` | proposed_event_id, peer_envelopes, encrypted_new_dek + iv (nullable), new_dek_epoch, rotation_ts, originator_node_id, reason (2.12, optional) | Yes |
| `sealed` | the envelope `{v, k, n, b, c}` of a content event (protocol 4, after the switch) | Yes |
| `metadata_key_set` | key_id, generation, dek_fingerprint, epoch_hint, wrapped, iv, created_at | Yes |
| `metadata_activation` | activation_id, key_id, generation, activated_at | Yes |
| `node_state` | author == subject; app version, platform, runtime kind, identity/DEK fingerprints, attention flags (2.12; materialised newest-per-node into `tbl_node_state`) | Yes |

**Content and control.** Every type is one of two classes (`EventClasses`, a guard test fails on a type that is in
neither): *content* — article, comment, folder, media, concept tag events and `hard_delete` — and *control* — the
whitelist, checkpoint, restore, rotation, password-change, recovery, anchor, sealed-secret and metadata key/activation
events. After the metadata switch a content event travels only as `sealed`; a control event is readable at every
protocol. The full list of fields that stay readable is `docs/design/protocol4-clear-fields.golden.txt`.

**Callable nodes (`tls_spki`, `tls_trust`).** A blind copy calls a node the whitelist says it may call, and how it trusts that
node's TLS endpoint travels with the row ([ADR 0007](adr/0007-blind-copies-call-a-full-node.md)). `tls_trust` is `pin` (the
node's key is `tls_spki`: a Docker blind node, or a full node with a certificate of its own) or `public-ca` (no pin: the system's
certificate chain must vouch for the https address, as for a Let's Encrypt certificate behind a reverse proxy); on an update
`none` takes the mode and the pin away, and an absent `tls_trust` changes nothing. Both fields are optional and **sync protocol 3 is
unchanged**: an older node ignores `tls_trust` and applies `tls_spki` as it always did, which is why an update that stops pinning
also sends `tls_spki: ""` — the older node then drops the stale pin instead of failing every sync after a certificate renewal. A
node that does not know the mode never lists the row for pairing. `public-ca` never keeps a pin, and a mode a build does not know
is kept on the row as written, with no pin: the row is not callable there and is never read as `pin` (only an event with no `tls_trust`
at all is read the old way, as a plain pin). Like every whitelist change it needs a superadmin originator and loses to a newer version of the row.

**A peer that is closed to a blind node is left alone (2.6.2).** The sync loop of a blind node (`BMB_ROLE=blind`) dials every whitelisted peer that
has an address, once a minute - in the usual setup the full node calls the blind node and these calls add nothing, but a blind node paired from a hub
(ADR 0007: a full node it can call, because nobody can call the blind node) has to make them. A full node that does not let the blind node's address in
(a reverse proxy with an allow-list answers 403) used to draw a warning a minute for ever. Now a blind node that gets 401 or 403 from a peer logs one
line for the episode ("... is closed to this blind node; asking again every 01:00:00"), asks again once an hour, logs one more line when the peer
answers again, and keeps everything else as it was. A full node's loop is unchanged: it warns every cycle, as before.

An *episode* is one continuous refusal by one peer at one address. It ends, with the one "no longer answers 401/403" line, when the peer gives any answer
that is not a refusal - a good session, another status (a 404, a 502 of its proxy), a failure of its data - and a refusal after that is a new episode with
its own line. It also ends, with no line, when what was learned is forgotten: the peer is revoked or deleted, or it is given another address (the refusal
came from the old one; the new address is asked in the next cycle, not after the hour). A peer that does not answer at all does not end it - nothing is
known about its door - so a gap with no answer between two refusals is still one episode. The memory is the size of the whitelist: `ReconcilePeers` drops
the episodes of nodes that are no longer on it, and "this refusal opens the episode" is decided under one lock, so concurrent sessions write one line.

**Important:** `article_update` sends the full ciphertext (not a diff). This is simpler and safer — diffs on encrypted data are meaningless.

**Media Linking:** When an article is saved (created or updated), the system automatically scans its content for image references. For each newly found image that was previously "orphaned" (uploaded but not linked), a `media_link` event is generated. This ensures that images are properly associated with articles for ACL enforcement and sync consistency across the network.

An attachment (`media_create` with an article id, or `media_link`) can reach a node before its article: the article is not here yet, or was purged and a newer edit is about to bring it back. The attachment is then stored unlinked and linked when the article arrives, so the event never fails and never holds back the peer's later events. Whatever has both halves links them: the arrival, the same event sent again, a snapshot import, every opening of the database and the orphan clean-up before it removes anything. An upload a local user has not yet saved waits this way only for the link of a superadmin's node. If the article does not come, the orphan clean-up removes the attachment 24 hours after it arrived. The wait survives a snapshot and a restore, and starts again on the node that imports it. A blind node does not remove a waiting attachment: it stores a sealed article without applying it. A `media_link` waiting this way is not attached to an article that arrives protected.

A `media_link` can also arrive before the attachment itself: in a page of a log, in a row held while the vault was locked, or
from a node of an earlier release, whose log may have the link first. It is applied like any event, kept in
`tbl_media_waiting_link` (migration 058, travels with a join snapshot) and made when the attachment arrives, so nothing waits for
it and nothing behind it is held back; a link whose attachment does not come in 30 days is dropped. A link left waiting beside
its attachment is made by the hourly clean-up.

A link publishes a file to everyone who can read the article, so a node that is not a superadmin here links only a file it
uploaded itself; a superadmin's node links any. Who uploaded a file never changes: another node's copy of its `media_create`
changes neither that nor the row's version. A refused link is kept, and while the article it names lives the orphan clean-up
leaves the file on the nodes that refused it, where it stays unattached and unseen. To publish it, save the article on a node
that has the right (an administrator device), or upload the file on the device where the article is saved.

The 24 hours of the orphan clean-up count from the arrival of the attachment on this node (`tbl_media.received_at`, local,
migration 058), not from when its author uploaded it, and start again whenever a wait starts again.

**Hard Delete:** Unlike `article_delete` (soft delete, recoverable from trash), `hard_delete` permanently purges an article or a folder and its media from the database and disk. Only a Superadmin can start it, through the Admin UI. The purge, its rows in `tbl_hard_delete_audit` and the event are one transaction. The rows that record the purge carry the event's Lamport number; a `folder_trace` row, which stands for the path of a purged deleted folder, carries the version of that folder's deletion, so that it turns away nothing newer than the deletion.

*What a folder purge takes.* The administrator picks one folder row. The page shows a preview (live or deleted, live articles, the folder rules on it) and the deletion is refused when the folder no longer matches that preview.

- A **live** folder: its live subfolders, the deleted subfolders of its own lifetime and the articles of all of them (trashed ones too).
- A **deleted** folder: that row, the deleted subfolders of its lifetime and the trashed articles deleted from any of them (the folder a trashed article keeps, `trash_folder_id`; an article whose folder is not known is not one of them). A live folder that has the same path now, its articles and rules are not touched, nor is another deleted folder of that path.
- Folder rules: a deny moves to the live folder of the same path, a read-only mark onto the allow that live folder already has. Where there is no such place the rule is kept by the path (`tbl_folder_acl_path`, `tbl_role_folder_acl_path`), where it forbids and grants nothing, and the folder row goes. Allow rules are removed and are not carried over; the person or role stays limited to its listed folders, so removing its last allow shows it nothing. Each node applies this to its own rules, which are never sent. A node of an older release keeps counting rows: there, a person whose only allow rule is purged sees what their role otherwise allows, so update every node that has accounts.

*What a receiving node does.*

- For a live folder a node takes the articles the event names and whatever else it has itself in the live folders there. Of the deleted subfolders it takes only those the event names, each with the trash it has from it; a deleted subfolder the event does not name stays, with all of its trash. Which deleted folders belong to this life of the path is told by the times of deletions, and nodes do not share those times, so only the purging node, which showed it to the person, decides.
- For a deleted folder the articles are the ones the event names. A node that has a trashed article the purging node had never heard of keeps it: nothing would turn its write away on the purging node.
- An article whose version (Lamport time, node id) is newer than the event is kept, with the folders above it. A tie goes to the purge. If the purge named that article, its attachments and saved losing versions that are not newer than the purge still go.
- A purged article id is recorded even when the article has not arrived yet, so a late create does not bring it back. An attachment of a purged article that is not newer than the purge is dropped; a newer one waits unlinked for a newer write of the article (see Media Linking).
- A write older than the purge of a live folder into that folder (or below it) is dropped on every node, also when the purging node had never heard of the article. It only drops the write: nothing is erased except by a `hard_delete` event, which only a superadmin's node may send. A copy such a node holds elsewhere stays.
- A folder id is never reused: a create of a purged folder row is dropped, and so is a late rename or deletion of it that is older than the purge or would reach a live folder that has its path now.
- A purge that was applied but whose event was not recorded is not applied a second time.

*Mixed versions.* The fields after `deleted_at` are optional. A node up to 2.12 reads only `entity_type` and `entity_identifier`: for a live folder that is the path, and it purges by path (all of it, with no version comparison); for a deleted folder it is a folder id, which is no path, so it purges nothing and keeps the deleted row. A node of 2.13 or newer takes the articles the event names, the trashed ones of a deleted folder among them. An event of a node up to 2.12 names only a path: a newer node purges what is under that path and older than the event, and keeps the trash of the deleted folders there.

A node of 2.13.0 purging a live folder neither takes nor names the trash of its deleted subfolders, so that trash stays on it. A newer node that receives the event takes its own trash of the subfolders named. An article restored from that trash on the 2.13.0 node is a newer write, and comes back on the others. A 2.13.0 node that receives an event decides by its own deletion times which deleted subfolder rows go, and keeps their trash the event does not name. Update every node before using "Delete forever" on a folder.

## Event Actor Tracking

Every event contains `actor_type` and `actor_name`:
- `actor_type = "web"` — initiated via Web UI
- `actor_type = "agent"`, `actor_name = "agent_name"` — MCP agent
- `actor_type = "cli"` — via CLI

Implementation: `IActorProvider` with two implementations — `HttpActorProvider` (API, from HTTP context) and `CliActorProvider` (CLI).

**Wire hygiene (2.5.2).** `actor_type`, `actor_name`, `via_agent_name` and `entity_id` stay on the node that authored the event. They are local metadata — read by this node's own surfaces (event history, audit UI) — are not part of the signed payload, and are stripped from the sync event stream (pull, push, blind-restore) by `SyncWire.Strip`, so they never cross the network. The applier log keeps the same discipline: its lines name event ids, never titles, paths, tag names or actor names, because the log travels with nodes whose plaintext it must not leak (blind nodes especially).

## Lamport Clock — Logical Time

```csharp
// On local event:
public long Tick() => Interlocked.Increment(ref _counter);

// On receiving a remote event:
public long Update(long remoteTs)
{
    while (true)
    {
        var current = Interlocked.Read(ref _counter);
        var next = Math.Max(current, remoteTs) + 1;
        if (Interlocked.CompareExchange(ref _counter, next, current) == current)
            return next;
    }
}
```

**Why:** Physical time is unreliable (NTP drift, timezone issues, clock adjustments). A Lamport clock guarantees causal ordering: if A caused B, then `lamport(A) < lamport(B)`.

**Why not HLC (Hybrid Logical Clock)?** HLC adds physical time for human readability. For a knowledge base this is unnecessary — `createdAt`/`updatedAt` are stored separately.

**Saturating advance + jump cap.** `Update(remoteTs)` clamps the forward jump to `MaxJump = 10_000_000` ticks per call (mitigates a malicious or buggy peer pushing a forged sky-high lamport_ts that would lock the local clock at `long.MaxValue` and break every future event). Adds are saturating: when `current + MaxJump` would overflow `long.MaxValue`, the clock holds at `long.MaxValue` rather than wrapping to negative.

## Conflict Resolution (ConflictResolver.cs)

Scenario: the same article is modified on two nodes before synchronization.

```csharp
// Last Writer Wins by Lamport timestamp
if (incoming.LamportTs > existing.LamportTs) → incoming wins
if (incoming.LamportTs < existing.LamportTs) → existing wins

// Tiebreaker: on equal timestamps — the larger GUID nodeId wins
if (incoming.LamportTs == existing.LamportTs)
    → string.Compare(incoming.NodeId, existing.NodeId) > 0 ? incoming : existing
```

**Determinism:** Any node, given the same two events, will choose the same winner. This guarantees eventual consistency without coordination.

**The losing version** of an article is kept: see [Texts replaced by another node](#texts-replaced-by-another-node).

### Texts replaced by another node

When an incoming `article_update` changes the text of an article, the text it replaces becomes a row of the article's
history (`tbl_article_version`, `replaced_kind`), and when the incoming edit loses, its own text does. The web history
page shows and restores these rows like any other (at most 50 per article together with the local ones). A copy of the
replaced or losing text is also written to `tbl_conflict_version` for 7 days, in the same transaction.

| `replaced_kind` | Meaning |
|---|---|
| `replaced` | the sender edited exactly this text: an ordinary later edit |
| `conflict` | the two edits were made without seeing each other; this text was on the article and was replaced |
| `conflict-not-shown` | the same, for the edit that lost here: the article never showed its text on this node |
| `unknown`, `unknown-not-shown` | the sender (release 2.12 or older) does not say what it edited, so parallel or not is not claimed |

Two optional members of the article event payload carry what this needs. A node of an older release ignores both.

- `base_version` — the version the author edited. Absent from older senders.
- `protection_reset` — password protection was switched on, or the password changed. The receiver deletes every earlier
  text of the article (history rows and conflict copies) in the transaction of the update; it does the same when the
  `protected` flag turns on. An ordinary edit of a protected article keeps its history (sealed texts). A readable
  losing text is never stored for an article that is protected here. A password change made by an older release is not
  announced, so receivers keep the sealed texts under the old password; readable ones left beside a protected article
  are removed by a check that runs after an unlock, once per article (a restored or joined database is checked again).
  No route gives out an earlier text of a protected article; restoring one takes the password, and the text is sealed
  again. A version saved under an earlier password takes that one as well (`versionPassphrase`).

## Names of folders and tags

Operations on names reach nodes in any order. Each is recorded with its version (Lamport time, then node id) in
`tbl_name_operation`, which travels in snapshots, so a node that joins treats an older event the way the others do.

**Tags** are identified by name (ASCII letter case ignored); the numeric id is each node's own. The links of an article are
the names its newest write gave it (`tbl_article_tag_origin`), taken through every rename, merge and deletion newer than
that write. So an edit that arrives late with an old name gets the new one, and an operation that arrives late leaves alone
an article written after it. A tag exists while an article write or rename newer than the newest operation that took the name
away has named it. It is spelled as the newest such rename said, else as the first of the written spellings in ordinal order.
A local rename, merge or deletion and its event are one transaction.

**Folders.** What folders there are, and which one each article is in, is computed from what was recorded, in version
order, so nodes with the same records agree, whatever order they got them in. Recorded are the folder operations
(`tbl_name_operation`) and every article write and deletion that names a place (`tbl_folder_use`). The rows of `tbl_folder`
and each article's folder are the result; a node brings them up to date in the transaction that records the event.

- A folder is not its path: a rename or move takes it along with everything in it. A rename changes the name only, a move
  the parent only (the event of release 2.13 or older sets the whole path).
- Two folders **created** apart under one name are one. Two different folders **brought** to one name, by a rename or move,
  stay two: the one that had the name first keeps it, the others are shown as "name (2)", "name (3)" while they share it.
  Folder rules stay on each folder.
- A deletion takes the folder it names and everything under it at that time. Deleting a deleted folder does nothing: a
  folder made afterwards under its name, by a creation or by a write, is a new folder and stays.
- An article is in the folder its newest write meant: by the folder id the write names, else by the path, following a
  rename or move its writer had not heard of (`folder_base` says which the writer knew of). A write into a deleted folder
  makes a new one with that name; an article written before the deletion goes to the root.
- Of two moves that would put two folders inside each other, the first stands.
- A folder deleted for good never comes back.
- A mirror of someone else's share is not a folder of the network. When a network folder takes the path it is mounted at,
  the mirror moves beside it, as "name (2)". The folders above a mirror stay where they are when the network renames or
  deletes them, made again with what was forbidden on them. They are each node's own and no folder of the history.
- A mirror that moves opens nothing: it takes the rules that follow its own row, rules kept by a path stay on the path for
  whatever comes there, and what forbade or made read-only the old path is kept for the new one as well.

**Trash.** A trashed article keeps the folder it was deleted from (`trash_folder_id`) and the path that folder had then
(`tree_path`): what the newest deletion that names a folder saw, when nothing was written after it. A deletion that names
none (release 2.13 and older) leaves that as it is. Who may see the title, in the activity views and the MCP audit tools,
is decided when it is read, by that folder as it stands now: a live folder's rules, at its path of now. When the folder is
gone, or not known, only a caller with no denial and no allow list sees it; a path is never taken for the folder. Restoring
puts the copy into that folder, or asks which one when it is gone. Deleting what is deleted writes nothing and sends no
event. An edit that a deletion outranks does not bring the article back, but the trash shows it when it is newer than the
text that stood there (`tbl_article.text_lamport_ts`); an edit that outranks the deletion brings the article back and
removes the tombstone in the same transaction.

**From before the history.** At the first start after the update the folders and articles that are there are recorded as
they stand, so nothing visible changes; the same is done for a restored or joined database that has no history.
`folder_key` is the id such a folder has on every updated node: the live folder of that path, else the one deleted last.
The clock starts above every version the database holds, in the history or not. A trashed article from then keeps no version of its text, so an
edit older than its deletion replaces what the trash shows, and the replaced text goes into its history.

*Mixed versions.* No event type is new, and older nodes ignore the added members; they apply operations their own way until
updated. An article or operation of release 2.13 or older names no folder id in article events, so it is resolved by its
path: in rare cases it lands here in another folder than on its author's node. The place may differ; no article or text is
lost, and nothing closed is shown. A node does not record the folder operations it made itself before its update: a write
made before such a rename and arriving after may end up there in a folder with the old name.

## Sentinel Value — DEK Compatibility Check

Before synchronization, nodes verify Master DEK compatibility:
```sql
-- tbl_node_identity.sentinel_value
-- AES-256-GCM("BeeMemoryBank", masterDEK) → BLOB
```

Node A receives the sentinel from Node B during join. At every sync session, it checks: `MasterKeyManager.VerifySentinel(sentinel_B, local_master_dek)`? If not — DEKs are incompatible. Note: `ComputeSentinel` uses a fresh random IV each call, so direct byte comparison never works — always use `VerifySentinel`.

## Event Integrity (EventSignature.cs)

```csharp
// Deterministic serialization for signing:
public static byte[] BuildPayload(SyncEvent e)
{
    // Length-prefixed concatenation:
    // eventId + nodeId + lamportTs + eventType + articleId + payload + protocolVersion + createdAt
}
```

**Why signatures?** Tamper protection: a compromised node cannot forge events from another node. Each event is signed with the author node's private key.

## EventApplier — Result Enum and Defensive Gates

`EventApplier.ApplyAsync` returns an `EventApplyResult`:

- `Applied` — event was processed and persisted (or was a duplicate already in the log).
- `SilentlyDropped` — event was deliberately ignored (replay-shield, hard-delete tombstone, malformed payload). The pull/push loops still advance their cursor past it so the same event is not re-fetched forever.
- `Skipped` — event raised an exception that callers should surface (signature mismatch, unknown protocol version, etc.).
- `Held` — a sealed content event this node cannot apply yet (the vault is locked, its metadata key is not here, or an
  earlier row waits). It is stored and counts as received; the drain applies it later. See
  [Held events](#held-events-received-and-applied).

Four defensive gates run before per-type handlers:

1. **Hard-delete gate.** If `tbl_hard_delete_audit` names the entity (article id or folder path) at a version this write does not beat (Lamport time, then node id; a tie is the purge's), the event is `SilentlyDropped`. So are an article write into a folder purged by a newer purge and a late event of a purged folder row (see Hard Delete above). Survives event-log compaction (the audit table is independent).
2. **Replay shield.** Per peer, if the event's `lamport_ts` is below the shield threshold last set by a `restore_network` event from the same peer, the event is `SilentlyDropped` (zombie state from a pre-restore timeline).
3. **Authorisation gate.** `whitelist_add`, `whitelist_revoke`, `whitelist_update`, `hard_delete`, and `restore_network` may only be applied if the originating peer's local `tbl_whitelist.is_superadmin` is true. A non-superadmin peer trying to push these gets `UnauthorizedAccessException` raised on the receiver — caller surfaces it.
4. **Tree-path payload validation** (`TreePathCanonicalizer.IsIllegal`), which runs before the other gates: the hard-delete gate notes the folders and tags of a write it drops. For events carrying user-controlled paths (article create/update, folder create/rename/delete), payloads with `..`, `.`, control chars, or NUL are `SilentlyDropped`, and so are payloads without the path they need (article `tree_path`; a folder event's paths, where `/` names no folder either). Cosmetic non-canonical input (`//`, trailing `/`) is allowed through so we don't permanently diverge from peers running pre-canonicalisation code.

## TreePath Canonicalisation

`libs/BeeMemoryBank.Core/Services/TreePathCanonicalizer.cs` is the single source of truth for folder-path form:

- `Canonicalize(string?)` — returns `/seg1/seg2/…`; empty/null/`/` → `/`; collapses `//`; throws `ArgumentException` on `..` / `.` / control chars / NUL.
- `TryCanonicalize(string?)` — same but returns `null` instead of throwing (used in sync apply).
- `IsIllegal(string?)` — strict-only check, ignores cosmetic differences (used in EventApplier validation gate).

Canonicalisation runs at every write entry point: `FolderService.CreateAsync/MoveAsync/RenameAsync`, `ArticleService.CreateAsync/UpdateAsync`. This prevents a User scoped to `/Public` from poisoning the namespace with literal-string folders like `/Public/../Admin/X` — the path is rejected at write time, not interpreted at read time.

## Tombstone Conflict Resolution (LWW)

Tombstones use a Last-Writer-Wins gate on `(lamport_ts, source_node_id)` — not naive `INSERT OR REPLACE`:

```sql
INSERT INTO tbl_tombstone (...) VALUES (...)
ON CONFLICT(article_id) DO UPDATE SET ...
WHERE excluded.lamport_ts > tbl_tombstone.lamport_ts
   OR (excluded.lamport_ts = tbl_tombstone.lamport_ts
       AND excluded.source_node_id IS NOT NULL
       AND tbl_tombstone.source_node_id IS NOT NULL
       AND excluded.source_node_id > tbl_tombstone.source_node_id);
```

Without this, an out-of-order `delete` event from one peer could overwrite a strictly-newer tombstone from another peer, allowing the article to "resurrect" the next time the network pulls.

## Tombstones and Cleanup

| Entity | TTL | Purpose |
|---|---|---|
| Tombstone (soft delete) | 60 days | Prevents resurrection: an offline node syncs `article_create`, but the tombstone says "already deleted" |
| Conflict version | 7 days | A second copy of a replaced or losing text; the history row is what a person reads and restores |
| Ciphertext of deleted articles | 30 days | Article DEK is destroyed → ciphertext is undecryptable, but still takes space |

`CleanupService` — a background service that periodically purges expired records.

## Key Files (BeeMemoryBank.Sync/)

| File | LOC | Purpose |
|---|---|---|
| `SyncScheduler.cs` | ~95 | Background service: awaits SyncTrigger signal or 60s timeout → syncs all public nodes. SemaphoreSlim(1,1) concurrent guard |
| `SyncTrigger.cs` | ~30 | ISyncTrigger implementation: SemaphoreSlim + Interlocked debounce for async-safe push-on-save signaling |
| `SyncClient.cs` | ~180 | HTTP client: challenge → auth → pull events → apply → push local events (node_id filtered) → update push position |
| `EventLogger.cs` | ~130 | Log*Async methods: creates SyncEvent, signs, saves, passes actor info, signals SyncTrigger |
| `EventApplier.cs` | ~350 | Apply*Async methods: signature validation → conflict check → INSERT/UPDATE; handlers for DEK rotation events, restore, hard-delete |
| `EventPayloads.cs` | ~200 | Record types for JSON payload of each event type (incl. DekRotationProposed/Commit, RestoreNetwork, HardDelete) |
| `EventSignature.cs` | ~50 | BuildPayload: length-prefixed deterministic serialization |
| `ConflictResolver.cs` | ~40 | ShouldApply: Lamport ts comparison + nodeId tiebreaker |
| `LamportClock.cs` | ~30 | Thread-safe: Tick(), Update(), restore from database |
| `CleanupService.cs` | ~40 | Background: purge expired tombstones + conflict versions |
| `PendingEmbeddingProcessor.cs` | — | Dead copy, excluded from compilation; the live one is in `BeeMemoryBank.Embeddings` |

## Initial Join: Snapshot-Based Bootstrap

When a fresh node joins an existing network, it does NOT replay the full event log of the
producer. Instead, the producer sends a signed snapshot of the current state, and the joiner
tails events from that point onward.

All three ways to join take the snapshot: the Setup page (`POST /api/init/join`), `bmb join`
(the CLI, since 2.4.0; before that it stopped after the key exchange and the first sync then asked
for sequence 0, which a producer that ever compacted or re-keyed its log answers with 410 forever),
and the phone. `bmb join` refuses a producer whose sync protocol version is not compatible (the same
gate as the Setup page) before it writes anything, and a blind node, which has no join door, is
named as such ("join a node that holds the data"). When the snapshot step fails, `bmb join` prints
the reason, exits non-zero and removes the rows it had written, so it can simply be run again; the
phone does the same. The Setup page keeps its partial node and says "wipe & retry". Since 2.5.1 the
joiner also tells the producer (`POST /api/join/abort`, below), so the producer does not keep the
joiner's row, which would count as a peer that never synced and hold back compaction
(`docs/compaction.md`) until an admin revoked it. Against a producer or proxy that does not know the
route (a producer of 2.5.0 or older answers 404) nothing changes: the messages of `bmb join`, the phone
and the Setup page name that row (display name, node id) and say to revoke it.
The producer builds the whole snapshot before it sends the first header, which takes minutes on a
big vault, so a joiner waits for it up to 30 minutes; only the requests of the key exchange are held
to 30 seconds each.

**Flow (joiner perspective):**

1. `POST /api/init/join` on the local Web/API: key exchange with remote, receive master DEK,
   create local `tbl_node_identity`, `tbl_key_slot`, and populate `tbl_whitelist`. Each other
   peer in the producer's `JoinResponse` whitelist carries, besides its key and address, how the
   producer reaches it over TLS: `tlsTrust` (`pin` or `public-ca`) and, for `pin`, `tlsSpki` (the
   SHA-256 pin of its TLS key, base64url). The joiner records them on the inherited row, so it
   checks that peer exactly as the producer does (`SpkiPinRegistry`) instead of through the public
   CAs, which a self-signed peer never passes. Both fields are optional: a producer of 2.5.0 or
   older sends neither (the peer is then recorded without a mode, as before), and a joiner of 2.5.0
   or older ignores them. A pin that is not a well-formed pin leaves that peer out of the join (the
   peer is learned later from the whitelist events) rather than unpinned (`JoinTls`). The producer's
   revoked peers travel apart, in `revokedPeers` (node id, the `lamportTs` and `sourceNodeId` of the
   revoke, which is the row's membership version, and the key when it has one). The joiner keeps each as
   a revoked row at that version (`JoinRevocations`), so an older `whitelist_add` for it that another
   node's log delivers later is refused. They are not in `whitelist` because a joiner of any version
   makes an active row of every entry there; a joiner of 2.7.5 or older ignores `revokedPeers`, and a
   producer of 2.7.5 or older sends none. Each `whitelist` entry also carries `versions`: the producer's
   version of each concern of that row (`membership`, `superadmin`, `name`, `address`, `tls`, `ownership`, each a
   `lamportTs` and a `sourceNodeId`; migrations 045 and 047). The joiner's row takes them
   (`JoinRevocations.Inherit`), so it judges every later event about that peer field by field as the
   producer does. With one version for the whole row the joiner inherited the producer's state as it
   was, a demotion dropped for a crossing rename included. Each entry also carries `lamportTs` and
   `sourceNodeId`, the row's own version (the newest of `versions`), which a joiner of this version does
   not need. A field the producer holds undated stays undated on the joiner (`undated` in its version). Without
   `versions` (a 2.7.5 producer) every concern is at version 0, as before, and the fields are undated:
   an add that is not a re-add changes none of them (see above). A version outside what a join accepts is
   read as 0.
2. Challenge+sig authenticate with the remote (standard `/api/sync/authenticate`).
3. `GET /api/sync/snapshot/for-join` (Bearer auth) → signed `.tar.gz`. Headers:
   - `X-BMB-Snapshot-CP-Seq`: sequence number the snapshot represents
   - `X-BMB-Snapshot-Lamport`: clock value at CP
   - `X-BMB-Snapshot-Producer`: producer's node ID
   - `X-BMB-Snapshot-Signature`: Ed25519 signature (base64)
4. Verify the signature against the producer's public key (from whitelist).

   **Step 1's whitelist rows are where the two trust decisions in this handshake are made, and
   they are made independently.** The producer decides what it thinks of *this* joiner —
   `is_superadmin = 1`, because it proved the master password. The joiner decides what it thinks
   of the *producer* — also `is_superadmin = 1`, because the producer handed over a slot the
   password opens — and it cannot defer to the producer's real status, which never travels in
   this response at all: a node is never in its own whitelist (see
   `EventApplier.ApplyWhitelistAddAsync`'s self-skip), so there is nothing for the joiner to read
   the producer's real status from even if it wanted to defer the decision. The operator already
   made this call by typing the producer's URL and the master password that secures the whole
   vault; that is the trust anchor a fresh mesh bootstraps from, and it is why a single-node vault's
   founding node can administer a newly joined second device without an extra promotion step. It
   does not extend any further: the joiner's own belief about the producer has no bearing on what
   any other node in the mesh believes about the joiner — they learn that from the producer's
   `whitelist_add`, which they accept only if the producer is a superadmin in their own rows.
5. Import the replicated tables only — the one list `SnapshotTables.Replicated` (content, blobs, recovery material, metadata
   keys, node state, removed-person tombstones). Local `tbl_node_identity` / `tbl_key_slot` / `tbl_whitelist` /
   `tbl_migration` are preserved (they were populated in step 1).
6. Set `sync_position[producer] = cp_seq` so subsequent pulls only fetch tail events, and take over what the data already reflects
   (`SnapshotTableImport.ImportJoinState`):
   - the signed manifest's `positions`: how far the producer had read each of its other peers when the snapshot was made. The joiner
     starts reading those peers there instead of replaying their whole logs over newer state. Such an inherited position may still be
     moved forward when that peer has compacted past it;
   - `tbl_sync_covered_event`: the ids of the content events whose effect is in the data (the producer's applied log and what it had
     covered before). Such an event, sent again by a third peer, is recorded and not applied. It is an exact list, not a version per
     author, so an event still on its way when the snapshot was made is not in it; events the producer itself got through a third node
     are, which its direct positions do not tell;
   - `tbl_hard_delete_audit` (without user, agent and title) and `tbl_restore_replay_shield`, so purged content and pre-restore events
     stay out on the new node too;
   - `tbl_media_waiting_link`: the attachment links the producer has not made. One whose attachment has not arrived is made on
     the new node when it does; a refused one keeps the file there too while its article lives.
   A producer of an older release sends none of these and a joiner of an older release ignores them: both behave as before.
7. Initialize Lamport clock: `min(snapshot.lamport, local + MAX_CLOCK_ADVANCE)` where
   `MAX_CLOCK_ADVANCE = 1_000_000` (clock-skew attack mitigation of the manifest's unsigned claim),
   then raised to the highest `lamport_ts` of the rows that were actually imported, the traces of permanent deletions
   included (`SnapshotTables.LamportColumns`;
   a snapshot with a row at or above 2^53 is refused and the join is taken back), so a joiner of an old vault never
   stamps its first edits below the versions it holds. The result is also kept as the
   durable floor `lamport_floor` in `tbl_migration_marker`: the joiner holds no event that carries
   it, and every start initializes the clock from `max(MAX(tbl_event.lamport_ts), floor)`.
8. `MarkInitialSyncCompletedAsync` on `tbl_node_identity`.

Steps 6-8 are one shared routine (`SnapshotJoin.CompleteAsync`) for the Setup page, `bmb join` and the
phone (the Android app and the iPhone full app); without the durable floor of step 7 a restarted phone began
its clock at 0 and every edit it made lost last-writer-wins at its peers.

**Aborting a failed join (`POST /api/join/abort`, 2.5.1).** After the producer answered `POST /api/join`, any
failure on the joiner (a timeout, an unreadable answer, a key slot it refuses, a snapshot it cannot import) makes
`bmb join`, the Setup page and the phone (Android and iPhone) call it once, best effort (10 seconds, never
replacing the original error). Body: `{ masterPassword, nodeId, ed25519PublicKeyB64 }`, over the same
no-redirect, pinned connection as the join; through a join code's LAN door also its `X-BMB-Join-Token`.
The producer checks the master password exactly as the join does (it is the same code), then removes only
the row of that attempt: that node id with that key, active, written within the last hour, never synced (no
row in `tbl_sync_push_position`, the test compaction uses), never its own or a blind id. The removal is an
ordinary signed `whitelist_revoke` (logged first, as in `DELETE /api/whitelist/{nodeId}`), so the mesh, which
heard the `whitelist_add`, hears the removal. Answers: `200 {aborted, removed}` (`removed: false` when there was
nothing to remove, so asking twice is fine), `400` (own or blind id, malformed), `401` (wrong password), `409`
(a row that has synced, has another key, is too old, or the producer is locked: nothing changed), `429`.
One gate serializes the row step of `POST /api/join` and the abort; a join of an id the joiner already
aborted (a request that arrived after the joiner gave up) is refused with `409` and writes no row, for two hours
or until the producer restarts. The route is in the node's public surface and rate-limited like the join; an
audit entry `join_aborted` records it (node id and display name, no secret). The sync protocol stays 3 and no
existing message changes: a 2.5.1 joiner against an older producer gets 404 and falls back, an older joiner never
calls it. The desktop node's "Connect a device" door passes the route (with the code's token, which it does not
spend) and, after the joined device has its snapshot, stays up for two more minutes serving only it.

**Re-join:** if a node's position falls below the producer's last compaction CP, regular
sync returns 410 Gone. The node has no data to recover from — admin must wipe and rejoin.
See `docs/compaction.md`. The node says so: every page of its Web UI shows "This node cannot
catch up ... Wipe this node and join again" (from `snapshotRequired` in `GET /api/sync/status`),
and so does `bmb status` (the scheduler also records the state in `tbl_migration_marker`, key
`sync_snapshot_required`, because the CLI is another process). A successful sync clears it.

**Secret filtering:** the snapshot sent to a joiner is built with `filterSecrets=true`, which
drops `tbl_node_identity`, `tbl_session`, `tbl_agent*`, `tbl_sync_*`, `tbl_compaction_log`,
`tbl_event`, `tbl_key_slot`, `tbl_user`, `tbl_folder_acl_entry`, `tbl_folder_acl_path`, `tbl_audit_log`,
`tbl_hard_delete_audit` (a join snapshot keeps the three join-state tables of step 6). `tbl_projection_matrix` is intentionally kept (shared embedding
projection across all peers with the same master DEK).

## Network-Wide Snapshot Restore

A network restore can use only a snapshot from this vault: this node's own snapshot, or one from another node in the same network that shares its master key. A snapshot from a different vault cannot be opened, whichever password is entered.

When a superadmin restores from a snapshot in network-mode, the snapshot is broadcast to every whitelisted peer through a `restore_network` sync event. Peers apply it unattended when auto-accept is on for the originator — the same peer-acceptance pattern later reused for DEK rotation. This is the "whole network" option of the Admin restore dialog; the other option, "this node only", is not a sync event at all: the node leaves the network and becomes a new node (new node id and key pair, empty `tbl_whitelist`, sync positions and event log) — see [snapshot-restore.md](snapshot-restore.md). The originator of a network restore keeps its identity.

**Initiator flow (`POST /api/snapshots/restore-network`, `bmb snapshot restore-network`, or the Admin dialog's "Restore the whole network"):**

1. Superadmin only (never an agent key), vault unlocked. The Admin page also sends the master password, which is re-checked. The snapshot is named by file name (a snapshot this node made) or by id (an uploaded one).
2. Build a filtered copy of the snapshot — the identity, key slots, users and sync state are stripped — in `snapshots/restore-pending/{eventId}.bin`, and take its sha256.
3. Emit a `restore_network` event signed with the initiator's Ed25519 key. Payload includes the sha256, `restore_point_ts`, the file size, an expiry 30 days out and the source URL.
4. In the background the initiator takes a safety backup and applies the filtered copy to itself (the replicated tables only: users, key slots, the identity, the read positions of the peers' logs and the node's folder rules stay; rules are put back on their paths (an allow of a deleted folder is not moved onto another folder that has its path, and rules kept by path also apply where the restored content holds their folder), and `tbl_metadata_key` and the other monotonic tables are merged). The copy stays on the initiator and is exposed at `/api/snapshots/restore/{eventId}/file` for peers to pull. Distributed-seeding endpoints (`/api/sync/challenge`, `/api/sync/authenticate`, the snapshot file download) are explicitly allowlisted in `MaintenanceMiddleware` so peers can authenticate and download even while the initiator is in maintenance mode.

The start is written to the audit log (`snapshot_restore_started`, `Mode=network`).

**Peer flow (`EventApplier.ApplyRestoreNetworkAsync`):**

1. On receiving the `restore_network` event, look up the originator's `tbl_whitelist.auto_accept_restore` flag.
2. **Auto-accept = true** → enter maintenance mode, fetch the snapshot file from the originator, verify its sha256 (the event that names it is signed), apply locally. `tbl_restore_event_state.state` becomes `Applied` in the same transaction that replaces the content; what fails after that (attachments, clean-up) is stored with the row as a warning and never turns the restore into a failure. A replay-shield in `tbl_restore_replay_shield` makes late pre-restore events from the peers silently dropped (they would otherwise be zombie state from the pre-restore world). The read positions of the peers are not touched: they count in each peer's own log, which a restore does not replace.

**Mixed versions.** A node applies a restore with its own code. A node on an older version (2.12 or before) rewrites its read positions from its local log, fails the whole restore on a folder rule whose folder the snapshot does not have (`Foreign key violations`), and stays on its old content; its sync then diverges without a message. Nothing in the event says which version may apply it: the Admin dialog names the trusted nodes that reported an older version and leaves the decision to the person.
3. **Auto-accept = false** → write `tbl_restore_event_state.state = Pending`. The restore is **not** applied; there is no Apply button in the Admin UI. Switching auto-accept on for the originator makes the peer pick the pending event up the next time it syncs or is unlocked (`RetryPendingRestoresAsync`).
   There is no UI prompt, notification, or manual approval path while it is pending.
4. **Cancel** (`POST /api/snapshots/restore/cancel`) → `state = Cancelled`; the pending download is dropped.

**A busy node.** The restore takes the whole node to itself for the replacement (see `docs/encryption.md`, the order of a key rotation). While another long operation holds it, the restore waits, for as long as that takes; its row says `Pending` meanwhile. A node stopped during the wait takes a restore that came from a peer up again after the next start (auto-accept, as above). A restore **started on this node** is not applied by itself after a restart - newer data may have been written since: the start records it as `Failed` ("The node restarted while the restore was waiting. Start the restore again."), the Snapshots page and the sign-in page show that sentence, and the administrator starts it again.

**Crash recovery:** the startup sweep in `Program.cs` flips any `tbl_restore_event_state.state` row stuck in `Downloading` or `Applying` (and, for a restore started on this node, in `Pending`) to `Failed` so the admin sees a clear "needs decision" indicator instead of a phantom in-progress restore. A restore stages its attachments in `data/media.staging` and moves them into `data/media/` after the SQL commit; a start finds what a crashed run left and moves in what the database names, and removes orphan `*.enc` files.

## DEK Rotation Events

DEK rotation propagates through the sync event stream as two event types:

### `dek_rotation_proposed`

The initiator node broadcasts this after the superadmin triggers rotation. Peers record it in `tbl_dek_rotation_state` as `Proposed` and wait — they do **not** start rotating yet.

**Payload (since ADR-0006, 2026-09-04):**

| Field | Type | Purpose |
|---|---|---|
| `peer_envelopes` | object | One X25519-sealed envelope per currently-trusted peer, keyed by recipient node id — each peer opens only its own entry (see `docs/adr/0006-confidential-dek-rotation-x25519-envelopes.md`) |
| `encrypted_new_dek` | string (base64), **nullable** | Legacy fallback: `AES-256-GCM(newDek, oldDek)`. Present only when a peer on this mesh still needs the pre-ADR-0006 path; omitted otherwise |
| `iv` | string (base64), **nullable** | 12-byte GCM nonce for the legacy `encrypted_new_dek` field, when present |
| `new_dek_epoch` | int | Monotonic counter; `current_epoch + 1` |
| `rotation_ts` | string (ISO 8601) | When the rotation was initiated |
| `expires_at` | string (ISO 8601) | 24-hour expiry window |
| `originator_node_id` | string | Node ID of the initiator |

A peer whose whitelisted Ed25519 key turns out to be malformed/off-curve is excluded from
`peer_envelopes` for this rotation (logged loudly) rather than aborting the rotation for the rest of
the mesh; the initiator itself is never excluded by this filter.

### `dek_rotation_commit`

Emitted immediately after `dek_rotation_proposed` (MVP: no quorum wait). Peers use the `proposed_event_id` reference to match the COMMIT with a locally stored PROPOSED.

**Payload:** same shape as `dek_rotation_proposed` above (`peer_envelopes` + nullable legacy
`encrypted_new_dek`/`iv`), plus:

| Field | Type | Purpose |
|---|---|---|
| `proposed_event_id` | string | Links back to the PROPOSED event |
| `new_dek_epoch` | int | Matches the PROPOSED epoch |
| `rotation_ts` | string (ISO 8601) | Matches the PROPOSED timestamp |
| `originator_node_id` | string | Node ID of the initiator |
| `reason` | string, optional (2.12) | Absent, or `offboarding:<process id>` for the rotation that ends the removal of a person (also on the PROPOSED event). Travels in clear and names nobody. An older node ignores it. |

**Resolving the new DEK (`DekRotationMaterial.ResolveNewDek`):** a receiving node first tries to
open its own entry in `peer_envelopes`; only if that's absent (a pre-ADR-0006 sender) does it fall
back to unwrapping the legacy `encrypted_new_dek` with the current Master DEK. See
[SECURITY.md](../SECURITY.md#online-dek-rotation) for what the envelope scheme does and does not
protect against.

### Peer-Acceptance Model

DEK rotation uses the same peer-acceptance pattern as snapshot restore (see "Restore Network" in EventApplier).

**Auto-accept toggle:** `tbl_whitelist.auto_accept_dek_rotation` — a per-peer boolean flag (default: false). Set via the Admin UI or `POST /api/whitelist/{nodeId}/auto-accept-dek-rotation`.

- **Auto-accept enabled:** when the COMMIT event arrives, `EventApplier` fires `IDekRotationApplier.AutoAcceptCommitAsync()` in the background. The peer applies the full destructive re-wrap (all DEK columns, node data keys, removal of agents that carry a wrapped Master DEK, sentinel update) without human intervention. If the session is locked at the time, auto-accept is deferred and retried on the next unlock (`RetryPendingAutoAcceptsAsync`).
- **Auto-accept disabled:** the COMMIT is recorded in `tbl_dek_rotation_state` as `Committing`. The Admin UI shows a pending banner with Apply (`POST /api/dek-rotation/peer-accept/{id}`) and Reject (`POST /api/dek-rotation/peer-reject/{id}`) buttons. A pending list is available via `GET /api/dek-rotation/peer-pending`.

**Removal rotations apply by themselves (2.12).** A COMMIT whose `reason` is `offboarding:<process id>`, from a node this node sees as
a superadmin (`tbl_whitelist.is_superadmin`), is applied whatever `auto_accept_dek_rotation` says: at once by an unlocked full node, at
its next unlock by a locked one (the same retry sweeps, `DekRotationReasons.DecideAutoApplyAsync`), by a phone through its applier.
Every node logs a warning and writes the audit entry `dek_rotation_removal_applied`. Without the reason, or from a node that is not a
superadmin, the toggle decides as before. The node must also know the process: `tbl_offboarding` has a row with that id whose driver
is the sending node. A removal COMMIT that arrives before its process is applied when the process arrives. The propose API (`POST /api/dek-rotation/propose`, superadmin only) takes the reason and
refuses any other shape.

**What a rotation does to the doors (2.12).** On every node the rotation seals every v2 door and v2 auto-unlock agent to the new DEK,
keeps the v1 password and recovery doors (the bridge), writes its own retired link (`tbl_dek_retired_link`, OLD under NEW) and publishes
it as `retired_link_set`, and then publishes its device box again from the door it copies (newest box's door, else the sealed door of
the superadmin who signed in last) when every peer shows `door-box-v1`. See [encryption.md](encryption.md#dek-rotation).

**Retiring a device box.** `recovery_box_retire` carries `same_door: true`: the computer that wrote it checked that one password opens both
the box it retires and the strong box that covers it. A node applies only retires that say so; an older release ignores the field and
applies every retire, so two administrators of one computer are safe there only once it is updated. A sign-in publishes a device box
whenever the person's password opens no box of this node for the current key. A retirement an earlier release left waiting for its covering
box has no such proof and is dropped when the box arrives.

**Key-operation lock (2.12).** A rotation (propose, accept, a peer's apply) takes the node-local key-operation lock shared with the
identity re-key; a node refuses a rotation while an offline re-key holds `<data>.rekey.lock`. A peer whose lock is busy leaves the
commit pending and retries it. The offline re-key refuses while a rotation is proposed, committing, or applied but not completed.

**Reject:** marks the rotation as `Rejected`. The peer's DEK diverges from the network — it can no longer decrypt new events. The peer must eventually accept a rotation or be re-joined.

### Security: PROPOSED Must Precede COMMIT

On receiving a `dek_rotation_commit`, `EventApplier` validates that the matching `proposed_event_id` exists locally in `tbl_dek_rotation_state`. If not found, the event **throws** (is not recorded in `tbl_event`), causing the sync pull to fail and retry. This prevents a malicious peer from forging a COMMIT for a rotation that was never proposed.

If the PROPOSED event simply hasn't arrived yet (ordering fluke), the next sync pull will deliver it first, and the COMMIT succeeds on retry.

### Sentinel Mismatch During Sync

After a peer rotates its DEK but before this node has accepted, the sentinel values diverge. The sync system:

- **Logs a warning** when sentinel mismatch is detected.
- **Does NOT block** event pull. Blocking would create a deadlock: the node needs the COMMIT event to fix the mismatch, but can't receive it because the mismatch blocks pull.

### Lazy Slot Rewrap After Peer Auto-Accept

Since 2.12 (the quiet rotation, [ADR 0012](adr/0012-sealed-doors.md#the-quiet-rotation)) a rotation — on the initiator
as on every peer — seals every v2 door and v2 auto-unlock agent to the new DEK inside its transaction, so there is
nothing left to rewrap for a door in the new format. What a rotation cannot re-seal is a **v1** door (only its secret
can write it): a v1 password or recovery door whose owner has not used it since the update is kept, and reaches the
current DEK at its next use through this walk. (A v1 auto-unlock door or agent is deleted by the rotation instead; see
"What a rotation does to the doors" above.) When such a straggler door is used:

1. The system detects the sentinel doesn't match the DEK derived from the user's password.
2. `LazySlotRewrapService` walks `tbl_dek_rotation_state.Applied` rows chronologically.
3. For each rotation, it unwraps the next DEK from the chain material (or, for a rotation applied before migration 020,
   the commit event payload) using the current candidate.
4. After each unwrap, `VerifySentinel(currentSentinel, candidateDek)` is called. On match, the walk stops.
5. The user's key slot is re-written with the current DEK — since 2.12 as a sealed (v2) door through `SlotDoors`, in the
   door-replacement order (pending boot door, the row only while it still holds the opened door, the rewrite). When that
   was the node's last v1 door, the bridge (the chain rows) is cleared in the same transaction.

This is transparent to the user — no manual action required. See `docs/encryption.md → Lazy Slot Rewrap`.

**Resilience (2026-09-04/05):** a single row that a faster peer had already re-wrapped, or a
version/legacy-framed row needing different handling, used to abort the *entire* rotation
transaction and leave the node stuck retrying the same failure forever. Per-row handling now tries
the old key, then the new key, and only marks a row genuinely unreadable as a last resort, reporting
counts (rewrapped / already-on-new-key / unreadable) rather than a bare pass/fail. The chain
material `LazySlotRewrapService` needs is now persisted locally (migration 020) instead of being
readable only from the `dek_rotation_commit` event — which event-log compaction routinely deletes,
previously locking out any user who hadn't logged in since the rotation.

## Metadata Encryption (Protocol 4)

Release 2.6.0 can encrypt the metadata that sync protocol 3 carries in clear (titles, paths, tags, folder and file
names, the shape of the tree; the cryptography is in [encryption.md](encryption.md#metadata-encryption-sync-protocol-4)).
It is **off until a superadmin switches it on for the whole network**. Until then a 2.6 node declares protocol 3 and
behaves as 2.5.1, except that it already understands protocol 4 (`SyncProtocolVersion.CanApply` 1-4) and advertises
that it does.

### Capabilities and the protocol a node declares

- Every 2.6+ node sends capabilities in `/api/sync/authenticate`, `/api/sync/identity`, and `report-position`;
  currently advertised capabilities are `metadata-envelope-v1`, `peer-endpoints-v1`, `door-box-v1` (2.12.0 sealed
  doors and v2 device recovery boxes; a v2 box is published only once every active peer shows it), `ownership-v1`
  (2.12.0 ownership concern and join/invite metadata), `node-state-v1` (2.12.0 `node_state` control events; not
  withheld from older peers), `identity-rekey-v1` (2.12.0 the node identity re-key), and `shared-doors-v1` (2.12.0
  `accounts_home_set` and `superadmin_doors_set` shared superadmin doors). The receiving node records what each peer
  last showed on its whitelist row (capabilities, version, when). The readiness report reads those observations.
- `ISyncProtocolPolicy` decides what a node declares and accepts: protocol 3 before the switch, 4 after. Before the
  switch any peer declaring 3 or more is accepted; after it, a peer declaring 4, or 3 with the capability (a 2.6 node
  that has not pulled the activation yet: it must be able to, or the switch would deadlock). A 2.5 node gets 426 at
  authenticate and, on its side, never pulls from a node declaring 4: the two are cut off both ways, as intended.

### The full Android app

The full Android app (2.6.x) syncs through the same `SyncClient` as every node, so it needs nothing of its own for encrypted metadata: it declares protocol 3 until
it has applied the activation and 4 after, always with `metadata-envelope-v1`, and sends its version (the repo `VERSION`, as `AssemblyInformationalVersion`) at
authenticate and in `report-position`. The node shows it on the readiness report of the Metadata encryption page (Admin) next to what the phone last declared. After the
activation the phone opens sealed events with the keys of its unlock, and keeps what it cannot open yet while it is locked, like any full node (see "Held events"
below). `AndroidFullAppWiringTests` keeps the app wired to the shared composition (`AddSync()`), since the app itself cannot be built by a test project.

### An address with no sync server

A peer's address can answer and still have no sync server behind it: a router or a web server answers 404 (or 405, 410, a redirect) for `/api/sync/identity`,
or answers 200 with a web page or the JSON of another service. `SyncAddress.ReadIdentityAsync` (used by `SyncClient` and by the screens that check an
address) says so with `NoSyncServerException`: "No sync server at this address: it answered 404 Not Found. Check the address of this device." The text never
names the address (it may carry a user name or a token; the screen that asked knows which address it asked about). A shut door (401, 403), a server in trouble
(502, 504, the maintenance 503), a captive portal (511), a host that does not answer in time and no connection at all keep their own words: those are servers or
absent peers, not wrong addresses.

- A redirect is "no sync server", not "no answer": the pinned handler every sync client is built on (`SpkiPinGuardHandler`) never follows one and says so with a
  3xx `HttpRequestException`, which the identity read turns into the same finding as a 3xx answered to a plain client (and its text names neither address).
- The identity page is read as a bounded stream: the headers first (a declared length over 64 KB ends it), then at most 64 KB within ten seconds. An endless or a
  trickling body costs neither memory nor a hung screen; a body that is too big is "no sync server", one that does not arrive in time is "no answer".
- The scheduler's cycle result carries each peer that was not served (`SyncCycleResult.PeerFailures`, each with the peer's name and a reason without
  addresses or keys); `Problem` is the cycle's own error or those reasons joined, and is null only when every peer with an address was reached. A wrong address
  is paused like an absent peer (one warning per streak, growing pauses), and the cycles in which it is left alone still report it.
- **A peer that is too old is a failure, not "nothing to do".** A peer on a protocol this node no longer syncs with (below 3, or - once this node has applied the
  metadata activation - 3 without the `metadata-envelope-v1` capability) used to end the session quietly: the phone's heartbeat said "ok (applied 0)" and the
  contact log "answered". It now throws `PeerIncompatibleException` ("it runs an older version (protocol 3) than this device syncs with: upgrade it"), which reaches
  `PeerFailures`, the contact log and the check of a peer like any other failure, is paused with a growing pause (one warning per streak) and is asked again at
  once when the peer is changed or checked.
- The contact log shows the same sentence as the reason a node "is not answering": "no sync server at this address: it answered 404 Not Found".
- The Android app's background status reads "error: Laptop: no sync server at this address: it answered 404 Not Found" where it used to read "ok (applied 0)";
  Sync now on the Status page says the same in its pop-up.

### Changing a peer's address

There is one writer of a peer's address: `PeerAddressService` (`libs/BeeMemoryBank.Sync`), called by "Change node address" on the Trusted nodes page
(`PUT /api/whitelist/{nodeId}/address`) and by "Edit URL" on the phone's Status page. The generic `PUT /api/whitelist/{nodeId}` no longer takes `apiAddress`
(it answers 400 and points at `/address`; renaming still works). The route is superadmin, **not an agent** (an agent owned by a superadmin is a superadmin, and
used to be able to move a peer), and needs the master password; the phone is its owner's own app and asks nothing more. In this order:

1. The peer exists, is active and is not this node.
2. **The policy** (`PeerAddressPolicy`) accepts the address and makes it canonical (lower-case scheme and host, default port and trailing slash dropped, `https://`
   added when no scheme was typed). Nothing is sent anywhere before this. Refused, with a fixed sentence that does not quote what was typed: another scheme than
   http or https, a user name or password in the address, a `?` or `#` part, an empty host, an unspecified address (`0.0.0.0`, `::`), a link-local address
   (`169.254.0.0/16`, `fe80::/10`, which is where the cloud metadata services live) and the names of those services - the same addresses written as numbers
   included. **Loopback and private LAN addresses are accepted**: nodes live on LANs, and the tests of a setup use loopback.
3. The same canonical address as the row has is a **no-op**: nothing is probed, published, audited or reset.
4. No other active peer has it.
5. The address is probed with a client that follows no redirect (the pinned handler, named `bmb-address-probe`), and a sync server must answer there with this
   node id **and the public key on record** (compared in constant time; the key never changes through an address change). Another id, another key, no sync
   server and no answer at all are refused with their own sentence. The phone may save an address that does not answer after its owner confirmed it; the first
   session that reaches it checks who answers.
6. The `whitelist_update` event is logged first and the row written with the version it minted; the loop is told (`IPeerStateResetter.PeerChanged`: the failure
   streak, the pause, the closed window and the contact record of the old address are forgotten and a cycle is signalled) and the other nodes are told by the
   event. An address change that arrives from another node does the same when it is applied.
7. One audit line (`peer_address_changed`) says who, which peer, and the old and new address as 12-character fingerprints of `host:port` - never the address.

**A node without a superadmin's right.** Every node refuses a `whitelist_add`, `whitelist_update` or `whitelist_revoke` from a node
it does not mark as superadmin. A node learns how it is seen from `GET /api/sync/my-standing`; while some peer says no and none says
yes (`OwnAdminRights`), it does not make a change nobody would take: renaming, the admin flag, ownership and "called by blind copies"
answer `409` with a sentence that says to make the change on an administrator device; an address change is kept on this device only
(no event, the row keeps its versions, so an administrator's later change wins) and the answer says so; and whitelist events the node
logged earlier are not sent or served to a peer that refuses them, so they hold no queue. Such a node takes no new device in (a
join, a blind copy paired or invited), moves no accounts, backfills no revokes and neither starts nor continues the removal of a
person: each answers `409` with the same sentence. A removal already open there waits until the right is back and says
why on its page; no step of it moves meanwhile, whatever asked for it (the check of a shared server is noted and nothing
follows from it). An interrupted
confirmation of an invitation is not finished meanwhile (one audit line says why); one that runs out takes its device out on that
node only. Removing a device there cuts it off on that node only, publishes nothing and says so; the row keeps the
version of its membership, so an administrator adding the device again brings it back.

The sync client also compares the key a peer states against the key on record on every session (`PeerKeyMismatchException`), not only the node id: the id is a
claim, the key is what the network knows the node by.

**Every other place that writes an address uses the same rule.** A running node writes a peer's row in exactly three methods of `PeerAddressService`, which share the
steps above (the policy first - a refused address writes and announces nothing; the key on record never changes; the event is logged first with the address the row stores
and the row carries its version; a repeat that changes nothing writes nothing; the loop is told when the place or the pairing moved; a moved place or pairing is audited
with fingerprints): `ChangeAsync` (a person changes the address, probed), `ApplyProofAsync` (an existing peer proved itself some other way: a re-join with the master
password, the hub pairing whose probe read the key, a blind node paired again from its code) and `AdmitAsync` (a new row: a join, a blind node added). A replicated
`whitelist_add` / `whitelist_update` is applied in two named methods of the event applier with the same policy, the last-writer-wins version rule, the key never replaced
and the loop's reset. The remaining writers build rows from an authoritative source that carries its own versions - the host's answer to a join, a restore or a seed's
manifest, a backup, the phone's replica - and take the address through `PeerAddressPolicy.ForStorage` (the canonical form, or nothing). A join or a pair code with a
refused address is a 400 before any request is built from it or any row is written. `PeerAddressWritersInventoryTests` names the METHOD of every assignment of an
address in the production sources, with the reason it may (`docs/design/peer-address-writers.golden.txt` lists the files): a new writer fails it until it is reviewed
against these rules.

**Dialling a name.** A literal address is judged when it is typed; a **name** (`https://169.254.169.254.nip.io`) passes that and then resolves to whatever its DNS
says. So every HTTP client that dials a peer or the other computer of a join - the sync client, the address probe, the restore client, the join client of a typed
address, the one pinned by a join code, and the named clients (`no-redirect` for a join without a code, `probe-relay` with the public-only rule for reachability probes, and
`remote-account` for mirrors) - connects through `PeerSocketConnector`
(in the Crypto assembly, so that the phones' join code path has it too; `PeerHttp.NoRedirectHandler`, `SpkiPin.CreatePinnedHandler` and `JoinHttp.CreateClient` are the
factories): it resolves the host
itself, refuses if **any** answer is an address a node may not call (unspecified, link-local, the cloud metadata addresses, multicast), connects only to the addresses
it has just checked, and checks the address it ended up connected to, so a name that resolves differently the second time cannot move a connection. No system proxy is
used (a proxy would resolve and connect for this node, and the check would judge the proxy). Loopback and private LAN addresses are allowed for peers, joins and mirrors
(see the policy table in `docs/internet-access.md`). The hub probe uses the same connector with its stricter rule (it also refuses loopback). `PeerHttpArchitectureTests` fails
for a handler that is built without the connector unless the place is listed with the reason it never dials a peer (an S3 backup target, the node's own front on loopback).
The model providers' clients (`ProviderEgress`), the chat image fetch (`ChatEndpoints.Attachments.cs`), and `probe-relay` open their sockets through the same connector with
the public-addresses-only rule (`HostAddressPolicy.IsPublic`, except providers marked local; docs/ai-providers.md).

**What a failure says.** A screen, an API answer, a status or a Warning says what *kind* of failure it was and never the words of the other side or of the stack:
`PeerContactLog.Describe` for a failed call (no answer, refused, timed out, a certificate that was not accepted, a closed door, an answer that cannot be read) and
`FailureText.Say` for everything else (a failure this code threw to be read says its own sentence; the rest is told as a kind). An answer's reason phrase and body are
never read for a message (a join door's refusal is told by its status), a pair code and a join code are checked by the address policy before use, and a blind node
refuses a seed with a typed code whose sentence is fixed (`BlindSeedRefusal`). A warning about an unreachable peer says the kind of failure and the exception's type,
the node's LAN status, the blind job detail and the web pages' error lines use `FailureText.Say`, and the phone apps' generic busy helper shows
`FailureText.Story`: the whole text of a failure of local work (a disk, a database, a file), and only the kind of failure for HTTP, socket, TLS, JSON, timeout and the
typed peer refusals, told apart by the type of the exception. `NetworkFailureTextArchitectureTests` reads the networking projects and fails for an exception's message
inside a log call, in a status member, or in the text a person reads, unless the place is listed with the reason it is local work. `ExceptionTextSitesInventoryTests` (`docs/design/exception-text-sites.golden.txt`) lists every file that
uses an exception's message and fails when a new one appears, and nothing may read a `ReasonPhrase`. The blind apps' shared core has the same rule in one formatter, `BlindFailureText`: it is applied where a
failure is *recorded* (the log line, the stored last failure, the job outcome, a card's problem), and what an earlier version stored is not shown when it is read back (a stored line without the stamp of this version keeps its time and kind and shows a fixed sentence)
([blind-node/FAILURE-TEXT.md](blind-node/FAILURE-TEXT.md), which also says what this rule does not cover: a head's own catch, a log that is explicitly diagnostic).

### Sending and receiving sealed events

- After the switch `EventLogger` seals every content event with the newest metadata key this node can open and writes
  protocol 4. Without such a key it refuses the write instead of writing in clear.
- A full node opens a sealed event and runs every check on the opened view as before (signature on the outer event,
  hard-delete gate, path checks, replay shield, superadmin gate on the inner type). The row it stores is the original
  outer event, which it relays byte for byte; its own activity views read the local columns `local_type`,
  `local_article_id` and `entity_id`, which are never served.
- A blind host (the Docker blind node, a phone, a desktop blind copy) never opens anything: it stores sealed events as
  relayed and, once activated, drops content offered in clear.
- **Stragglers.** A 2.6 node that wrote content before it pulled the activation wrote it in clear and signed it; full
  nodes apply it as usual and ask for an early baseline (`late_protocol3`). No full node serves or pushes protocol-1..3
  content to a blind peer after the switch: `GET /api/sync/events` leaves such rows out and fills the page
  with the rows the requester may have (it reads on until the page is full or the log ends, so a client that follows
  its cursor never stalls on a left-out row), and the push loop passes over them as if accepted. A blind copy gets content only sealed or
  inside a baseline.
- **Blobs.** A sealed event lists the hashes of the blobs it needs in its envelope, so blob transport ships them
  without opening anything (`BlobReferences`).

### Held events: received and applied

A full node that cannot apply a sealed content event yet stores it as **held** (`tbl_event.apply_state = 1`, migration
038) with a reason: `locked` (the vault is locked), `key` (its metadata key is not openable here yet) or `order` (an
earlier row is held: content applies in log order, clear stragglers included). Control events never wait.

- *Received* covers held rows: the pull cursor, `report-position` and the push answer's `LastAppliedSequence` move over
  them, and `GET /api/sync/events` serves them like any other row, so a locked node is a relay. *Applied* is
  `MIN(held sequence) - 1`, or the head when nothing is held.
- **The drain** (`HeldEventDrainService`) applies held rows in sequence order, exactly once: after every unlock (chained
  after the DEK rotation retry, so a key of a rotation accepted at unlock opens first), when a `metadata_key_set` arrives,
  and every 5 minutes while unlocked rows wait. It stops when the vault locks, and at a `restore_network` row whose
  restore is still pending, downloading or applying, so that content received after a restore is applied after it. A
  `key` hold whose key no `metadata_key_set` named within 30 days becomes state 3 ("unknown metadata key"); a row that
  does not open with the key it names, or that a handler refuses for good, also becomes state 3 — it was relayed and
  stays in the log, never applied.
- A held row keeps the originator's superadmin flag as it was at receipt: a revocation that arrived and applied while
  the node was locked does not make it reject content an unlocked node had already applied.
- **Refused while anything is held**, with a message saying to unlock and wait: compaction, a DEK rotation proposal, a
  network restore, the metadata switch (and, on the hosts that produce them, baselines and join snapshots).
- **Status.** `GET /api/sync/status` has `held: { count, locked, key, order, oldest_at, applied_through_seq, head_seq,
  quarantined_after_receipt, warning, message }`; `bmb status` prints a `Held:` line; the Web layout shows "N changes
  wait to be applied". It warns when more than 100,000 rows are held or the oldest is older than 7 days.

### Metadata keys and DEK rotation

The switch creates key generation 1. On an activated network every DEK rotation makes its initiator create the next
generation under the new DEK (`metadata_key_set`) and ask for an early baseline (`key_rotation`); peers create nothing.
A node the rotation left out cannot open the new generation, so it cannot read metadata written afterwards. A node
that has not accepted the rotation yet holds events sealed under the new key (`key`) until it does.

The new generation is part of the rotation, not an afterthought. The transaction that swaps the DEK also inserts the next
`tbl_metadata_key` row (wrapped under the new DEK) and a durable marker (`tbl_migration_marker`, key
`mek_publish_pending`), so there is never a committed new DEK without its metadata key. Right after the commit one more
transaction appends the `metadata_key_set` event and deletes the marker. If that does not succeed (a failed write, a
crash) the rotation is **not** complete: its progress stays `Completing`, the completion record waits, the step is
retried every minute and at every unlock, and meanwhile this node refuses to write sealed metadata (HTTP 503, code
`metadata_key_publish_pending`, `Retry-After: 60`, on every route that writes articles, comments, folders, media, tags or
purges) rather than seal with a generation the node left out can still open. A refused write changes nothing: the check
comes before the first change. A write that is already running when a rotation starts is finished first; the rotation
waits for it (and gives up, changing nothing, if it does not end within two minutes), so nothing is ever appended under
the old key after the new DEK is in place. What the rotation still has to finish after its commit (the completion audit
line, the `Completed` step, the compaction) is recorded in the same transaction as the commit and finished from that
record, also after a restart and after a failure. A second rotation is refused (409) until the marker is gone and the
previous rotation is finished.

## Switching Metadata Encryption On

An operator guide. The switch is **one way**: there is no off switch.

1. **Update every device** to 2.6.0 or newer — servers, desktops, phones, the Docker blind node, desktop blind copies —
   and let each one sync once, so this node sees that it is ready. Update the devices that are already paired: a 2.5
   node that joins a 2.6 node afterwards, and a 2.5 Docker blind node that a 2.6 full node tries to seed, are refused with
   "upgrade this node first" (the snapshot or package carries schema 39; 2.5.2 stops at 36 — the rule every release that adds a
   migration has), while a pair that was already syncing keeps syncing at protocol 3 during the upgrade.
2. **Check readiness**: Admin → *Metadata encryption* → *Ask every device now*, or `bmb sync readiness`
   (`GET /api/sync/readiness`). Every active device is `ready`, `not_capable` (it runs an older version), `stale` (not
   seen for more than 14 days) or `unknown` (never seen by this node or a device it asked). The switch is refused while
   anything blocks it: a device that is not ready, this node being locked, a device that does not see this node as a
   superadmin, a DEK rotation in progress, changes held on this node, or the switch already being on. A device you no
   longer use: revoke it, it then no longer counts.
3. **Take a fresh backup of this node and keep it offline if you want one.** It holds your titles in clear. There is no way back from the node:
   the switch cannot be undone, and the node never restores a backup that is not encrypted (2.6.2).
4. **Switch it on**: on the Admin → Metadata encryption page tick "I took a fresh backup", enter the master password and confirm; or
   `bmb sync activate --yes` (it asks for the master password, or reads it with `--password-stdin`). The API is
   `POST /api/sync/activation` `{ "password": ... }`: superadmin, never an agent; the password is checked, the vault is
   not unlocked by it; 409 lists the blockers. This node creates key generation 1, writes the activation, declares
   protocol 4 and seals what it writes from that moment; the audit log records `metadata_activated`. Every other device
   switches as it syncs: it pulls the key and the activation. A device still on 2.5 is refused (426) until it is
   updated.
5. **Afterwards**: blind copies take an encrypted (format 2) baseline and purge the readable content they held; a
   2.5 binary must not be started on an activated volume (unsupported: it cannot read sealed events, and its peers
   refuse it).

**Rollback** means restoring the backup taken in step 3 (a network restore, or rebuilding the network from it) and
losing every change made since the switch. There is no deactivation event.

**Retiring readable copies.** The switch protects what travels and what blind copies keep from then on; it does not
reach copies made before it. Old backups and snapshots of full nodes, restic snapshots of the blind node made before
its first encrypted baseline, and a blind node's database kept aside by an earlier reseed (listed as `legacy_copies` in
its status) still hold titles in clear: delete them, or keep them as carefully as the backup of step 3, once the
network runs encrypted. A full node's own database keeps titles in clear by design (it shows and searches them).

## Invitations to a blind copy (2.7)

A blind copy on a friend's device (Android, iPhone, Windows, macOS) is added by an **invitation** the owner makes on the full node the copy will call
(the *hub*, ADR 0007), instead of the two codes that pairing a phone needs. It is a **one-time invitation, not an encrypted message**: the only thing the
owner and the friend share is the string, so a key inside it would protect nothing. What protects it:

- it expires (15, 30 or 60 minutes; 30 by default) by the hub's clock, and the first redemption burns it (one conditional `UPDATE`, exactly one winner);
- it names the hub's identity key and how to trust its TLS endpoint (the pin, or the system's certificate chain), so a device calls only the node the owner meant;
- it carries no vault password, no master key and no reusable sync token (it does carry the hub's public key and a one-time secret);
- **no content and no usable key of the mesh reaches the device before the owner confirms.** The device shows a six-character *match code*, the owner's page shows the same code, the friend
  reads it out, and the owner confirms with the master password. What the hub already has by then is what the device sent when it asked: its identity and the key for its own backup (see "What the hub keeps").

### The string

`bmb-invite:?v=1&a=<https origin>&n=<hub node id>&t=pin|public-ca&s=<pin, pin mode only>&k=<hub Ed25519 key>&i=<invite id>&x=<secret>&e=<expiry, unix seconds>&d=<name shown>&g=<signature>`

Keys, ids, the pin, the secret and the signature are base64url (invite id 16 bytes, secret 32, signature 64). The parser (`BlindInvitation.TryParse`, `libs/BeeMemoryBank.Core/Models`) is as
strict as the call code's: an unknown version or trust mode, an unknown or repeated field, a wrong length, a control character, an address that is not `https://host[:port]`
or names a place a node may not call (`PeerNetworkRules`), a pin next to `public-ca`, a hub that is a blind node, or a `g` that is **missing** or does not verify refuses the whole
string. A string is at most 2 048 characters.

**`g` is required, and it is what binds the address to the hub's key.** It is the hub's Ed25519 signature, by the key `k` of the same string, over the label `bmb-invite-v1` (which
carries the version) and every other field in a fixed order: address, hub node id, trust, pin, hub key, invitation id, the SHA-256 of the secret (a signature over the secret itself
would be a second place it travels to; the hash of 32 random bytes tells nobody the secret), expiry and name (`BlindInvitation.SigningInput`). A device that gets a string with any of
them changed, cut, or spliced from two refuses it before it sends anything. What `g` does **not** say is who made the string: anyone can write a whole invitation of their own, with
their own hub and key, and a device that takes it joins *their* mesh - and gives them nothing of the owner's invitation, whose secret was never in their string. That is the limit of a
one-time capability that is not an encrypted message, and it is why the friend should paste only what the owner sent. The device's identity probe of the address (`GET
/api/sync/identity` must answer the invitation's node id and key) is a **sanity check** that the computer at that address is the one meant; it is `g`, not the probe, that ties the
address to the key, and TLS (the pin, or the system's chain for the name) that tells the device it is talking to that address.

The hub **always** signs: `BlindInviteService.IssueAsync` makes the invitation through `BlindInvitation.CreateSigned`, which verifies its own signature against the key it names, and a
node that cannot sign (the identity key is not available in this mode, or the signer signs with another key) issues nothing, writes no row and says so (503 "This node cannot sign an
invitation with its identity key now"). `BlindInvitation.ToString()` is **redacted** (`...&x=<redacted>`): the framework formats an object by it wherever it is interpolated, logged or
put in an exception. `ToWireText()` is the one formatter that writes the secret, used for the API's answer and the QR code and nowhere else.

### The match code

`SHA-256("bmb-invite-match-v1" | inviteId | nodeId | publicKey)`, the first 30 bits in Crockford base32, written `K7F-2QX`. The inputs are fixed-size and joined as they
are: the label in UTF-8, the 16 id bytes, the node id as its 36-character lower-case text in UTF-8, the 32 key bytes. Both sides compute it; neither sends it as proof.

### The routes

| Route | Who | What |
|---|---|---|
| `POST /api/blind-nodes/invites` | owner (internal key, superadmin) | make an invitation: label, name shown, lifetime, address; the node first calls its own address like a blind copy will (`HubTrustProbe`: system chain first, else the key it presents; with `BMB_PUBLIC_TLS_SPKI` set it must match) and the answer must be *this* node (id and key). A failed probe names the reason and makes nothing; an address that is a literal of this machine, a link-local or a cloud-metadata address is refused at once. At most 20 open invitations (the cap is enforced by the insert itself, so concurrent requests cannot pass it). The answer carries `Cache-Control: no-store` and `Pragma: no-cache`: it holds the one-time string. |
| `GET /api/blind-nodes/invites` / `.../defaults` | owner | the list (never the secret, never a key; the match code once a device redeemed) / what the form starts from (`BMB_PUBLIC_ADDRESS`, this node's name) |
| `POST /api/blind-nodes/invites/{id}/confirm` | owner | master password again, single-flight; the pre-flight (`BlindPreflight`), then the row becomes `confirming`, then the enrolment of a paired phone: `whitelist_add` of a plain peer (display name: the owner's label, else "<device> (invited)", cut to the 64 characters a peer's name may have) and the backup key sealed as `android-backup:<id>`, signed by this node, then the row becomes `confirmed`. Confirming an invitation that is already confirmed is the same success (a lost answer, a double click) |
| `POST /api/blind-nodes/invites/{id}/refuse`, `DELETE .../{id}` | owner | refuse a redemption / withdraw an invitation nobody redeemed. All six management routes are internal key + superadmin + **not an agent** (an agent owned by a superadmin is refused with 403); a test walks the endpoint table and calls every route under the group with an agent's key |
| `POST /api/sync/invite/redeem` | the device, no credential but the invitation | strict JSON body, at most 8 KB: `inviteId, secret, nodeId, publicKey, displayName, platform, appVersion, protocol, proof` and **exactly one of** `backupKey` (an app copy) or `pairCode` (a server blind node, see "A server blind node joins"). 202 `{state:"awaiting", matchCode, sourceName, confirmBy}`; 410 `invite_not_valid` for everything that is not a valid invitation (unknown, expired, used by another device, withdrawn, a wrong secret: one answer); 409 `device_known_under_other_key`; 400 for a body or proof that is not right; 429; 503 `locked` |
| `POST /api/sync/invite/status` | the device | `inviteId, nodeId, at, signature` → `{state: awaiting | confirmed | refused | expired}`; 410 for anything else. The answer carries the HTTP `Date` header: the device compares it with its own clock before it reads a 410 as "not valid" (a device more than 5 minutes off says so on its card and asks again, instead of concluding) |

The two public routes are under `/api/sync/`, so no documented proxy recipe changes (`docs/internet-access.md`), and each is listed in `PublicSurface`. They answer 404 on a
node older than 2.7.

`proof` is the device's Ed25519 signature, with the key it registers, over `bmb-invite-redeem-v1\n{inviteId}\n{hubNodeId}\n{nodeId}\n{publicKey}\n{SHA-256(backupKey)}` (ids and
keys base64url, node ids in lower-case `D` form): nobody can enrol another device's key, and naming the hub stops a redemption from being replayed at another node. The
status signature covers `bmb-invite-status-v1\n{inviteId}\n{nodeId}\n{at}`; `at` (unix seconds) must be within 10 minutes of the hub's clock. The proof is checked before
any row is read, so a bad proof says nothing about which invitations exist.

### A server blind node joins (2.7, `bmb blind join`)

A server blind node (Docker, service) redeems an invitation too, but it has no backup key to send and it must be seeded by the full node, so it sends **its pair code** (`BMBBLIND1.` + base64url JSON,
at most 1 500 characters) in the optional member `pairCode` INSTEAD OF `backupKey`; exactly one of the two is present. The proof is the node's signature over
`bmb-invite-redeem-server-v1\n{inviteId}\n{hubNodeId}\n{nodeId}\n{publicKey}\n{SHA-256(UTF-8 of the pair code)}` - a label of its own, so a signature made for one kind of redemption can never be read as the other's.
The hub refuses (400, nothing written) a pair code that is not a blind pair code or that names another node id or key than the one that signed. The code goes into the row under the master DEK
(AES-GCM, AAD `bmb-invite-pair-code-v1:{inviteId}`, column `pair_code_enc`, row `kind = 'server'`; migration 042), and the same trigger that clears the backup key clears it in every final state. A repeat of the
redemption by the same node replaces the stored code (the node may have begun again with a fresh one); a node that asks as the other kind gets the generic 410. The node writes its own record and keeps its pairing secret before it sends the request (the hub commits a redemption before it answers, and the answer can get lost), so a lost answer is resolved by the same redemption again - answered by the same answer - or by the node's signed status question, never by a second redemption.

**How the body evolves.** A member is added only as an optional one; the invitation text stays `v=1` and the sync protocol number is not bumped (an invitation is a bearer capability and carries no feature list).
A hub that does not know a member refuses the WHOLE body: that is how a full node older than this feature "refuses cleanly", and why a sender of the new member reads 400 (or 404 from a pre-2.7 hub) as
"upgrade the full node first". A change in what a member MEANS is not an addition: it needs a new invitation version.

The owner's Confirm for such a row does not enrol a device. After the pre-flight (nothing is written; an active peer under that id, or a pair code that no longer opens, is a 409 and the row stays `redeemed`) the row
becomes `confirming`, and then `BlindNodeManager.AddAsync` runs with the stored code: identity check, pre-flight, `whitelist_add` (with the node's pin), the seed, the push position. Then the row becomes
`confirmed`. A seed that fails leaves the row `confirming` with a 409 that names the KIND of failure; the reconciler repeats the step every minute. The repeat is safe: a node that already got the seed (the push
position is newer than the row's `confirming_at`) is not seeded again, and a node that is in the whitelist but whose code is spent (the seed was applied, the answer was lost) is reached through the trust the
seed gave this computer (a reseed). An undo (the owner's 72 hours ran out, the pre-flight fails) revokes the active entry of that node, which only this confirmation could have put there. The pair code's
secret lives 73 hours on the node (the owner's 72 and one more), is cleared when the node learns that the join was refused or expired, and is spent by the seed.

The old pairing and this one exclude each other: `POST /api/blind-nodes/` with a pair code of a node whose server invitation waits (`redeemed` or `confirming`) is refused with 409 ("confirm or refuse the
invitation instead"), and the node itself refuses to show its pair code while its join waits, and to join when it already holds a seed.

### What the hub keeps

`tbl_blind_invite` (migrations 041 and 042): local to the node, **never replicated, never in a join snapshot, a blind package or a baseline** (`SnapshotTables.Replicated` is an
allow-list; a snapshot empties it). The secret is stored only as its SHA-256 and compared in constant time. The device's backup key (the owner may need it to restore
from the device's backup) arrives with the redemption and waits **encrypted under the master DEK** (AES-GCM, bound to the invitation's id) until the owner decides;
a trigger on the table clears it in every final state, whatever code moved the row, so a redemption needs an unlocked node (503 `locked` otherwise; the app retries
until the invitation expires). If the master key changes between the redemption and the confirmation, the stored key no longer opens: the owner refuses and makes a
new invitation.

State machine: `issued → redeemed → confirming → confirmed | refused | expired`, and `issued → expired` (ran out, or withdrawn). An issued invitation lives for its
lifetime; a redemption waits 72 hours for the owner; rows in a final state are deleted after 30 days. A repeat of the same redemption by the same device (its answer was
lost) gets the same 202 and writes nothing, but only while the row is still `redeemed` and its 72-hour window is open; after that the device uses the signed status request (below). The audit log gets a line for each step (issued, redeemed, confirmed, refused, withdrawn, expired, and `invite_confirm_undone`)
and, bounded to 30 per 10 minutes, for refused redemptions - never a secret, a key, a pin or the string itself.

**The confirmation survives a crash.** A device must never be a peer of the network for an invitation the owner did not complete, and the enrolment (`whitelist_add`,
then the seal) cannot be one transaction: it writes to the event log and to the mesh. So the row says what is going on. It becomes `confirming` **before** the first write
that makes the device a peer, and `confirmed` **after** the last. With the state the row records the **identity of the enrolment**: the id the `whitelist_add` is logged
under (`enroll_event_id`, derived from the invitation's id, so it is the same on every attempt). An active peer for a device therefore exists only while its row is
`confirming` or `confirmed`, and after any interruption the event log itself says how far the enrolment got. A crash or an error in between leaves `confirming`, and one
method, "pre-flight, then finish" (`PreflightAndFinishAsync`), takes it up again - for the reconciler (at start and every minute) **and** for the owner pressing Confirm on
a row that is already confirming, so the two cannot disagree. Finishing runs the same idempotent steps: an entry that is already an active peer is left as it is; if the
`whitelist_add` of this invitation is already in the log (a crash between the log and the local row) the retry takes its version for the local row and does **not** log a
second add; the seal is last-writer-wins per name; then the row becomes `confirmed`. When it cannot finish - the owner's 72 hours have run out, the pre-flight now fails,
the stored key no longer opens, the device's id belongs to another key, the owner revoked the device meanwhile - it **undoes** the enrolment, **by that identity**:
if the add exists in the log, a matching `whitelist_revoke` is logged (first, like every whitelist write) - also when the local row was never written, because the add may
already have reached other nodes - and the local row is revoked if it still carries that add; if the log has no such event nothing was published and nothing is revoked. An
entry the invitation did not add is never touched: a peer that was already there (the enrolment skipped it), or an entry another flow wrote after the add (a local version
newer than the add: the device was revoked, or revoked and added again). Then the row ends `expired` or `refused` with its staging key cleared. The seal
`android-backup:<id>` stays, as a disconnected paired phone's does: the protocol has no event that withdraws a sealed secret, and it holds the device's own backup key under
the master key. The clock is read again immediately before each transition (before `confirming`, and before `confirmed`: a confirmation that outlasts the owner's time is
undone, not confirmed on a stale clock). A `confirming` row cannot be refused, withdrawn or expired by the sweep.

**A locked node.** While the node is locked it authenticates nobody and serves nothing - the device sees the generic locked outcome (503 `locked`) on redeem and status - so
a `confirming` row (or any row) gives no access during the lock, however long it lasts; the reconciler needs the master key and runs at the first moment the node is unlocked
and usable (the sweeper's pass at start, then every minute). Until it has decided a `confirming` row, the status route answers `awaiting` for it - never `expired` while the peer
may still be active - and after the pass it answers `confirmed` or `expired`/`refused` truthfully. The 72-hour limit is therefore enforced by the reconciler at the first usable
moment, not by a clock running while the node is closed.

**Limits of the public routes.** In front of the body, the JSON and the signature check, a request is admitted by one of two lanes, decided from the first bytes of its body
(at most 1 KB is read; the `inviteId` member is looked for with a scan, not a parse).

- *The general lane*, for everything that does not name an invitation that is open now: the caller's own budget first - redeeming 10 per 10 minutes, status 60 per 10 minutes
  **per caller**, which is the connection's address, an IPv6 address by its /64 (one subscriber owns millions of addresses of it) - then the **process-wide budget** of the
  route: redeem 30 at once then 3 per second, status 100 then 20 per second (leave 30, 3 per second), and at most 16 / 32 / 16 requests being served at the same moment. A
  refusal is 429 (the rate) or 503 (busy) with `Retry-After`. The callers are remembered in a table of at most 10 000, and the bound is exact (the capacity decision and the
  insertion are one step). At the cap a newcomer is admitted only if callers whose 10-minute window has run out can be dropped; a caller that is still counting is **never**
  forgotten to make room, so nobody's partial budget and no ban is reset by pressure from others - the trade-off is that while the table is full of callers still counting, an
  unknown address is refused (429) until a window runs out. What can fill the table is bounded by what the shared budget lets through: a request the shared budget turns away
  gives its attempt back (it neither uses the caller's budget nor stays in the table).
- *The reserved lane*, for a request that names an invitation that is open now (issued and not run out, or redeemed or confirming and the owner's time not run out; at most 20
  of them; the set is refreshed on every change of a row and at start): a small budget **per invitation and route** - redeem 10 at once then one per two seconds, 4 at a time;
  status 30 then 2 per second, 4 at a time - and nothing else: not the per-caller table and not the general budget. A flood of requests that name ids that do not exist (all
  an attacker can send) therefore cannot starve the friend who holds a real invitation. Naming an open id is not a privilege: the id alone opens nothing (the secret, or the
  device's signature, is still needed) and a flood naming one id is bounded by that id's own small budget.

Wrong master passwords at a confirmation are limited to 5 per 5 minutes. The caller's address is the connection's: behind a reverse proxy it is the real client only where the
deployment declared the proxy in `BMB_TRUSTED_PROXIES`; otherwise every caller shares the proxy's address and its budget (a forwarded address from an undeclared sender is
ignored).

**For the device's app: a lost redeem answer.** The answer of `POST /api/sync/invite/redeem` is replayed (the same 202) only while the row is still `redeemed`. Once the owner
has moved it to `confirming` or `confirmed`, a repeated redeem gets the generic not-valid answer (410). So an app that did not receive its 202 must not rely on redeem retry
forever: when a redeem retry answers 410 it falls back to its signed status request (`POST /api/sync/invite/status`), which answers `awaiting` / `confirmed` / `refused` /
`expired` for the device that redeemed (and 410 for anything else, including a device whose clock is more than ten minutes off).

**A refusal costs what an acceptance of the same kind costs.** An unknown invitation is hashed and compared in constant time like a known one (against a fixed hash), and a
status request for an unknown invitation is verified like one for a known invitation (against a fixed key that signed nothing), so the time to answer does not say which
invitations exist.

### Paused, and removed by the device's owner

A blind copy whose owner's limits (a daily traffic or request limit, a storage limit) or switch stop it goes quiet on purpose, and quiet looks like "silent" (a lost
phone, a dead battery). So the copy says so, with two **additive** query fields on `POST /api/sync/report-position` (the open node's handler and the closed sealed node's
relay, which answers the same route):

`...&paused=<reason>&pausedUntil=<time>`

- `paused` is one of `traffic`, `requests`, `disk`, `device-traffic`, `device-disk`, `paused-by-you`; any other word is read as `other` (a closed set: nothing a peer
  writes reaches a screen as it came). A copy sends nothing while the reason is the network or the battery: the person said not to use that network.
- `pausedUntil` is an ISO 8601 time. The apps send it in UTC (`2026-10-22T00:00:00Z`) and the hub tells it in UTC; a time with the device's own offset
  (`2026-10-22T00:00:00+03:00`) would let the hub say "00:00 device time", but no app of this release sends one.
  A time that is not an instant, more than a day in the past or more than a week ahead is left out; the pause stays.
- Only a **blind copy** is shown as paused (the fields of any other peer are ignored). A report without `paused` ends the pause, so a copy from before 2.7 is never paused.
- It is kept in `PeerContactLog` (memory only: a restart forgets it, like the platform and the version) and counts for **7 days** from the report
  (`PeerPauseReport.Fresh`); then the copy is judged on its contact again.

The hub words it itself: *"Paused by the device's owner: daily traffic limit (until 21:00 UTC)"*, on the Blind nodes page and on the network map's card of the
node (`pausedText` of `DeliveryNodeStatus` / `NetworkNode`). `BlindAlarmService` has a kind `paused`: while the last report is fresh it **replaces `silent`** for that node
(a banner, never a notification); every other alarm (an old protocol, a stale baseline) is judged as before.

**A server blind node's own cap is different.** A listening server blind node can be paused by the person who hosts it. Its data routes answer `503` with `X-BMB-Paused: disk` or `X-BMB-Paused: traffic`, a short JSON reason and `Retry-After` (one hour for storage; the next local midnight for traffic). A node whose room is only held by other transfers in flight answers `X-BMB-Paused: busy` with a `Retry-After` of a minute: that is not a limit anybody set, and the card says *"Busy with other transfers right now; asked again in about a minute"*, not that the owner paused it. A current full node turns that answer from a push into a `PeerPausedException`: it records one pause episode, retries at the named time or within an hour, does not grow its unreachable-peer back-off, and words the card *"Paused by the blind node's owner: storage limit"* or *"daily traffic limit"*. The peer answered, so this is neither an alarm nor a notification. An older full node sees an ordinary 503 and backs off normally. How the node's two limits hold (reservations, the lifetime of a request, the stored size of a seed, the per-address limit on wrong restore codes) is recorded in [docs/blind-node/README.md](blind-node/README.md#limits-of-a-server-blind-node-27).

`POST /api/sync/leave` (a blind copy's sync token; listed in `PublicSurface`; a full-node route, the blind host does not answer it) is the device's goodbye when its owner
removes the copy from the device. The hub notes it in memory and writes one audit line, and the Blind nodes page and the network map say *"removed from the device by its
owner"* with a **Revoke** button: the hub cannot revoke by itself, only an event of a superadmin can. 204 for a blind copy, repeated or not; 401 without a token;
404 for a peer that is not blind. A device that signs in again has not left (the note is cleared).

### What the device does

The app side is `BlindAccountHost` (`libs/BeeMemoryBank.Blind.AppCore`, `docs/blind-node/ACCOUNTS.md`, "Adding an account from an invitation"): it reads the string, makes the account's own identity, **probes
`GET /api/sync/identity` before it sends any secret** (the node id and the key must be the invitation's, through the client the invitation's trust selects), redeems, shows the
match code and asks the status every 15 seconds while its screen is open and at its scheduler's passes after that. On `confirmed` it keeps a call code built from the invitation, so
that the first load, the pull and the backups are the old pairing's. A 429 or a 503 is waited out (`Retry-After`, a growing back-off bounded by the invitation), a 410 ends the
add with one sentence, a 404 says the node is older than 2.7 and never falls back to the old way by itself. A 401 or 403 to a sync round, a first load, a baseline update or a backup is remembered once (with its time, in the account's own state) and the account goes on asking at its normal rhythm, saying "The source refused this device once; asking again."; a **second** one that comes after at least one normal retry interval (15 minutes, not in the same burst) and within 24 hours is shown as
"removed by the owner" and not retried (the copy and its keys stay until the person removes the account; Reconnect, in the apps worded "Try again", puts a healthy copy back, for example after a proxy or firewall in front of the source refused twice). A contact that goes through (a finished sync round, a finished first load, a baseline check the node answered with 304 or a newer baseline) forgets the first refusal, a refusal that reaches an account already removed is not remembered, and one older than 24 hours is a first one again; removing the account sends `POST /api/sync/leave` first.

### Older nodes, and the schema number

**The whitelist and 2.7.5 nodes (migration 045).** The whitelist events did not change: same members, same
signature, so 2.7.5 and this version sync in both directions as before. A 2.7.5 node keeps its own rule, one
version per row. It still keeps a peer that a newer crossing update outranked the revoke of, and it still
drops a demotion for a crossing rename that arrived first. While such a node holds a peer as a superadmin
that the others demoted, it applies that peer's cluster-state events alone. Nodes of this version agree
among themselves whatever an older node sends them, in any order. A node of this version joins a 2.7.5 host:
it writes the host's peers with their fields undated, and if that host's row had diverged, the update the
joiner pulls afterwards puts it right. A 2.7.5 node cannot join a node of this version (it refuses the
snapshot of schema 44 or 45, as it already did with 44); its join answer type ignores `versions` and
`revokedPeers` all the same. Rows built from a source with one version per row (a blind package, a phone's
replica, a recovery restore) keep membership at that version: on such a node a revoke that a newer
update crossed before the package was built is still refused, as in 2.7.5, until a newer event. Update
every node to end the divergence for good; an admin can revoke or demote again on a node that kept the
older answer. Migration 045 ships in the same release as 044 (2.8.0), so it adds no upgrade step: a 2.7.5
node cannot take a snapshot, a join archive or a blind package of schema 44 or 45 anyway.

No sync protocol changes. Migration 041 (the invitations) and migration 042 (the kind of an invitation and a server node's encrypted pair code, both additive) follow the 2.6.2 baseline, so a 2.7 node's snapshots, join archives and blind packages carry schema version **42**:
a 2.6.x node asked to join from one, or a 2.6.x server blind node asked to take a seed from a 2.7 hub, answers "upgrade this node first" (`SchemaMismatch`). Update
the blind nodes of a network together with its full nodes. Nothing else of a 2.6 node changes: it still receives the `whitelist_add` and the seal of a device
confirmed here, and the old pairing with two codes stays.

**A server node's join and older nodes.** The redeem request gained one optional member, `pairCode`; the strict reader of a full node that knows the invitation routes but not this member refuses the whole request (400, nothing read or written), and a pre-2.7 full node has no invitation routes (404). A 2.7 server blind node reads 400, 404 and 405 from the redemption as one case and says "upgrade the full node first"; it never falls back to the old pairing by itself. A 2.6.x server blind node has no `bmb blind join` and, below schema 42, refuses the seed of a 2.7 hub (`SchemaMismatch`) however it was attached, so it is updated together with the hub. Migration 042 changes nothing a peer sees: the columns are on the invitation table, which is never synced and is in no snapshot, package or baseline.

## Recent hardening (2026-09)

- **`tbl_whitelist` is version-stamped** (`lamport_ts`/`source_node_id`, migration 021) like every
  other replicated table, closing a hole where a node offline during a peer revocation could put
  that peer back into the mesh with its own stale `whitelist_add` on reconnect. Rows revoked before
  this migration get a narrower, permanent carve-out against a remote (not local) re-add.
- **`EntityId` is derived from already-signed fields, not trusted as a transported one.** A node
  that only relays someone else's event could otherwise rewrite `EntityId` without invalidating the
  signature — and the hard-delete gate keys on that exact field.
- **Sync quarantine now distinguishes `Permanent` failures (bad signature, malformed payload) from
  `Deferred` ones** (a precondition — the sender's whitelist entry, a blob, a rotation COMMIT — just
  hasn't arrived yet), retried on a separate, longer wall-clock budget instead of being discarded on
  the same 5-attempt counter as an actual forgery. Quarantine state is persisted (`tbl_sync_quarantine`)
  and survives a restart; `GET /api/sync/quarantine` / `DELETE /api/sync/quarantine/{eventId}` expose
  and clear it. A revoked event originator is always classified `Permanent`, never `Deferred` —
  otherwise re-adding a revoked peer inside the retry window could replay its whole pre-revocation
  backlog.
- **The replicated-table set for snapshots/joins is an explicit allow-list, not a deny-list of
  secrets** — a new table is stripped by default until deliberately added to the allow-list, closing
  a class of bug where a forgotten table (e.g. `tbl_remote_api_token`) shipped its contents to every
  joining peer.

## Accounts node and shared-node doors (2.12, ADR 0014)

Two superadmin-only control events keep shared server nodes aligned with the designated **accounts node** (`accounts_home`):

- **`accounts_home_set`** (migration `050`, replicated in `tbl_accounts_home`): designates one active `shared` full node as the network's accounts authority `(lamport_ts, source_node_id, node_id)`. Accepted only when authored by the current accounts node, when no accounts node is set yet, or after the current accounts node is revoked; the target must already be an active, non-blind, whitelisted `shared` full node (only the local setter on the accounts node flips a target from `personal` to `shared` via `whitelist_update` beforehand). Accepted changes raise `accounts_home_changed` in `node_state` and write an audit row on every node (a designation made on the node itself clears the flag there; a superadmin acknowledges it elsewhere); stale versions never overwrite newer `tbl_accounts_home` rows, and network restores merge by newest `RowVersion`. A take-over or a first designation (anything but the current accounts node's own hand-over) is refused when the target's `node_state` reports no superadmin door of its own, and deferred while it has not reported (ADR 0014). A node that designates **itself** is taken as `shared` by definition, with no prior mark needed — except that a row explicitly marked `personal` is refused, and in the window after the accounts node was revoked the self-designating node must already be marked `shared` (ADR 0014, N4).
- **`superadmin_doors_set`** (replicated as sealed mailbox envelope per shared recipient): whenever a superadmin is created, promoted, deleted, demoted, or changes password/hint on the accounts node, `SuperadminDoorsPublisher` atomically allocates the next version before building the event and checks that every active non-blind shared peer advertises `shared-doors-v1`; if any lack it, publishing is withheld and `GET /api/shared-doors/status` / Admin → Devices warns naming those blocked peers. Peers with an unusable Ed25519 public key are skipped individually without aborting valid recipients and are named in `SkippedSharedNodes`. For valid shared recipients it encrypts `{ version, issued_at, people[] }` with an X25519 ephemeral key envelope (`DekEnvelope.Build` + AES-256-GCM), binding `{version}` and the author node id via AES-GCM AAD (`bmb-superadmin-doors-v1:{version}:{authorNodeId:D}`) alongside the Ed25519-signed `SyncEvent.NodeId` (never enclosing to blind or personal nodes, and rejecting blind recipients in `list_envelopes.peers` at ingress). Non-shared nodes, blind nodes, and lists from any author other than `accounts_home` record/ignore without altering local slots.
- **Post-unlock catch-up and node state.** If a shared node receives `superadmin_doors_set` while locked, `EventApplier` stores it in `tbl_shared_doors_state` (`pending_apply = 1`) and `SessionService.TriggerPostUnlockCatchUp` invokes `ISharedDoorsApplier.ApplyPendingAsync()` on unlock. `SharedDoorsNodeStateContributor` includes `applied_doors_version`, `local_superadmin_door_count`, and `shared_doors_error` in `node_state`.
