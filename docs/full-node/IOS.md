# The iPhone app (full node)

`mobile/BeeMemoryBank.FullIos`, "Bee Memory Bank" for iPhone: the whole memory bank on the phone, opened with the master password,
read, searched and edited there, and synced with the owner's computers and servers. The same product as the Android app
(`mobile/BeeMemoryBank.Mobile`), on the same libraries. **Source-only, not distributed yet:** it builds and passes its end-to-end
check on the iOS simulator and has been checked on a real iPhone (QR join, Face ID, the encrypted database after a join, sync with a
computer); there is no TestFlight or App Store build yet.

The iPhone *blind* copy is a different app ([docs/blind-node/IOS.md](../blind-node/IOS.md)): it holds only ciphertext and never sees the
master password. The two never share code that touches keys: the blind app's boundary tests keep the vault out of it, and this app's
golden list keeps the blind libraries out of this one.

## What a full node on an iPhone is, and is not

* **A node that calls, never one that is called.** iOS suspends an app soon after it leaves the screen and gives it no way to keep a
  socket open, so the phone cannot be a hub. It is a sync client: it calls each of its peers (`SyncClient`, the same push, pull and blob
  exchange and the same sync protocol as every node) while the app is open and the vault unlocked - at once, after every change, every
  minute - and once more in the seconds iOS grants when the app leaves the screen. Peers never call it (its row has no address), so
  changes made elsewhere arrive the next time the phone is opened.
* **In process, no server.** The libraries the Android app uses (Core, Crypto, Search, Storage, Sync, Vault) run inside the app. No
  Kestrel, no web pages, no MCP server: AI agents keep using a computer or a server node.
* **No search by meaning on the phone.** Titles and folders are searched through the full-text index (SQLite FTS5), the notes' text by
  decrypting them in batches (the existing `SearchService` paths). The model (118 MB) and ONNX Runtime (~25 MB more in the executable)
  would triple the download and cost minutes of battery to index a vault; ONNX Runtime does ship an iOS build, so an optional download
  later is possible.
* **Photo upload, tags and comments are there** (the parity with the web and the Android app): a picture is added from the photo library
  through `MediaService`, tags have their own pages, and a note's comments are listed, added and deleted through `CommentService`.

## Setting it up

* **Join** (the usual way): on a computer open Admin → Connect a device, then on the phone paste the code that starts with `bmb-join:`
  (or scan the code's QR with the Camera: the app registers the `bmb-join:` link and opens the join page with the code filled in; nothing
  is sent before the master password is typed). The code carries the computer's address and the pin of its TLS key: the master password
  goes only to a server holding that key, the whole vault is downloaded as a snapshot over the same pinned connection, and the computer
  is recorded with that pin, so every later sync is pinned to it as well. A server with a public certificate can be joined by typing its
  `https://` address; plain `http` is refused (the master password would cross the network in the clear).
  The first time an app reaches the local network iOS asks "find and connect to devices on your local network?", and every connection
  fails while the question is open. Before a join to a node on the local network the app therefore waits (up to 45 s) until a plain TCP
  connection to it opens - nothing is sent over it - so the request that carries the password is never the one that fails.
* **Create** a new memory bank on the phone: a name, the master password twice (the product's rule: 8 characters, upper case, lower case,
  a digit), then a **recovery key, shown once**. The app does not keep it; "Copy" puts it on this phone's clipboard only (not Universal
  Clipboard) for two minutes. Computers can join the phone's vault only through a node that listens - in practice the phone joins a
  computer, not the other way round.

## Reaching your computers: every address, and Bonjour

