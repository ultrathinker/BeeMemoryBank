# Deployment Guide

## Environment Variables

| Variable | Component | Description |
|---|---|---|
| `BMB_DATA_PATH` | API, CLI | Path to the data directory (database, snapshots) |
| `ASPNETCORE_URLS` | API, Web | Bind URL (e.g., `http://localhost:5300`) |
| `ASPNETCORE_ENVIRONMENT` | API, Web | Production / Development |
| `BMB_API_URL` | Web | Internal API URL (e.g., `http://localhost:5300`) |
| `BMB_MCP_URL` | Web | Optional. The MCP address the Profile page prints in the connection snippet for an AI assistant (for example `https://bee.example.com/mcp`). A bare origin gets `/mcp` appended; it must be `http://` or `https://`, with no user name, query or fragment. Normally unset: the page works the address out itself (see *AI assistants and the MCP address* below). Set it when your reverse proxy forwards `/mcp` under a name the page cannot see, or to print one fixed address whatever the page is opened from. |
| `BMB_API_PUBLISHED_PORT` | Web | Optional. The host port the API (5300) is published on, on the host's loopback. `docker-compose.reverse-proxy.yml` sets it; in `docker-compose.yml` it goes with the commented API port line. The Profile page then prints `http://127.0.0.1:<port>/mcp`, which is right for an AI assistant on the same computer. |
| `BMB_WEB_BIND` | Docker host (`.env`) | Optional, default `127.0.0.1`. The host address `docker-compose.yml` publishes the Web port on. The default keeps the login page on this computer only; `0.0.0.0` exposes it on every network interface of the host, on purpose (see below). |
| `BMB_INTERNAL_KEY` | API, Web | Shared secret for Web→API authentication. Every request from Web to API must carry this key in the `X-Internal-Key` header. **In Docker:** `docker-entrypoint.sh` auto-generates and exports the key before starting both processes — you do not need to set it manually. **From source (separate processes):** you must set it explicitly and pass the same value to both API and Web (see below). The API refuses to start in Production if the key is missing. |
| `BMB_AUDIT_RETENTION_DAYS` | API | Optional. How long to keep `tbl_audit_log` rows. Default `90`. Set to `0` to disable pruning entirely. The pruning service runs ~24 h after process start and once a day after; it skips when the session is locked (no operator present to react to anomalies) and writes a meta-audit row recording the deletion so the prune itself shows up in the audit trail. |
| `BMB_COMPACTION_KEEP_COUNT` | API | Optional. How many of the most recent events survive an event-log compaction. Default `1500`, minimum `100` (a lower value is ignored and the default used instead). This number is also how far a peer may fall behind before compacting would strand it, so it trades two things off against each other: raise it and `tbl_event` stays large but a phone that was off for a week can still resume; lower it and the log shrinks but a peer that misses a busy day has to wipe and rejoin. With ~20 active writers 1500 events is roughly a day or two. Compaction refuses outright while any peer would be stranded and names them; `acceptCuttingOffPeers` on `POST /api/admin/compact` is the deliberate override, and it logs which peers it stranded. |
| `BMB_AUTO_UNLOCK_KEY_FILE` | API | Optional, and **only a pointer**: the path of the file that holds the key of *Start unlocked after a restart* once the owner has switched that on in the app (see the section of that name below). Setting it switches nothing on: with the checkbox off the node logs *key file configured, auto-unlock is off* and never opens the file, and a key file that merely appears is ignored. Keep the file **outside** the data folder and out of every backup, and mount it read-only (a Docker secret); it must not name `<data>/server-auto-unlock.key`. The node reads it and never writes, moves or deletes it. 64 hexadecimal characters, readable by the node's user only. |
| `BMB_SEALED_INBOX_MAX_MB` | API | Optional. On an encrypted node: how many megabytes of changes and attachments a **locked** node keeps for its peers before it answers *507 Insufficient Storage* (default `2048`; it also refuses when less than 1 GiB is free on the data drive). The peers retry later, nothing is lost. See *A Locked Node Still Receives Changes* below. |
| `BMB_PROTECTED_UNLOCK_SECONDS` | API | Optional. How long the node remembers the password of a password-protected article after you unlock it, so that its page and its editor open without asking again and a save does not ask either. Default `900` (15 minutes); allowed `30` to `3600`, anything else is ignored. A short time (for example `120`) is for trying what the editor does when the time runs out: it shows "Temporarily unlocked" with the time left over the text and, when the time is out, asks for the password in a dialog on Save. This is the standard time: a person can choose another for one article (15 minutes to 8 hours, the **change** link of the strip), and that choice lasts until the article locks. |
| `BMB_TRUSTED_PROXIES` | API, Web | **Set this whenever a reverse proxy (including Docker port publishing) sits in front of the node.** Comma- or whitespace-separated IP addresses and/or CIDR networks whose `X-Forwarded-For` header is believed — e.g. `172.16.0.0/12` for the Docker bridge range. Without it every per-IP rate limit keys on the proxy's own address, so all clients share one bucket: a single anonymous caller can exhaust the sync-challenge budget and stall synchronization for the whole mesh, or the login budget for every user at once. Only one hop is trusted (`ForwardLimit = 1`), and an unparsable entry is logged and ignored rather than failing startup. Trust here is transitive — anything that can reach the port from a listed address can claim any client IP — so name the proxy or its network and nothing wider. Both processes announce what they ended up trusting on startup — `[forwarded-headers] Trusting X-Forwarded-For from: …`, or a line saying nothing is configured — so check the log after changing this rather than assuming it took. |
| `BMB_TRUST_LOOPBACK_FORWARDED_HEADERS` | API, Web | Optional, `true`/unset. Believe `X-Forwarded-For` from loopback. For a proxy sharing the host with the node (the desktop app sets this itself). Independent of `BMB_TRUSTED_PROXIES`; either or both may be set. Not sufficient under Docker — published-port traffic arrives on the bridge interface, never on loopback. |

## Upgrading to 2.14.0

2.14.0 makes folders and tags come out the same on every device. The database schema goes to 59 (migration 059). It is
additive, and there is nothing to confirm or re-issue afterwards.

### Before you update

1. **Take a snapshot of every full node** (Admin → Snapshots, `bmb snapshot create`) and keep it offline. A full node also
   copies its database to `pre-update/` in the data folder before it changes it; leave room for that copy.
2. Let the nodes sync with each other once, so that few folder changes made on the older version are still under way.
3. A node that comes from a version before 2.13 reads [Upgrading to 2.13.0](#upgrading-to-2130) first.

### Update every node

Update servers, desktops, phones and blind copies **together**. Nodes of both versions keep syncing meanwhile, but a node
of 2.13.0 or older applies folder changes its own way until it is updated: an article may show in another folder there, or
here when the older node wrote it. No article or text is lost, and nothing closed is shown.

### After the update

- The first start (or the first sign-in on an encrypted node) records the folders and articles as they stand, so nothing
  visible changes.
- Two different folders that were given one name on different devices show as "name" and "name (2)". Rename one of them, or
  move its articles, if you want one folder.
- **Phones**: a memory bank whose creation or joining was left before its database was encrypted is encrypted at the next
  sign-in from this version on. A bank that an older version left unencrypted is not converted: make sure that another
  node holds everything, then remove the app's data and connect the phone again.

## Upgrading to 2.13.0

2.13.0 is a release of repairs. The database schema goes to 58 (migrations 052 to 055, 057 and 058). Everything is
additive, and there is nothing to confirm or re-issue afterwards.

### Before you update

1. **Take a snapshot of every full node** (Admin → Snapshots, `bmb snapshot create`) and keep it offline.
2. Leave room for one more copy of the database: from this version on, a full node copies it to `pre-update/` in the
   data folder before a newer version changes it, and keeps the last two. A copy of an encrypted node opens with the
   password of its time, and what was purged since stays in it until two further updates push it out.
3. A node that comes from a version before 2.12 reads [Upgrading to 2.12.0](#upgrading-to-2120) first.

### Update every node

Update servers, desktops, phones and blind copies **together**. Nodes of both versions keep syncing meanwhile, but some
repairs hold only once every device has them: a device on 2.12 still purges a folder by its path, and an attachment that
waits for its article is lost when such a device imports a snapshot.

### After the update

- Every node rebuilds its keyword index and recomputes its vectors once, in the background. Until it is done, a search
  says that the index is catching up.
- Look through **Admin → Users**: each account now says whether it sees the whole vault or only the listed folders.
  Nobody's access has changed; accounts without any rule see the whole vault, as before.
- MCP clients that stored the number in `version` keep working if they send it back as they got it: it is an opaque
  string now.
- **Docker**: the full node runs as uid 1654. The first start hands the data volume over to that user; if the file
  system does not allow it, the container stays root and says so in its log.
- Exports made by earlier versions may still lie in `bmb-downloads` in the system's temporary folder; they can be removed.

## Upgrading to 2.12.0

2.12.0 ("People leave") changes how doors, recovery keys and removals work, adds shared server nodes and the node
identity re-key, and carries the redesigned phone apps and the self-encrypting plain node. The database schema goes to
51 (migrations 046, 047, 049, 050 and 051, all additive; the boot store of an encrypted node takes B003 and B004). Everything
below is for the administrator of a network that already runs an earlier version. **A one-person bank has nothing to do
beyond the update itself** — no review is ever asked of it, and the shared-node machinery is never offered to it.

### Before you update

1. **Take a snapshot of every full node** (Admin → Snapshots, `bmb snapshot create`) and keep it offline if you want a
   way back. Data migrations only go forward, and **there is no downgrade once a node holds a door in the new format**:
   an older program cannot open a sealed (v2) door. The snapshot taken before the update is the only way back to the
   old version (restore it, on every node you roll back).
2. A database older than 2.6 still updates to 2.6.1 first and to this version after that (this version refuses an older
   database and leaves it unchanged).
3. A node whose database is still **plain** (set up before 2.6.2 and never encrypted) encrypts itself after the update:
   at its next unlock, once the network has metadata encryption on, the same migration runs in the background with no
   button to press. It needs free space about 3.5 times the size of the databases, and the node is in maintenance mode
   while it runs — do not interrupt it; a node closed mid-run is finished or undone at the next start. The Database
   encryption page shows the progress, or one calm line saying what is in the way (a blocker is retried at the next
   unlock). `bmb vault seal` remains for the command line. Phones encrypt themselves too, right after a create or a
   join (no button), and at a later sign-in when that was cut short (see "Phones" in [sealed-database.md](sealed-database.md));
   a plain phone copy left by an older build is set up again, not converted.

### Update every node

**Servers, desktops, phones and blind copies — all of them**, then let each one sync once so the network sees what it
runs. Ordinary sync between versions keeps working during the upgrade (the changes are additive; an older node stores
and relays what it does not know). What each capability means, and what waits for every active peer to show it:

| Capability | What it carries |
|---|---|
| `door-box-v1` | sealed (v2) doors and v2 device recovery boxes — a v2 box is published only once every active peer shows it; until then the old box shape is published from the password |
| `ownership-v1` | device ownership on joins, invitations and whitelist events (additive: an older node ignores the fields, and a node upgraded later repairs what it stored while old) |
| `node-state-v1` | the `node_state` announcements (never withheld: older relays pass them through intact) |
| `identity-rekey-v1` | changing a node's identity key in place — a re-key is refused while any active peer lacks it, and names those peers |
| `shared-doors-v1` | shared nodes opening with the superadmins' usual passwords — the accounts node publishes the doors list only once every shared node shows it |

The readiness card names the devices that hold a feature back ("update or revoke these nodes"); a device you no longer
use is revoked, and then no longer counts. Nothing an old node cannot follow is used before every active peer shows the
capability. The removal process has no capability of its own: its identity-key step waits for `identity-rekey-v1` on
every active peer and its shared-door step for `shared-doors-v1` on every shared node
([Removing a superadmin](#removing-a-superadmin-the-removal-process) below).

A node not yet updated from 2.10 may list a quarantined `node_state` event of a 2.12 blind node under Admin → Sync
("blind nodes never author events"). It is harmless, waits on nothing, and stops once that node is updated (the entry
stays in its quarantine list until cleared).

### Shared nodes and the accounts node

A node marked `shared` belongs to the organisation: it accepts the current superadmins' usual passwords instead of
accounts of its own. One `shared` full node is designated the network's **accounts node** — the place where superadmin
accounts live and where passwords are changed:

1. After every node has updated and synced, mark the organisation's server nodes `shared` (Admin → Devices, from
   another node — a node cannot change its own ownership) and designate one of them the accounts node (the "set as
   accounts node" action on Admin → Devices, or `bmb accounts-home set --node-id <guid>`). A bank with fewer than two
   active superadmins and no other shared full node is never offered this.
2. The accounts node publishes the superadmins' doors as a versioned list, sealed to each shared node. Every listed
   superadmin can then sign in, unlock and accept new devices (`/api/join`) on every shared node with their own current
   password. A shared node that is locked applies the list at its next unlock.
3. **Change superadmin passwords on the accounts node only.** A shared node refuses password changes, account edits and
   the creation of local superadmins, and names the accounts node. Promotions, demotions and removals on the accounts
   node propagate to every shared node by themselves.
4. The list is published only while every active shared node shows `shared-doors-v1`; while one has not updated,
   Admin → Devices (and `GET /api/shared-doors/status`) names the nodes holding it back. Personal devices and blind
   copies never receive the list; a blind copy can never be the accounts node.

A node can also **designate itself** the accounts node, and the other nodes then take it as `shared` by definition
rather than requiring an administrator to mark it first (a row explicitly marked `personal` is still refused; the full
rule, including the window after the accounts node was revoked, is in [ADR 0014](adr/0014-people-and-shared-nodes.md)).
The accounts node can only **move** to a node where a superadmin has an account of their own; when it changes, every
shared node raises "the accounts node changed", which an administrator acknowledges on the Devices page. A doors list a
shared node could not apply for long raises an attention flag (`shared_doors_apply_stuck`), cleared by the next
successful apply.

Turning a shared node back into a personal one removes the replicated accounts and their doors. If the accounts node
is lost, the shared nodes still open with the superadmins' passwords; designate a new accounts node and restore the
accounts data from a snapshot when it is back.

### Changing a node's identity key (the re-key)

A full node whose identity key may be compromised can get a new one **in place** — Admin → Node identity key,
`POST /api/node/identity/rekey` or `bmb node rekey --reason "..."`. The node keeps its id, its data and its devices.

- **Every active peer must have updated** (`identity-rekey-v1`); the page names the ones that have not, and the re-key
  is refused until they do (or are revoked). It also never runs during a key rotation or an offline re-key.
- The rotation event is signed by the old key and carries the node's own recent event ids; after every device has
  synced it, the old key signs nothing new anywhere. Events signed by the retired key that the rotation does not list
  are refused, and a node that received such events raises an attention flag on the identity page (acknowledge it
  after checking; it clears on revoke or re-join).
- Two competing new keys for one node are an **identity conflict**: the node's events are refused until another
  superadmin device confirms the right key on the identity page.
- Devices that were away follow up to 16 re-keys through the signed chain at the handshake; a device away across more
  is paired or joined again. Blind copies move their hub pin by themselves; Android pairing records are signed again.
- A node whose seed lives in an external key store (a blind node, a phone) cannot be re-keyed here — the refusal says
  what to do instead (remove it from another superadmin's device and set it up again).
- A restore can no longer bring a retired key back: the `keep-identity` mode is gone, and a network restore keeps the
  node's current identity and merges the key history.
- **A node that was old across an earlier removal may show one retired-key warning at its first start** after the
  update: an event an older build stored, signed by a key since retired, which the node cannot tell from a back-dated
  forgery. Check it and acknowledge it on the identity page; a later removal's close waits for it.

### After the update: every superadmin signs in once

Every door converts to the new sealed format **the first time its secret is used**. So each superadmin signs in once on
every node they use (a password check, an unlock or a recovery reset counts too). Until then:

- A node with a door still in the old format keeps a **bridge from the old key**: the chain that lets an old-format door
  reach the current master key. The rotation page — Admin → **DEK Rotation** (`/Admin/DekRotation`), the "Master key
  page" of the encryption docs — shows the bridge (whose doors, since which rotation) and can remove it at once; those
  people then set their passwords again, as after a rotation before 2.12.
  The bridge ends by itself when the last old-format door is used or deleted. While it is there, somebody with the old
  master key and a *later* copy of that node's database can still reach the new key through it — that is what removing
  the bridge closes.
- Old-format **auto-unlock doors and agent keys** that were never used since the update are deleted by the first key
  rotation (nothing can re-seal them without their secret): re-enable OS / server auto-unlock and re-issue the agent
  keys after the rotation. Auto-unlock doors whose secret the node can read convert themselves right after an unlock,
  so in practice only a door whose secret is gone is deleted.
- **"Start unlocked after a restart" stays on after a key rotation** (before 2.12 a rotation switched it off). The
  enable record follows the re-sealed door; a crash mid-rotation leaves the server armed and the next unlock settles it.

### Review device ownership (banks with more than one superadmin)

The update does not guess who owns a device: blind copies become `shared`, and every existing full peer starts as
`unknown` with a review flag. Open **Admin → Devices** and confirm or correct each device's ownership (`shared`,
`personal` of one person, or leave it for later). A single-superadmin bank is never asked. New joins and invitations say
whose device it is (`bmb join --login <name>`, `--shared` for an organisation server; the invitation's maker chooses).
A removal cannot start while an active device still needs review.

### Removing a superadmin (the removal process)

Taking a superadmin's rights away is a process that closes every way back in, in order. It starts on the **accounts
node** (or on any full node while no accounts node is designated): the Users page's **"Remove superadmin rights..."**
asks whether to demote (and to what role and folders) or delete, and your own password; the API and
`bmb user remove-superadmin <name> --demote-to <role>|--delete --as <admin>` do the same. `bmb offboarding status [id]`
and `bmb offboarding continue <id>` follow and drive it; **Admin → People being removed** shows every open removal, its
steps and what each waits for.

The steps, and what each waits for:

1. **Lock out (S0).** At once: every session ends, the password door, recovery keys, agents, remote tokens and
   invitations go, the personal devices are revoked, and the person's mirror on a shared node can no longer sign in.
   The account stays as "being removed, step k of n" until the process closes it. Nothing here waits for another node.
2. **Identity re-key (S1).** The accounts node and every shared server change their identity keys, so a stolen backup
   of an old seed can no longer sign as the node. This waits for **every active peer to show `identity-rekey-v1`**: a
   2.10/2.11 node holds the step back until it is updated or revoked — the page names it ("update it, or revoke it"). A
   node whose seed lives outside its database (a phone, a blind copy) cannot re-key in place; it is named until it is
   paired again or revoked.
3. **Shared doors (S2).** The accounts node publishes the superadmins' doors list without the person; every shared node
   applies it and deletes the person's mirror and door. This waits for every shared node to show `shared-doors-v1` and
   to apply the exact list the accounts node published. With no shared full node it is done at once.
4. **Review (S3).** Everything the person created or that has no owner — devices, keys, agents, invitations, accounts,
   the accounts-node designation — is listed, pre-selected remove; keeping anything needs a reason. The review follows
   the network: it is rebuilt when the whitelist, users or slots change, and a device that joined after the removal
   began (or through an invitation the person made) is pre-selected remove. "Accept defaults" never decides a
   superadmin by itself.
5. **Rotate (S4).** The master key changes on every full node; the rotation is applied by every node by itself,
   whatever the auto-accept toggle says. Snapshots from before it are refused afterwards; the v2 doors are re-sealed.
6. **Close (S5).** The account is deleted or demoted to the role and folders chosen at the start. The close refuses
   while any node reports an unacknowledged warning — a retired-key or signed-as-this-node flag
   (`retired_key_unacknowledged_events`, `signed_as_this_node`), a doors-list error (`shared_doors_error`), or an
   accounts-node change — and lists its reminders (old snapshots, hosting credentials, a stolen device of somebody who
   stays).

A removed person's **tombstone is kept for ever** and applied on every node — also after a restore and after a join — so
a copy the person still holds loses them at its first sync and its next start; a restore cannot bring them back. If the
accounts node is lost mid-process, a superadmin **takes the removal over** on another node (their mirror there becomes
an account of their own, with the password they prove to take it over).

### Recovery keys issued before 2.12 have no owner

A recovery key is personal since 2.12: it belongs to the superadmin who issued it and resets only that person's
password. Keys issued before 2.12 have no owner on record and keep the older rule — **any holder can reset any active
superadmin's password**. So:

1. Each superadmin issues a personal key (Admin → **Recovery keys** → Issue new recovery key, with a label).
2. Revoke the old ones — one by one, or **Revoke all keys with unknown owner**. A revoke is refused if it would leave
   the node with no door a person can open. (A removal's unknown-owner step goes further: it also revokes the
   un-migrated legacy password slot and ownerless agents.)

### No downgrade, and what a removal does to snapshots

- **No downgrade after the update.** An older program cannot open a v2 door, and the migrations only go forward. To go
  back, restore the snapshot taken before the update (on every node you roll back).
- A snapshot opens only with the master key current at the restore: **one made before a key rotation is refused** ("made
  by a different vault"), as before 2.12. Every removal ends with a key rotation, so after a finished removal no
  snapshot from before it can be restored on a node of the network — the removal's last step says so. Restores from a
  blind copy or a backup folder walk the retired-key links and still open older material.
- **A restore cannot bring a removed person back.** The tombstones (`tbl_removed_person`) are merged by a network
  restore, never dropped, and the removed-person rule is enforced again after the restore and at the next start; a
  snapshot from before a removal still loses the person at its first sync.
- The API-only `keep-identity` restore mode is **removed** (refused with a fixed sentence): after a re-key it would put
  back the identity key the node retired. A restore that keeps the node's identity is the network restore, which keeps
  the CURRENT identity row and merges the key history. Standalone and network restores are otherwise unchanged.

### What changes for phone users

- **Face ID / Touch ID converts at the next unlock.** The iPhone's biometric unlock becomes a `quick_unlock` door: the
  Keychain keeps only a secret, and a key rotation no longer turns Face ID off. An older Face ID setup is converted the
  next time it unlocks; if a key rotation came first, the password is asked once and Face ID is offered again. Nothing
  else is asked of the phone.
- **A disconnected device says so.** A device an administrator revoked shows one calm sentence — "An administrator
  disconnected this device from the bank. What is already on it stays readable here; it no longer receives changes." —
  instead of a sync error, and stops asking every minute (it asks again about once an hour; any successful sync clears
  the state). The node tells the device so only after it proves who it is, in a refusal signed with the node's own key.
- The phones show **whose device this is** when more than one person holds a personal superadmin device, and the owner
  of each key slot; a recovery key issued on a phone is issued for its owner.

## Example Node Setup (Docker)

```
Container: bmb  (docker compose)
Web:  127.0.0.1:5301  → container :5301   (published, this computer only)
API:  container :5300                     (NOT published — see below)
Data: /var/lib/beememorybank  (bind mount to /app/data), or the Docker volume bmb-data
Image: ghcr.io/ultrathinker/beememorybank:<version> (docker-compose.image.yml),
       or a multi-stage build from Dockerfile (docker-compose.yml)
```

### The ready-made image

Released versions are on GitHub's container registry: `ghcr.io/ultrathinker/beememorybank` (full node) and
`ghcr.io/ultrathinker/beememorybank-blind` (blind node, see [docker/blind/README.md](../docker/blind/README.md); several meshes on one machine are several containers, see
[blind-node/README.md](blind-node/README.md#several-memory-banks-on-one-machine-docker)), each for
`linux/amd64` and `linux/arm64`. Tags: `X.Y.Z`, `X.Y` (the newest patch of that line) and `latest`; a pre-release
(`2.4.0-rc1`) gets only its own tag. `docker-compose.image.yml` runs it with the same safety defaults as
`docker-compose.yml`; `BMB_VERSION` in `.env` picks the tag. The image carries everything: the Api, the Web front, the CLI
(`/app/cli/bmb.dll`) and the search model (`/app/api/model.onnx`, checked against its SHA-256 when the image is built). A
`model.onnx` in the data folder is still used first, as a repair copy; `BMB_ONNX_MODEL_PATH`, when set, wins over both.

By default the data is in the Docker volume `bmb-data` (scoped to the compose project: `docker volume ls` shows
`<folder>_bmb-data`). `BMB_DATA_PATH=./data` (or an absolute path) in `.env` keeps it in a host folder instead; set it
before the first start. The node runs as an unprivileged user inside the container (`app`, uid 1654), not as root. The entrypoint starts as
root only to hand the data folder over to that user: a volume or host folder written by an older image belongs to root
and keeps working after `docker compose pull && docker compose up -d`, with no step of yours. A host folder therefore
ends up owned by uid 1654 (read it with `sudo`, as before). The entrypoint changes owners without following links, and
reads and writes the folder only as that user.

The node runs as root, as older images did, in two cases only, and says so in its log: the file system does not let the
owner of the data folder be changed and uid 1654 cannot use it, or the container has no capability to switch users
(all capabilities dropped). A file or folder that uid 1654 cannot use does not bring root back: the node starts
unprivileged and names it (`docker logs`); give it to that user on the host (`sudo chown -R 1654:1654 <folder>`).

A link where the internal key belongs (`.internal-key`) is not followed: the start uses a key held in memory and says so.
A link where the database, the lock files or the copies before an update belong stops the node or is left alone, with a
message that names it: remove the link yourself. A container you start with your own `user:` is left as it is; the data
folder must then belong to that user. `docker exec … dotnet /app/cli/bmb.dll` needs no `--user`: started as root, the
command goes on as the node's user, or, where the entrypoint could not record it (your own `user:`, a read-only root file
system), as the owner of the data folder.

With a read-only root file system (`read_only: true`), give `/tmp` a tmpfs. A node that is already set up starts and works;
setting up, joining or restoring a node needs a writable root file system, because one of its lock files lies beside the
data folder.

**One node per data folder.** The Api and the blind node lock the data folder (`.instance.lock` inside it) for as long as they run, and a
second one on the same folder refuses to start (after waiting up to 15 seconds for a predecessor that is still shutting down):
two nodes on one folder would write different events under one node id, and the mesh could not tell them apart. A container
that is left running, a second `docker compose` project on the same volume, or a restore script that starts a node on the
live folder all get that refusal. `bmb` commands do not take the lock and may run next to a node. The lock is a file lock: it
works for a Docker volume, a bind mount and a local disk; a folder on a network share that two different computers mount
(NFS, SMB) is not protected, so do not point two nodes at one.

Switching an existing source deployment (`docker-compose.yml`, data in `./data`) to the image: put `BMB_DATA_PATH=./data` into
`.env` first. Without it the image's compose file uses the volume, and the node opens empty on Setup while your bank sits
untouched in `./data`. The volume is named after the compose project (the folder): renaming or moving the folder starts a
new one, so keep the folder name or pass `-p <old project name>`.

Behind your own reverse proxy: copy `docker-compose.reverse-proxy.yml` and replace its `build:` block with
`image: ghcr.io/ultrathinker/beememorybank:${BMB_VERSION:-latest}`; nothing else changes.

Updating: `docker compose pull && docker compose up -d`. Data migrations only go forward: before a newer version
changes the database, the node copies it, and going back means putting that copy back and running the older tag (see
[The copy before an update](#the-copy-before-an-update-and-going-back)). The copy is on the same disk as the node, so
keep a snapshot of your own too (Admin → Snapshots). A node on a version before 2.6 updates to 2.6.1 first and to this
version after that (this version refuses an older database and leaves it unchanged). **Upgrading a network to 2.12.0 has
its own checklist** — update every node, sign in once as every superadmin, review device ownership, re-issue personal
recovery keys, and no downgrade afterwards: see [Upgrading to 2.12.0](#upgrading-to-2120). An install from the source
code is updated by building the new code and restarting it; where `scripts/bmb-self-update.sh` watches the data folder,
`POST /api/admin/update/apply` asks it to.

The images are built by `.github/workflows/docker-publish.yml` when a release is published (the maintainer's approval of
the draft release), smoke-tested on each architecture before anything is tagged, and carry a GitHub build provenance
attestation: `gh attestation verify oci://ghcr.io/ultrathinker/beememorybank:X.Y.Z --owner ultrathinker`.
`scripts/smoke-docker.sh <image> <full|blind> <version>` is the same start-up test, for an image you built yourself. It
removes its container when the run ends, whether it succeeds, fails, or is interrupted; set `BMB_SMOKE_KEEP=1` to keep
the stopped container around for `docker logs` (the last line names it).
`scripts/test-entrypoint-term.sh <image> [rounds] [entrypoint]` starts the container and sends it SIGTERM a few milliseconds after
the start, round after round: each round must stop by itself, so a `docker stop` never has to end in SIGKILL. The
full node is the default; for the blind node image pass its entrypoint: `scripts/test-entrypoint-term.sh <blind-image> 40 /app/entrypoint.sh`.

### Exposure

The shipped `docker-compose.yml` deliberately publishes only the Web port, and only on this
computer's loopback (`127.0.0.1`) — the right choice for a purely local node. Docker's port
publishing skips `ufw`, so a mapping without a host address would put the login page on every network
interface of the host. (The desktop apps' "Devices on my network" switch, Admin → Devices on my network, does not apply to Docker: here the
published ports are the whole answer; see [internet-access.md](internet-access.md#do-you-need-this).) To expose it on purpose (a trusted LAN), set `BMB_WEB_BIND=0.0.0.0` in `.env`
and put TLS in front of it: the session cookie is `Secure`, so sign-in over plain HTTP from another
computer does not work anyway. For a node that must be reachable from other nodes or MCP agents, use
**`docker-compose.reverse-proxy.yml`** instead: it publishes both ports bound to the host's
loopback, for a reverse proxy to sit in front of.

```bash
docker compose -f docker-compose.reverse-proxy.yml up -d
```

Never publish the API port on `0.0.0.0`. Docker's port publishing writes DNAT rules directly and
bypasses `ufw`, so a `0.0.0.0` mapping is internet-reachable even on a host you believe is
firewalled — and the API surface includes a master-password oracle (see below). Personal
per-server compose files live under `deploy/`, which is gitignored; keep them in step with the
reverse-proxy reference file, because nothing in CI can check a file that isn't in the repository.

### AI assistants and the MCP address

`/mcp` is served by the API (port 5300), not by the Web page you browse. The Profile page shows a
ready-to-paste connection snippet when you create an agent key, and it prints the address like this,
first match wins:

1. `BMB_MCP_URL`, if you set it.
2. The address you browse from, when the page is served by the desktop app, the Windows service or
   the Mac app: their front door serves `/mcp` on the same address as the page.
3. The address you browse from, when the page is opened through a reverse proxy (it sent
   `X-Forwarded-Host` or `X-Forwarded-Proto`): the recipes in
   [internet-access.md](internet-access.md) forward `/mcp` to the API.
4. `http://127.0.0.1:<BMB_API_PUBLISHED_PORT>/mcp`, when the API port is published on the host's
   loopback (`docker-compose.reverse-proxy.yml` does; right for assistants on the same computer).
5. Nothing: the page says that AI assistants cannot reach this node yet, instead of a dead address.
   That is the case for the default `docker-compose.yml`, which does not publish the API port.

To switch assistants on for a default Docker node, uncomment the two marked lines in
`docker-compose.yml` (the loopback API port and `BMB_API_PUBLISHED_PORT`), or use
`docker-compose.reverse-proxy.yml` and a proxy that forwards `/mcp`.

## Reverse Proxy — What Is Exposed

Only the following endpoints should be publicly accessible:
- `/mcp` — MCP server (authentication via Bearer token at the application level)
- `/api/sync` — synchronization between nodes (Ed25519)
- `/api/join` and `/api/join/abort` — join protocol (the second one is how a node whose join failed takes back the row it left
  here; a proxy that does not forward it only makes that node tell its user which row to revoke)
- `/api/blind/replica` — only if blind copies (the Windows, macOS and Android blind apps) should be able to call this node
  (see "Blind copies can call this node" below)

Everything else (including `/api/articles`) should be restricted to trusted IPs or localhost.

**How the application enforces this.** The node keeps its own list of what a caller without
`BMB_INTERNAL_KEY` may reach — `PublicSurface` in the source, covering `/mcp`, `/api/sync/*`,
`POST /api/join`, `POST /api/join/abort`, `GET /api/blind/replica`, the snapshot-file and restore-progress routes, `/health` and
`GET /api/version`.
Anything else answers `404` to a keyless caller: not `403`, because "this endpoint exists but you may
not use it" is itself worth knowing to someone probing your node. The web UI and the desktop tray
present the internal key and are unaffected.

This matters because several endpoints deliberately skip the internal-key check — they have to be
callable before a session exists — and before the node enforced its own list, a mistake in the proxy
configuration was the only thing between them and the internet:

- `POST /api/session/unlock` — *processes* a master-password attempt, and a correct guess unlocks the
  vault **globally, for every user and agent on the node**, not just for the caller.
- `GET /api/session/status` — leaks whether the vault is currently unlocked.
- `POST /api/join` — master password grants mesh membership. This one is published on purpose; see the
  Trust Model section of [SECURITY.md](../SECURITY.md) for what a joined node can then do.
- `POST /api/join/abort` — the same master password, to take back the row of a join that failed on the joining node
  (it removes only the never-synced row of that attempt; see "Joining is authorised by the master password" in
  [SECURITY.md](../SECURITY.md)). Published with `/api/join`, rate-limited like it.

**Optional: guest accounts for other people.** Three more routes are public by design but forwarded by no
shipped configuration: `POST /api/auth/remote-token`, `GET /api/folders/accessible` and
`GET /api/folders/by-path/snapshot`. They exist so that another person's node can mirror folders of this one with a
user name and password (a "remote account"). They stay closed unless you add them to your proxy; what they mean
for security, what the owner has to provide and which messages the guest sees are in
[internet-access.md](internet-access.md#4-optional-guest-accounts-for-other-people). For Apache, add them before
`ProxyPass /`:

```apache
# OPTIONAL: guest accounts for other people (off unless you add this)
ProxyPassMatch "^/api/(auth/remote-token|folders/accessible|folders/by-path/snapshot)$" "http://127.0.0.1:5300/api/$1"
```

The "Forgot your password? Use a recovery key" flow adds no route to publish: `/RecoverAccess` is a page of the
Web UI (it travels to the Web port with the rest of the pages), and the API route behind it,
`POST /api/session/recover-access`, requires the internal key and is deliberately **not** in the node's public
surface. Do not forward it from the proxy.

**Keep the proxy path-filter anyway.** It is now the outer of two layers rather than the only one, and
it is the layer that stops the request before it reaches the application at all. Restrict the API port
to loopback and forward only `/mcp`, `/api/sync`, `/api/join`, `/api/join/abort`, `/api/blind/replica` (if you use blind copies) and
`/api/snapshots/restore` over TLS.

A node that receives a network-wide snapshot restore needs `GET /api/snapshots/restore/{id}/file`
forwarded (Bearer-authenticated with a sync token, like the rest of `/api/sync`). Without it the
restore initiator can publish the event but no peer can fetch the snapshot.

**Blind copies can call this node.** A blind copy never listens; it calls a node over https. For this node to be
that node, forward `/api/sync/*` (already there for other nodes) and `GET /api/blind/replica` — the signed package
of a copy's first load — and, in Admin on another node of the network, choose *Trusted Nodes → Let blind copies call
this node*: the address (https), and **Normal certificate** (a real certificate, e.g. Let's Encrypt behind your
proxy: the copy checks it through the system's certificate chain, name included) or **Pinned certificate** (the key
the node presents is recorded; every device then accepts only that key). The node checks the address and the
certificate before it saves. Apache:

```apache
# inside the VirtualHost, before "ProxyPass /": the API routes, then the Web UI
ProxyPassMatch "^(/mcp(?:/.*)?|/api/sync/.*|/api/join(?:/abort)?|/api/snapshots/restore/[^/]+/file|/api/blind/replica)$" "http://127.0.0.1:5300$1"
ProxyPass / http://127.0.0.1:5301/
```

Both blind routes need a sync token, which only a device that signed in with its own key (one you paired) gets, and
the whole whitelist row is re-checked on every request. What they serve is ciphertext plus the plaintext metadata
every node holds (titles, folder paths, tags; [ADR 0005](adr/0005-plaintext-metadata.md)) — never the master key. The
replica route also limits each device to 20 requests per ten minutes. A lost blind copy is revoked in Admin
(*Trusted Nodes → Revoke*), and its token stops working at once. Design and trade-offs:
[ADR 0007](adr/0007-blind-copies-call-a-full-node.md).

**Escape hatch.** `BMB_PUBLIC_SURFACE=off` disables the node-side gate if a deployment turns out to
need an endpoint the list does not know about. It is meant for a bad afternoon, not as a setting — the
startup log says which state the node is in. If you need it, please report which endpoint, so it can be
published properly instead.

## Resetting a Node

Wiping a node back to first-run Setup — every article, folder, user, key and sync-state row — is
available two ways. Both require the master password as confirmation; the password is verified
*without* unlocking the vault, so a rejected attempt leaves nothing open.

- **Web UI:** Admin → *Reset This Node* (`/Admin/ResetNode`). Superadmin only, and a human superadmin at that: the
  endpoint behind it also refuses agent bearer tokens, so a superadmin's MCP agent cannot wipe the
  node on its owner's behalf.
- **Host CLI:** `bmb init reset --master-password '<password>' --yes` — for when nobody can sign in
  any more (every superadmin account lost, or the Web layer itself broken). Under Docker:
  `docker exec -it <container> dotnet /app/cli/bmb.dll init reset --master-password '<password>' --yes`

Both write an append-only line to `<data>/reset-audit.log` before starting, because the wipe deletes
`tbl_audit_log` along with everything else — a record kept only inside the database could never
survive the event it describes.

**Restart the node after a CLI reset.** The CLI is a separate process operating on the same data
directory: it clears the tables, but the still-running API keeps the in-memory state it built from
the vault that no longer exists — its unlocked session (and therefore the old Master DEK) and its
process-wide caches. The Web UI path has no such gap, since it resets the very process serving it.
So under Docker, restart the container after the `docker exec` above, before opening `/Setup`.

> Earlier versions offered this from a *"Node out-of-sync? Reset & rejoin"* form on the anonymous
> Login page, and through an unauthenticated `POST /api-proxy/init/reset`. Both are gone: with the
> master password as the only credential, anyone who could load the login screen could grind it and,
> on a correct guess, destroy the node.

## Backing Up and Restoring the Data Folder

Two different things can be backed up:

- **Snapshots** (`<data>/snapshots/`, *Admin → Snapshots*, `bmb snapshot create`) are the node's own backups: one file each,
  encrypted under the master key, written complete and atomically. Copy them whenever you like, **while the node runs**.
  Bringing a node back from one is described in [snapshot-restore.md](snapshot-restore.md).
- **The data folder itself**, with restic, rsync, a volume backup or a file-system snapshot. Do this only with the node
  **stopped** (below).

### What is in the data folder

| File | What it is |
|---|---|
| `beememorybank.db` (and `-wal`, `-shm`) | The vault. Plain SQLite on a node that was never encrypted; encrypted pages on a node the owner encrypted (*Encrypt this node*). |
| `chat.db` | Chat, if the node has any. Encrypted the same way on an encrypted node. |
| `beememorybank.boot.db` | **Encrypted nodes only.** The *boot store*: a small plain SQLite file with what a locked node needs before anybody unlocks it. It holds copies of the ways in (the wrapped master keys of the key slots and of auto-unlock agents, with their salts), the wrapped database key, the node's id, name and public key, the list of peers (names, addresses, flags), and the changes and attachments peers sent while the node was locked. It holds no article, title, user name, password or open key. The encrypted database cannot be opened without it, so **a backup of an encrypted node always contains both**. |
| `beememorybank.hints.json` | **Encrypted nodes only, derived.** The pre-unlock copy of the password hints: the hint text in clear and an HMAC of each user name, so the sign-in page can show a hint while the encrypted database is closed. It is rewritten from the database at every unlock and lock. **Never in a backup:** a restored or copied vault rebuilds it at the first unlock. |
| `snapshots/`, `media/`, `search-index-segments/`, `baselines/` | Encrypted already, on every node. Copy them in the same run as the databases when you restore a whole set. |
| `server-auto-unlock.key` (and `.key.next` during a renewal), `server-auto-unlock.enabled`, `os-auto-unlock.dat` | Only when the owner switched an auto-unlock on. **Never in a backup** (see *Start Unlocked After a Restart* below). |
| `seal-journal.json`, `*.seal-new`, `*.seal-old*` | Only while *Encrypt this node* runs or after it was interrupted. Part of the set when present. |

### Stop, copy, start

The database files and the boot store change at different moments: locking or stopping the node rewrites the boot store and
checkpoints the databases, and a locked node keeps writing the boot store while peers send it changes. A copy of a **running**
node, locked or not, can therefore show a state no crash could produce. Stop the node first; a clean stop checkpoints and
closes everything, so the three files are each complete and belong to the same moment. Then copy the whole folder in one run,
including any `-wal` or `-shm` a crash left behind.

```bash
# Docker: "restart: unless-stopped" brings a stopped container back only when you start it again
docker compose stop bmb
restic backup /var/lib/beememorybank --exclude 'server-auto-unlock.*' --exclude os-auto-unlock.dat
# or: rsync -a --exclude 'server-auto-unlock.*' --exclude os-auto-unlock.dat /var/lib/beememorybank/ /backup/bmb-$(date +%F)/
docker compose start bmb
```

A volume backup (`bmb-data`) is the same: stop the container, back the volume up, start the container. The two `--exclude`
lines are part of the recipe: **a backup that carries the key that opens it is a plain copy** (see below). The copy the node takes
before an update (below) is for going back a version; it is not a backup.

### Restoring a set

1. Stop the node. Put **all** the files of one backup into the data folder; never a database from one set and a boot store
   from another.
2. Start the node. It comes up **locked**, and checks the set before it opens anything. A set that does not belong together
   (an encrypted database without its boot store, a boot store beside a plain database, a database cut inside a page, a plain
   `chat.db` beside an encrypted vault) is refused with a named reason and nothing is opened, created or deleted; the message
   names the files and the ways back.
3. Unlock it with the master password. Before the node meets its peers again, run `bmb vault verify`: it checks the databases
   and the boot store and prints `ok` or the check that failed.

A restored folder brings the node back **as it was at the backup moment, with its node id and its place in the event log**.
Whether that is safe for the other nodes is the question [snapshot-restore.md](snapshot-restore.md) answers; read it before
restoring a node that has peers. A set taken before *Encrypt this node* is a plain set: copied back it is simply the open node it was, and no
restore of the product (snapshot restore, network restore, the restore wizard) takes it. There is no way back to an open node.

If the boot store is lost and the database is not, the database cannot be opened. Restore a snapshot (it opens with the master
password and does not depend on the boot store), join again from a peer, or restore from a blind copy.

## The Copy Before an Update, and Going Back

Migrations only go forward: a database a newer version has changed is refused by the older one. So the first start of a
newer version of a full node (a server, Docker, the Windows and macOS apps) copies the database before its first change
into the `pre-update` folder of the data folder:

```
<data>/pre-update/20261222T180000000Z-schema-051-to-055/
    beememorybank.db
    beememorybank.boot.db      (encrypted nodes only; the database does not open without it)
```

The folder name gives the time (UTC) and the schema number before and after.

- **When.** Only when the new version has something to change in an existing database: not on a new node, not at the next
  start, not for a version that changes nothing (the older one opens its database as it is). An update that stops part of
  the way does not replace the copy with a half-changed database.
- **What.** The database engine writes it (`VACUUM INTO`), so it is complete by itself, with no `-wal`. On an encrypted
  node it is encrypted like the original and opens with the password of that moment. `chat.db`, `media/` and `snapshots/`
  are not in it and stay where they are.
- **Who can read it.** The node's user only. It holds everything the database held then, including what was deleted since:
  keep it as carefully as the database. Resetting a node removes the copies. Encrypting an open node erases its plain
  copies (encrypting has no way back).
- **How many.** The last two.
- **When it cannot be made** (it needs about the size of the database, and as much again left free for the update itself,
  at least 64 MB; or the write fails), the update goes on, nothing half-written stays, and the Admin page and the node's
  log say so.
- **How long it takes.** A large database takes a while to copy and migrate. An open node does it when it starts; the
  desktop app waits as long as the copy keeps growing. An encrypted node does it when it is first unlocked: the Sign In
  page stops waiting after 45 seconds, says that the node may still be opening its database, and the node goes on. Sign in
  again in a minute; if it never opens, its log says why. A reverse proxy in front of the node needs no longer timeout for
  this.
- Phones and blind copies take none.

### Going back to the previous version

The node returns to the moment of the copy: **what was written after it is not in it.** If other devices have synced with
this node since the update, do not put the copy back — they are ahead of it; join again or restore from the network
instead (see [snapshot-restore.md](snapshot-restore.md)). The 2.12.0 rule still applies to updates from before 2.12.

1. Stop the node.
2. Put every database file of the data folder aside: `beememorybank.db`, `beememorybank.db-wal`, `beememorybank.db-shm`
   and, on an encrypted node, `beememorybank.boot.db`, `beememorybank.boot.db-wal`, `beememorybank.boot.db-shm`. Keep them
   until you are sure. **A newer `-wal` left beside an older database destroys it.**
3. Copy the files of the newest `pre-update` folder into the data folder.
4. Install the previous version, start it and unlock. On an encrypted node run `bmb vault verify`.

**Docker** (the commands run in the current image with the node stopped, on the same volume or folder):

```bash
docker compose stop bmb
docker compose run --rm --no-deps --entrypoint bash bmb -c '
  cd /app/data && mkdir going-back &&
  find . -maxdepth 1 \( -name "beememorybank.db*" -o -name "beememorybank.boot.db*" \) -exec mv -t going-back {} + &&
  cp "$(ls -d pre-update/*-schema-* | tail -1)"/beememorybank* .'
# .env: BMB_VERSION=<the previous version>   (built from source: check out its tag)
docker compose up -d                        #   ... and add --build
```

`going-back/` holds the newer database. Remove it when you no longer want it; on an open node it is an unencrypted copy,
and encrypting the node asks you to deal with it first.

**A server run from the source code:** stop it, do steps 2 and 3 in `BMB_DATA_PATH`, check out the previous tag, build
and start.

**Windows and macOS apps:** quit the app, then do steps 2 and 3 in the folder of the storage
(`%LOCALAPPDATA%\BeeMemoryBankData\vaults\<id>\`; on macOS `~/Library/Application Support/BeeMemoryBankData/vaults/<id>/`),
install the previous release with its installer, and do not accept the update it offers until you want it again.

## Start Unlocked After a Restart (Servers)

By default a server that restarts stays **locked** until someone signs in with the master password. That is the safe behaviour and
it is what every node does after every update: the option below is **off** unless the owner switches it on, and while it is off
nothing of it runs (no key file is read, no code path of it is entered).

It exists for a server nobody is at to type a password. With it on, the key that opens the vault is kept **on the server itself**,
so anyone who gets the server's disk, a copy of its data folder or a backup of it can read the whole vault: the encryption of the
database no longer protects it. Turn it on only if you accept that.

**Roles.** The option belongs to a *server*: a node started by Docker, a service or `dotnet run`. The desktop app starts its node
as a *desktop* (it sets `BMB_HOST_ROLE=desktop` itself; nobody sets that by hand), and a desktop uses the *Auto-unlock* switch
of this computer instead (the Windows or macOS key store). On a server that switch (`POST /api/keys/auto-unlock/enable`) answers
*409 role_server*; on a desktop the server routes answer *409 role_desktop*. A plain server (one that was never encrypted) can
use the option too, with the same warnings.

**Turning it on** (superadmin, a person and not an agent, vault unlocked): *Admin → Database encryption* (`/Admin/StorageProtection`), or
`bmb vault auto-unlock enable`. It asks twice. First a warning with *Cancel* as the default; then the master password and the
phrase `START UNLOCKED`, typed exactly. The API route behind it is `POST /api/keys/server-auto-unlock/enable` with
`{ "password": "…", "confirmation": "START UNLOCKED" }`; `GET …/status` and `POST …/disable` sit beside it. An audit line
(`server_auto_unlock_enabled`, no names) is written. While the option is on and its key file works, turning it on again is refused
(`already_on`); turn it off first.

**What it consists of.** Three things, all three must agree before the node reads or uses anything:

1. a key slot of type `server_auto_unlock` in the vault (the master key wrapped under a random 32-byte secret), one at most;
2. the secret itself, 64 hexadecimal characters in a **file**: the file named by `BMB_AUTO_UNLOCK_KEY_FILE` when that is set,
   otherwise `<data>/server-auto-unlock.key`, which the node creates for itself, readable by its user only. The node refuses to
   read a key file others can read (on Linux and macOS: no group or other permission bits; on Windows: an access list for the
   node's user only);
3. the *enable record* `<data>/server-auto-unlock.enabled`, written last. It holds no secret; it says "the owner enabled exactly
   this slot on this server". It is local to the server and is in no snapshot, baseline, package or backup.

**Putting the key file outside the data folder** (recommended; required for the "never in a backup" rule to be easy to keep):

```bash
openssl rand -hex 32 > bmb-auto-unlock.key && chmod 0400 bmb-auto-unlock.key
```

```yaml
services:
  bmb:
    environment:
      - BMB_AUTO_UNLOCK_KEY_FILE=/run/secrets/bmb-auto-unlock-key
    secrets:
      - source: bmb_auto_unlock_key
        target: bmb-auto-unlock-key
secrets:
  bmb_auto_unlock_key:
    file: ./bmb-auto-unlock.key
```

This is the same example, commented out, as in `docker-compose.yml`, `docker-compose.image.yml` and `.env.example`. The key
file must not be readable by other users (`0400` is enough: the shipped image runs the node as an unprivileged user, and a file
that user cannot read is copied into the container's memory at start, with the same permission bits). Put the file in place **first**, then
switch the option on: the node takes the secret for the new slot from that file and writes nothing there. When the file is the
operator's, turning the option off never deletes it: remove it yourself. A key file the node created itself is wiped and deleted when the option is
turned off.

**Turning it off:** *Admin → OS Auto-Unlock* or `bmb vault auto-unlock disable`, with the master password. The enable record goes first,
then the slot, then a key file the node created.

**What a restore does to it.** A restore never turns the option on. The slot travels with the data, the enable record never does,
so after a restore the slot has no matching record and is *stale*: the server starts **locked**, nothing is unlocked, the key file
is not read, and the first password unlock removes the slot (an audit line `server_auto_unlock_retired_stale` is written and the
Web shows a notice: *Start unlocked after a restart was switched off because this data came from a backup or a copy; turn it on
again if you want it*). This holds **even when the key file is still mounted**.

| Restore | Result |
|---|---|
| Into an emptied or new data folder; on another machine; a copied data folder | Starts locked. Switch the option on again on the restored node if you want it. |
| A restore **in place** over the very server that enabled it, whose record and key file are still where they were, and whose restored slot is byte-identical to the one the record names | Stays as the owner left it. This is the owner's earlier choice staying in force; the restore created no slot, record or key file. |
| In place, but the option was switched off and on again (or the key rotated) since the backup, so the slot differs | Starts locked. |
| A snapshot restore, a restore from a blind copy or an Android backup, a join, a baseline | The slot is removed on the way in: the option is off afterwards, whatever the key file says. |
| A backup taken **without** the two `--exclude` lines | A plain copy. It carries the key file and the record; restoring it is the same as the stolen disk the warning describes. |

A DEK rotation keeps the option on (2.12): the server slot is sealed to the new master key inside the rotation, and the enable record
follows it (it names the old and the new slot while the rotation commits, so a crash leaves the server armed; the next unlock settles
it). When a superadmin's removal changes the master key, a node whose key file it made itself also writes a new secret into that file
(a file named by `BMB_AUTO_UNLOCK_KEY_FILE` is left alone). The new secret waits in `server-auto-unlock.key.next` until the new door is in place, so a
crash in between leaves a server that still opens itself; the excludes above cover that file too. If it cannot be moved into the key file the node
opens all the same, the card says so and the move is tried again. Only a slot in the format of an older release that was never used since the update (a v1 slot) is deleted by a rotation, which
switches the option off as before (the record and a node-created key file are removed at once). A node reset switches it off too. A key file that appears by itself, or a `BMB_AUTO_UNLOCK_KEY_FILE` pointing at a file,
does nothing without the slot and the matching record; no environment variable, setting, flag or installer option turns the
option on.

An *Auto-unlock* slot the owner created earlier on a server keeps working; the card shows it with a *Turn off* button.

## A Locked Node Still Receives Changes

An encrypted node that is locked (after a restart, or after *Lock*) cannot open its database, but it is still a member of the
network. From the boot store alone it:

- answers its peers' identity, challenge and sign-in requests for the nodes that were in its peer list when it closed;
- **accepts sealed changes and attachments** from them into a holding area in the boot store, and serves them on to other peers
  with sequence numbers above the last one it closed with, so a peer's position on this node stays meaningful;
- takes a position report from a peer and keeps the highest;
- **refuses changes that still carry readable content** (nodes that have not applied metadata encryption send them): they are
  answered *deferred*, nothing is stored, and the peer sends them again after the unlock. No readable article text, title or
  tag is ever written to the boot store;
- suspends a node that a superadmin revokes or changes while it was locked: from that moment that node can no longer sign in,
  push or pull here;
- does not apply a node added while it was locked until it is unlocked (deferred).

Everything else, except the sign-in, unlock and recovery pages and the health and version checks (the web UI, articles, search,
the join and snapshot routes, readiness and status of sync), answers *503 vault_sealed* with `Retry-After: 30` until the node is
unlocked. A peer asking for events older than the point where this node
closed gets *503 vault_sealed_range* and gets those events from another peer or after the unlock.

At the unlock the holding area is emptied into the vault: every change is applied **once and in the order it arrived**, through
the same rules an unlocked node applies (a node revoked before the close is refused, a revoke received while locked takes effect at
its place), attachments first, position reports merged, and numbering continues above every sequence number the locked node
handed out. The login page says *Locked - N changes received, they will be applied after unlock*. A change that cannot be applied yet
stays in the holding area, is retried every minute, and holds back the ones after it so the order is kept.

The holding area is bounded: at 2 GiB of changes and attachments (`BMB_SEALED_INBOX_MAX_MB`), or when less than 1 GiB is free on
the data drive, the node answers *507 Insufficient Storage* and the peer tries again later.

## Deployment Procedure (Docker)

```bash
# 1. Update working copy
cd /path/to/BeeMemoryBank
git pull

# 2. Rebuild and restart (with the ready-made image instead: docker compose pull && docker compose up -d)
sudo docker compose -f deploy/<config>/docker-compose.yml up -d --build

# Verify
sudo docker compose -f deploy/<config>/docker-compose.yml ps
curl -f http://localhost:5300/health
```

## Deployment Procedure (From Source)

For systems without Docker, you can run API and Web as separate processes:

```bash
# 1. Build
dotnet publish server/BeeMemoryBank.Api/ -c Release -o publish/api
dotnet publish server/BeeMemoryBank.Web/ -c Release -o publish/web

# 2. Start API
BMB_DATA_PATH=/var/lib/beememorybank \
ASPNETCORE_URLS=http://localhost:5300 \
./publish/api/BeeMemoryBank.Api &

# 3. Start Web
BMB_API_URL=http://localhost:5300 \
ASPNETCORE_URLS=http://localhost:5301 \
./publish/web/BeeMemoryBank.Web
```

When running as separate processes, you **must** set `BMB_INTERNAL_KEY` to the same value for both API and Web:

```bash
# Generate once and reuse for both:
export BMB_INTERNAL_KEY=$(openssl rand -hex 32)

# Pass to API:
BMB_DATA_PATH=/var/lib/beememorybank \
ASPNETCORE_URLS=http://localhost:5300 \
BMB_INTERNAL_KEY=$BMB_INTERNAL_KEY \
./publish/api/BeeMemoryBank.Api &

# Pass to Web:
BMB_API_URL=http://localhost:5300 \
ASPNETCORE_URLS=http://localhost:5301 \
BMB_INTERNAL_KEY=$BMB_INTERNAL_KEY \
./publish/web/BeeMemoryBank.Web
```

The API will refuse to start in Production if `BMB_INTERNAL_KEY` is not set.

## Maintenance Page (Apache)

The file `server/BeeMemoryBank.Web/wwwroot/maintenance.html` is included in the project.
After `dotnet publish` it lands at `publish/web/wwwroot/maintenance.html`.

To have Apache serve it automatically when the backend is unavailable (502/503), add to your VirtualHost **before** `ProxyPass /`:

```apache
# Maintenance page — served directly by Apache when backend is down
Alias /maintenance.html /opt/beememorybank/publish/web/wwwroot/maintenance.html
<Directory /opt/beememorybank/publish/web/wwwroot>
    Require all granted
</Directory>
ProxyPass /maintenance.html !

ProxyErrorOverride On 502 503
ErrorDocument 502 /maintenance.html
ErrorDocument 503 /maintenance.html
```

The page polls `GET /` every 3 seconds and automatically redirects to `/` once the service is back up.

**Important:** The `Alias` block must appear **before** `ProxyPass /` and **before** `ProxyErrorOverride On`.

Name the codes (`ProxyErrorOverride On 502 503`, Apache 2.4.47 or newer). A bare `ProxyErrorOverride On` replaces
the body of EVERY error the node sends with an Apache page, the sync API's included: a node that is told "410
SEQUENCE_TOO_OLD" then cannot read the checkpoint in it, reports `cp=0, head=0`, and a node that joined through
another one stays "out of sync" with this one instead of starting from its checkpoint.

---

## Setting Up a New Node (Docker)

```bash
# 1. Install Docker

# 2. Clone the repository (or, without a clone: the ready-made image, docker-compose.image.yml)
git clone <repo-url> /path/to/BeeMemoryBank
cd /path/to/BeeMemoryBank

# 3. Create data directory
sudo mkdir -p /var/lib/beememorybank
sudo chown $USER /var/lib/beememorybank

# 4. Build and start (customize ports in .env if needed)
docker compose up -d --build

# 5. Join the network via bmb CLI (the CLI is /app/cli/bmb.dll in both images)
docker compose exec bmb dotnet /app/cli/bmb.dll join \
  --remote https://your-server.example.com \
  --password "..." --name "NewNode" \
  --data /app/data
```
## Stable Data Root and Multiple Storages (Windows Desktop)

In Windows Desktop installations (via Velopack), user data is isolated from the application binary files to prevent data loss during updates and repairs.

### Stable Data Root Directory
* **Data Path:** `%LOCALAPPDATA%\BeeMemoryBankData`
* **Why it is separate:** Previously, user data was stored within the versioned application directory (`current\data`). Velopack deletes and recreates the `current` folder during application updates and repairs, which leads to total loss of user data. Moving the data path to a separate root outside the application folder completely resolves this issue.
* **Uninstallation Behavior:** When the user uninstalls the Desktop application (either by running `Update.exe uninstall` or via the Windows "Apps & Features" Settings panel), Velopack only cleans up its own installation folder (`%LOCALAPPDATA%\BeeMemoryBank`). The stable data root (`%LOCALAPPDATA%\BeeMemoryBankData`) **is NOT deleted or modified during uninstallation**, meaning user profiles, credentials, and databases survive uninstallation.

### Directory Structure
Inside the stable data root, files are organized as follows:
* `profiles.json` — The profile registry which tracks all defined storages, their names, unique identifiers, and the last used profile.
* `desktop-settings.json` — Settings for the Desktop shell.
* `logs\` — Log files for both the Desktop shell and the backend node process (`bmbd`).
* `migration\` — Logs and markers for startup data rescue migrations.
* `vaults\<vaultId>\` — Individual directories for each created storage (vault). Each vault folder contains the standard data directory layout (such as `beememorybank.db`, `media\`, etc.).

### Transition and Test Scripts
* **Legacy Data Migration:** If you have an older installation with data locked inside the versioned folder, the Desktop application automatically attempts to rescue the data on startup. Alternatively, you can use the manual PowerShell script [rescue-velopack-data.ps1](../scripts/rescue-velopack-data.ps1) to copy data from a legacy path to the new stable directory before updating.
* **Update Verification:** The E2E update verification process is implemented in [smoke-update.ps1](../scripts/smoke-update.ps1). This script tests the full Velopack update cycle using a throwaway application package to guarantee that user data is preserved after update and repair procedures.

## Database Schema

The database is built by one migration, the baseline (`040_baseline.sql`, the whole schema of the 2.6 series); later versions add
migrations numbered `041` and up. A database written by 2.6.0 or 2.6.1 is adopted at its first start with this version (the structure is
checked, nothing is re-run, the migration history is replaced by the baseline's single row). **A database older than 2.6 must be updated to
2.6.1 first, then to this version**: this version refuses it, and leaves it unchanged, with a message that says so. The same goes for a
backup: one made by a release before 2.6 is refused by the restore, before anything is replaced. 2.12.0 adds migration 046
(sealed doors: the door format, public key, DEK fingerprint and owner on key slots and agents), 047 (person ids, device
ownership on the whitelist and blind invitations, `tbl_node_state`), 049 (the node key history and conflicts), 050
(shared doors: `tbl_user.replicated`, `tbl_accounts_home`, `tbl_shared_doors_state`) and 051 (the removal process:
`tbl_user.account_state`, `tbl_offboarding`, `tbl_offboarding_node`, `tbl_removed_person`), bringing the schema to **51**;
the boot store takes B003 and B004.

Key tables include:

| Table | Purpose |
|---|---|
| `tbl_article` | Article metadata (title, treePath — plaintext) |
| `tbl_article_body` | Encrypted article content (ciphertext_hash → `tbl_blob`, encrypted DEK) |
| `tbl_blob` | Content-addressed ciphertext store, keyed by the SHA-256 of its own bytes; shared by article bodies/versions and media |
| `tbl_role` / `tbl_role_folder_acl_entry` | Custom roles and their folder ACL rules (node-local, same shape as the per-user ACL table) |
| `tbl_sync_quarantine` | Persistent record of sync events that failed to apply, split into permanent vs. deferred failure counters |
| `tbl_article_version` | Encrypted article version history |
| `tbl_comment` | Comments with soft-delete and Lamport LWW |
| `tbl_event` | Sync event log (signed with Ed25519, actor tracking) |
| `tbl_key_slot` | Encrypted Master DEK (per-user / per-recovery slot); since 2.12 a sealed door (v2) with its public key, DEK fingerprint and owner |
| `tbl_node_identity` | Node public key, **encrypted Ed25519 private key (v=1, master-DEK wrapped)**, sentinel value |
| `tbl_user` | User accounts with per-user key slots; since 2.12 a `person_id` — the person behind the account, used by device ownership and the shared doors list — a `replicated` flag (a shared node's mirror of an accounts-node superadmin, read-only) and an `account_state` (`active`, or `offboarding` while being removed) |
| `tbl_agent` | API agent keys with encrypted DEK, owner_user_id, **kdf_version (0 legacy SHA256 / 1 HKDF-SHA256 / 2 sealed door), salt** |
| `tbl_node_state` | The newest `node_state` announcement per node (version, platform, runtime kind, key fingerprints, attention flags); replicated |
| `tbl_node_key_history` | Retired identity keys per node (`valid_until_lamport`, rotation event); replicated, merged (never replaced) by a restore; compaction keeps the newest 16 per node |
| `tbl_node_key_conflict` | An open identity conflict (two competing new keys); node-local |
| `tbl_accounts_home` | The designated accounts node (singleton); replicated, merged by newest version on a restore |
| `tbl_shared_doors_state` | A shared node's doors-list state (received/applied version, pending apply, last error); node-local |
| `tbl_offboarding` | One row per removal process — the accounts node's working record (`local`), or a shared node's replicated copy it may take over; a demotion's target role and folders live only in the local row |
| `tbl_offboarding_node` | What each removal step waits for, per node (S1 re-key, S2 doors list, S4 rotation): waiting / confirmed / revoked; node-local |
| `tbl_removed_person` | The tombstones of removed people (person id, outcome, time; no names, no folders); replicated and monotonic — a restore merges them, never drops them |
| `tbl_folder` | First-class folders with Lamport timestamps |
| `tbl_folder_acl_entry` | Per-folder access control entries (allow/deny per user+folder) |
| `tbl_folder_acl_path`, `tbl_role_folder_acl_path` | Rules whose folder was deleted for good, kept by path: they forbid and never grant (node-local) |
| `tbl_media` | Uploaded images (encrypted, same envelope pattern) |
| `tbl_audit_log` | Operation audit trail (covers DEK rotation + snapshot create/restore/upload/download/delete + user CRUD and demotion + admin password reset + agent create/delete + recovery key issue/revoke + node join; pruned by `AuditLogPruningHostedService` after 90 days) |
| `tbl_hard_delete_audit` | Per-entity hard-delete record with `lamport_ts`. Survives event-log compaction; gates against late `article_update`/`folder_*` events from peers that didn't see the hard-delete |
| `tbl_concept_tag` | Concept tag vocabulary |
| `tbl_article_concept_tag` | Article-to-tag associations |
| `tbl_sync_position` | Last received event sequence per node |
| `tbl_sync_push_position` | Last sent event sequence per node |
| `tbl_conflict_version` | Temporary storage for losing versions in conflicts |
| `tbl_tombstone` | Soft-deletion tracking for sync |
| `tbl_projection_matrix` | Embedding projection data |
| `tbl_key_slot` | Shared key slots for multi-user access |
| `tbl_dek_rotation_state` | DEK rotation state machine (Proposed/Committing/Applied/Cancelled/Failed/Rejected) |

### The boot store (`beememorybank.boot.db`, encrypted nodes only)

A second, plain SQLite file with its own migration ledger (`tbl_boot_migration`, scripts `B001_…` in
`libs/BeeMemoryBank.Storage/BootMigrations/`, listed in `docs/boot-migrations.golden.txt`) that the vault's migration runner never
sees. `PRAGMA application_id = 0x424D4253`. Its tables, all of them allow-listed column by column in
`docs/design/boot-store.golden.txt`:

| Table | Purpose |
|---|---|
| `tbl_boot_meta` | `node_id` (written once), `dbk_generation`, `seq_floor`, `sealed_head`, `clean_close`, `unlock_material_version`, … |
| `tbl_boot_door` | Copies of the ways in: key slots and auto-unlock agents (wrapped or sealed master key, iv, salt, Argon2 parameters, key hash; since 2.12 also the door format, its public key and the DEK fingerprint it names), never a user or agent name |
| `tbl_boot_db_key` | The database key wrapped under a master key (one row per master-key fingerprint and generation); keeps the wrapper of the current DEK and of every DEK a door names, all candidates while some door's DEK is unknown |
| `tbl_boot_identity` | The node's id, name and public key |
| `tbl_whitelist` | Mirror of the vault's peer list, same columns (since 2.12 the ownership columns too); status `S` = suspended while locked |
| `tbl_relay_event`, `tbl_relay_blob`, `tbl_relay_report` | The holding area of a locked node (events, attachments, position reports) |

The schema of an encrypted node (migration 40 of the 2.6 series, now part of the baseline) adds only triggers to the vault: any change to a key slot, a user's slot reference, an
auto-unlock agent or the node identity bumps `unlock_material_version` in the same transaction, and a watcher that checks every
10 seconds rewrites the boot store when it is behind.