A peer has several ways to be reached (docs/design/lan-peer-sync.md, "channels"), and every sync round of the phone goes through
`PeerSessions`, as the computers do: the address that worked last, then the peer's addresses on this Wi-Fi all at once (two seconds
each), then its internet address. The addresses come from the peer's row, from what the peer announced about itself (a signed
`node_endpoints` event), from **Bonjour**, and from what was typed on this iPhone. While the app is open and the vault unlocked, the phone
browses `_beememorybank._tcp` (Network.framework, `NwBonjourBrowser`; the logic is `Services/BonjourPeerDiscovery.cs`) and notes the
IPv4 address of every paired computer it sees, so a computer whose address changed (DHCP) is found again; a record of a node that is not
a peer, or one that names a host instead of an address, is ignored. Every address is held to the peer's own TLS keys and its node key,
so a forged record costs one failed attempt. The first browse makes iOS ask for **Local Network** access (`NSLocalNetworkUsageDescription`,
`NSBonjourServices` in `Info.plist`); without it the Sync page says so, and the phone syncs through the internet and the relays only. A
peer's page lists its addresses and offers **Add an address** (an IP, a name or a URL, checked to be that peer before it is saved, kept on
this iPhone only). The phone is still never called: it announces nothing and has no LAN listener.

## Keys, data and locking

| What | Where | Protected by |
|---|---|---|
| Master password | nowhere | used for the Argon2id derivation and forgotten |
| Master key (DEK) | memory, only while unlocked | the vault's key slot (Argon2id of the password), as on every node; wiped on lock |
| Node identity key | the database, wrapped under the master key | as on every full node (`NodeIdentityVault`) |
| Face ID secret (2.12) | Keychain `com.beememorybank.mobile.quick-unlock` / `door-secret-v2`: the 32-byte secret of the vault's `quick_unlock` door, nothing else | `BiometryCurrentSet` + `WhenPasscodeSetThisDeviceOnly`, not synchronisable: iOS releases it only after Face ID / Touch ID, drops it when faces or fingers change or the passcode is removed, never backs it up |
| Master key for Face ID | the vault's `quick_unlock` door (a key slot, door v2, `docs/encryption.md`), sealed to a key only the secret derives; its copy in the boot store opens a closed encrypted phone | as every door; a key rotation re-seals it |
| Before 2.12 only | Keychain, same service: `unlock-key-v1` (the unlock key, behind the biometry) and `unlock-slot-v1` (the master key wrapped under it) | read once more, at the next Face ID unlock, which turns them into a door and removes them only after the new secret is stored (a Keychain that refuses it leaves the old way in working; the next unlock tries again) |
| Notes, titles, folders, events | `Library/Application Support/BeeMemoryBank` in the app's container | content: the vault's encryption; the files: iOS file protection "until first user authentication"; excluded from iCloud and computer backups |

* **Face ID / Touch ID** is offered after the first unlock and can be switched in Settings. Since 2.12 it is a door of the vault, like the
  desktop's OS auto-unlock: turning it on makes a `quick_unlock` key slot (`QuickUnlockDoors`, one per phone) whose box holds the master key
  sealed to a key only a random 32-byte secret derives, and the Keychain keeps only that secret; turning it off removes the door and the
  secret. A key rotation re-seals the door like every other, so Face ID keeps working after a rotation without a question. A secret that
  opens no door, or a key that is not this vault's (checked against the sentinel), is never installed: Face ID unlock turns itself off and
  the password is asked for. A phone set up before 2.12 kept the master key wrapped under the Keychain key instead; its next Face ID unlock
  still opens with it and turns it into a door at once. If a rotation came first, that old item no longer opens: the password is asked once,
  and the app offers Face ID again.
* **Encrypting the database (2.6.0; automatic since 2.12).** A phone encrypts its database like any other node
  (`docs/sealed-database.md`, "Phones"): the database key and the page keys exist only while the database is open and are never given to
  the Keychain. Since 2.12 this happens **with no button**, right after a vault is created on the phone and right after a join
  (`PhoneSealing`); the old "Encrypt this iPhone's database" page is gone. On an encrypted phone Face ID unlock opens the database through
  the same door as a password: the door's secret (in the Keychain) opens the `quick_unlock` door, the master key unwraps the database key
  inside the app, and the vault's sentinel is checked after the open (a key that no longer opens it turns Face ID unlock off). The database
  closes whenever the app leaves the screen. The start sequence is `PhoneVaultLifecycle` (`libs/BeeMemoryBank.Vault/Sealed`), which the
  tests in `tests/BeeMemoryBank.FullIos.Tests/PhoneVaultLifecycleTests.cs` drive on any OS with a fake Keychain.
* **Locking.** The vault locks when the app leaves the screen - immediately by default; "after 1 minute" and "after 5 minutes" are
  choices, judged when the app comes back, because Argon2id costs seconds on a phone - and after 5 minutes on the screen without a touch
  or a keystroke (2 and 15 are choices). Locking throws away every page that showed a note. While the app is not active (app switcher,
  a system prompt) a plain cover hides it, so the picture iOS keeps for the app switcher shows no note.
* **The data folder** is excluded from backups: a backup restored on another phone would be a database without its Keychain items, and the
  vault is already copied on every node of the network. The titles and folder paths are plaintext in the database, as on every node
  (ADR-0005); the file protection keeps them unreadable while the phone is off or not yet unlocked since it started. "Complete" protection
  was not chosen: SQLite keeps its files open across the moment the phone locks during the last sync round.

## Encrypting the phone's database (2.6.0; automatic since 2.12)

The phone is a full node, so it seals its own database like every node. Since 2.12 this happens **with no button**: the same
migration a computer runs (`PhoneSealing`) runs in process right after a vault is created on the phone and right after a join,
behind the please-wait pop-up with the screen kept on; a phone killed midway is resolved at the next start. The old
**Encrypt Database** page and its Settings card are gone. A vault made on the phone switches the new sync format on first (it
starts its own network); a phone joining an existing network never switches it on for everybody, and a network still on the old
sync format is named as the reason. The "no other copy" question is answered for the phone — a new vault holds nothing yet, and a
joined one is also on the computer it came from — so no tick-box is asked.

**The encryption is owed until it is done.** A create or a join leaves a note beside the database before it writes anything. If the
encryption does not run to its end - iOS took the window away, you left the app to save the recovery key, the app was killed - the
next unlock, with the password or Face ID / Touch ID, does it before the notes are shown. A join that was cut short is encrypted once
its data has arrived, and says nothing before that. A network on the old sync format is named once; any other failure is tried again
at the next unlock. An ordinary unlock of an encrypted phone does nothing new.

**A plain copy left by an older build is not converted.** It carries no such note: that phone is set up again (the notes come back
from a peer by joining again).

After the encryption, nothing changes in the hand. Face ID / Touch ID quick unlock still opens the sealed vault (its door has a copy in the
boot store, which opens the closed database; a secret that no longer opens turns quick unlock off as before), and locking
the app closes the database as it always did. A closed phone's app container holds the ciphertext and the small
plaintext boot store — no names, no notes — still excluded from iCloud and computer backups. There is no snapshot
to go back to on a phone: removing the vault and joining again from a peer gives the phone the notes again (a new node joins only
a node on protocol 4). [sealed-database.md](../sealed-database.md) is the full guide.

## Notes

Tabs at the bottom - Notes, Search, Sync, Settings - and the main action of each page at the bottom too (the round **+** for a new note,
Save, Sync now, Lock now). Folders first, then notes; swipe a note left to move it to the trash; the trash restores a note as a copy
"[RESTORED] title" in the folder it was in, or in one you choose when that folder is gone (the rule of every node). A note is shown as Markdown rendered on the phone with raw HTML displayed
as text and a Content-Security-Policy that loads nothing: no script, no remote picture, so opening a note tells nobody on the network. A
link opens in the browser after a question. Notes protected by their own passphrase open after the passphrase and are saved sealed
again. Light and dark follow the system.

## Measured on the simulator

The app's self-check (`Services/FullSelfCheck.cs`, `BMB_E2E_SELFCHECK=1`) on an iOS 26.5 simulator of a MacBook Air M1 (JIT):
SQLite 3.53.3 with FTS5 and WAL; Argon2id at the vault's parameters (64 MiB, t=3, p=4) about 1.9–2.6 s; creating a vault about 5 s (two
derivations), unlocking about 2 s, a note written in 7 ms, both searches under 30 ms on 40 notes, an Ed25519 signature 1.8 ms; peak
memory footprint 170 MB. An iPhone 11 Pro (A13, ahead-of-time compiled) is expected at 3–6 s per Argon2id derivation - the reason for
Face ID unlock and the lock grace - and is not measured yet.

## Building, testing, running

On a Mac with Xcode and the .NET `ios` and `maui-ios` workloads:

```bash
scripts/build-ios-full.sh simulator            # -> mobile/BeeMemoryBank.FullIos/bin/Debug/net10.0-ios/iossimulator-arm64/BeeMemoryBank.FullIos.app
BMB_IOS_CODESIGN_KEY="Apple Development: …" BMB_IOS_PROVISION="iOS Team Provisioning Profile: *" \
  scripts/build-ios-full.sh device Release     # signed, for xcrun devicectl device install app (inside the desktop session)
BMB_REQUIRE_IOS_SCAN=1 dotnet test tests/BeeMemoryBank.FullIos.Tests   # also scans the built .app against the golden list
```

The simulator build runs on the JIT; a device build is compiled ahead of time with the interpreter kept for code made at run time
(Dapper's row readers), as the blind app (whose run on an iPhone 11 Pro showed Dapper working that way). Build a device app from a fresh
`obj/` after a change to trimming: the incremental build does not compile again the assemblies the trimmer copies unchanged, and the app
then aborts at launch (found with the blind app, see [docs/blind-node/IOS.md](../blind-node/IOS.md)). A Release build keeps the runtime's
messages (`UseSystemResourceKeys=false`), so a failed join or sync is explained in words, not as a resource key.

What the iPhone and Android ordinary apps have in common (the design's controls, the lookup of the strings, the join by code, the
auto-lock policy, the recovery key's owner, the database encryption) is in `mobile/BeeMemoryBank.Phone.Shared`; where the phones
differ, each app says how in its `IPhoneLook` or in a style.

`tests/BeeMemoryBank.FullIos.Tests` runs anywhere: the app's platform-free services (`Services/*.cs` and the shared library's: vault,
Face ID logic with an in-memory Keychain, auto-lock, notes, sync client, note rendering, the self-check) on real vaults, the boundary
(`docs/full-node/IOS-APP.golden.txt`), and what the app declares to iOS.

`tools/ios-e2e/ios_full_e2e.py` is the end-to-end check on a simulator: it starts a throwaway full node on the Mac (a published
`BeeMemoryBank.Api`, its own data folder, https on the LAN address under a self-signed key whose pin goes into a `bmb-join:` code), then
drives a Debug or `-p:BmbE2E=true` build of the app through environment variables at launch (a script cannot tap a simulator; the hooks,
`FullE2E.cs`, are compiled out of Release builds): self-check, join by code, a note each way, a conflict, a wrong and a right password,
lock, Face ID (the simulator's enrolled face, matching and not), leaving the app; screenshots of each screen, light and dark.

```bash
python3 tools/ios-e2e/ios_full_e2e.py --app <BeeMemoryBank.FullIos.app> --api <folder of BeeMemoryBank.Api.dll> --work <dir> --new-sim BMB-e2e
```

## Before it can be distributed

An App ID (`com.beememorybank.mobile`, the Android app's id), an Apple Distribution certificate and an App Store profile, an App Store
Connect record, the export-compliance answer (standard algorithms: AES-GCM, Ed25519, Argon2id, TLS), privacy labels (no data collected;
the privacy manifest is in the app), and a demo network for App Review (the app is useful alone after creating a vault, which helps).
A run on a real iPhone first: Argon2id speed, the ahead-of-time build with Dapper, Face ID with a real face, and the local-network prompt.
