using System.Security;
using System.Security.Cryptography;
using BeeMemoryBank.Core.Exceptions;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Boot;
using BeeMemoryBank.Vault.Sealed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Core.Services;

/// <param name="gate">The sealed database's lifecycle (docs/design/step-b-spec.md 5); null or a plain gate: the unlock is exactly the unlock of 2.5.</param>
/// <param name="bootDoors">The doors of the boot store, the source of the key slots while a sealed database is closed (spec 4.4 step 1).</param>
/// <param name="diagnostics">Where a refused door is recorded and the pair diagnosis (spec 4.4 step 5) is asked; the gate implements it.</param>
public class SessionService(
    IKeySlotRepository keySlotRepo,
    IServiceScopeFactory? scopeFactory = null,
    IRetiredMasterDekStore? retiredDekStore = null,
    IVaultGate? gate = null,
    IBootDoorStore? bootDoors = null,
    ISealedUnlockDiagnostics? diagnostics = null,
    ILogger<SessionService>? logger = null)
{
    private byte[]? _masterDek;
    private byte[]? _pendingClearDek;
    private readonly object _lock = new();

    // Retired-DEK cache for the DEK rotation race. When SwapMasterDek runs, the outgoing
    // DEK goes here for a bounded window. If a peer-applied event was wrapped with the old
    // DEK during the rotation window, EventApplier's wrap/unwrap path can ask
    // GetCandidateDeks() and try them in order until one succeeds. Tolerating the race
    // beats a write-fence lock around every wrap: that is more invasive and buys nothing,
    // because AES-GCM unwrap with a wrong key fails fast (~microseconds). Cap is small:
    // 3 retired DEKs ≈ at most 3 rotations within the retention window. Older entries
    // are evicted from the front so memory exposure stays bounded. All retired DEKs are
    // wiped on Lock() so a stolen process snapshot after explicit lock yields no keys.
    private readonly LinkedList<byte[]> _retiredDeks = new();
    private const int MaxRetiredDeks = 3;

    // Retired DEKs persisted by earlier rotations (IRetiredMasterDekStore), loaded at every unlock.
    // Not capped and not evicted like the cache above: they are what keeps a body that arrived under
    // an old key readable after this process restarts. Tried after the in-memory ones.
    private readonly List<byte[]> _persistedRetiredDeks = new();

    // Serialize concurrent UnlockAsync calls. Without this, two parallel attempts (browser
    // auto-retry, mobile + web simultaneously) both reach the lazy-rewrap branch and both
    // call UpdateSlotKeyAsync — wasted Argon2 work + last-writer-wins UPDATE on tbl_key_slot.
    private readonly SemaphoreSlim _unlockSemaphore = new(1, 1);
    private int _locking;   // under _lock: locks under way

    // Serializes recovery-key attempts among themselves (one at a time keeps the Argon2id memory they take
    // bounded) but NOT against unlock: that endpoint is anonymous, and a flood of guesses at it must queue
    // behind each other, never in front of an owner who is signing in.
    private readonly SemaphoreSlim _recoverySemaphore = new(1, 1);

    private Task _postUnlockCatchUp = Task.CompletedTask;

    /// <summary>
    /// Completes when every post-unlock catch-up started so far has finished. Integration tests
    /// await it before staging a pending rotation or restore: the unlock sweep is fire-and-forget,
    /// and on a slow machine it can otherwise run late and act on the row the test just staged.
    /// </summary>
    internal Task PostUnlockCatchUp
    {
        get { lock (_lock) return _postUnlockCatchUp; }
    }

    /// <summary>Adds catch-up work to <see cref="PostUnlockCatchUp"/>; finished work is dropped, not chained.</summary>
    private void TrackPostUnlockCatchUp(Task work)
    {
        lock (_lock)
            _postUnlockCatchUp = _postUnlockCatchUp.IsCompleted ? work : Task.WhenAll(_postUnlockCatchUp, work);
    }

    /// <summary>
    /// For the stop of a host, after <see cref="Lock"/>: waits, for at most <paramref name="limit"/>, until what an unlock left running in the
    /// background (the end of the open, the catch-up) is over. False when it still runs.
    /// </summary>
    public bool WaitForPostUnlockWork(TimeSpan limit) => Task.WaitAny([PostUnlockCatchUp], limit) == 0;

    public LegacyPasswordSlotMigrationService.MigrationResult? LastMigrationResult { get; private set; }

    /// <summary>
    /// Raised at the end of <see cref="Lock"/>, after every in-memory key has been wiped.
    /// Api-layer code subscribes to this (see SessionEndpoints.MapSessionEndpoints) to clear
    /// state that Core has no business knowing about but that must not outlive a lock either —
    /// e.g. ProtectedUnlockCache's cached per-article passphrases — without giving
    /// Core a dependency on Api-layer types. Fires for every caller of Lock(), not just the
    /// /api/session/lock endpoint: node reset, snapshot/network restore, and the process-shutdown
    /// hook all call it directly too, and each of those needs the same cleanup.
    /// </summary>
    public event Action? Locked;

    public bool IsUnlocked
    {
        get { lock (_lock) { return _masterDek != null; } }
    }

    /// <summary>
    /// Opens the vault for the WHOLE PROCESS. <see cref="IsUnlocked"/> is one flag shared by the web
    /// UI and every MCP agent — there is no per-caller session — so a successful call here unlocks
    /// the vault for everyone on this node, and also fires the post-unlock catch-up work
    /// (<see cref="TriggerPostUnlockCatchUp"/>).
    /// <para>
    /// Only call this where unlocking is the actual intent. To find out whether a password is
    /// correct — re-authentication before a dangerous operation, say — use
    /// <see cref="VerifyMasterPasswordAsync"/> instead. Used as a password check, this method turns
    /// the endpoint into a master-password oracle that unlocks the vault globally as a side effect
    /// of merely being asked, even when the operation itself then fails. The set of call sites is
    /// pinned by SessionUnlockCallSiteGuardTests in BeeMemoryBank.Core.Tests.
    /// </para>
    /// </summary>
    public async Task<bool> UnlockAsync(string password)
    {
        await _unlockSemaphore.WaitAsync();
        _unlocking = true;
        try
        {
            return (await UnlockCoreAsync(password)).Unlocked;
        }
        finally
        {
            _unlocking = false;
            _unlockSemaphore.Release();
        }
    }

    private volatile bool _unlocking;

    /// <summary>
    /// True while a sign-in or an unlock is opening the closed database, which takes long after an update (the copy, the migrations). Not
    /// for the short opening another action makes for itself.
    /// </summary>
    public bool IsBeingOpenedByAnUnlock => _unlocking && gate is { State: VaultState.Opening };

    /// <summary>
    /// Unlocks the vault for <c>/api/session/login</c> and reports which <c>tbl_key_slot.slot_id</c>
    /// opened it, so a sealed-node login for a replicated user reuses that Argon2 derivation
    /// without running a second KDF pass.
    /// </summary>
    public async Task<(bool Unlocked, int? OpenedSlotId)> OpenSessionForLoginAsync(string password)
    {
        await _unlockSemaphore.WaitAsync();
        _unlocking = true;
        try
        {
            return await UnlockCoreAsync(password);
        }
        finally
        {
            _unlocking = false;
            _unlockSemaphore.Release();
        }
    }

    /// <summary>
    /// Proves that <paramref name="password"/> opens a key slot this node accepts for unlocking
    /// (superadmin "user" slot, recovery, or legacy "password" slot) WITHOUT unlocking the shared
    /// session. For re-authentication before a dangerous operation (node reset, snapshot restore,
    /// whitelist revoke) — calling <see cref="UnlockAsync"/> there as a password check would leave
    /// the vault unlocked for every user and agent as a side effect of merely asking, even when the
    /// operation itself then failed. Same candidate-slot policy and the same "wrong password and
    /// not-permitted slot are indistinguishable" property as the real unlock; the derived DEK is wiped
    /// before returning.
    /// </summary>
    public async Task<bool> VerifyMasterPasswordAsync(string password)
    {
        await _unlockSemaphore.WaitAsync();
        try
        {
            var derived = await TryDeriveCoreAsync(password, recoveryOnly: false, leaveOpen: false);
            if (derived == null) return false;
            try
            {
                await UpgradeOpenedDoorAsync(derived.Slot, derived.TakeKek(), derived.Dek);
            }
            finally
            {
                Array.Clear(derived.Dek);
            }
            return true;
        }
        finally
        {
            _unlockSemaphore.Release();
        }
    }

    /// <summary>
    /// Opens ONLY a <c>recovery</c> key slot with <paramref name="recoveryKey"/> and hands the master
    /// DEK it unwraps to the caller, WITHOUT unlocking the shared session. This is the building block
    /// of the "forgot your password" flow: the caller needs the DEK for one purpose (to wrap it under
    /// a new password in the user's key slot), and the session must not end up open for the web UI
    /// and every agent just because someone proved they hold the recovery key — calling
    /// <see cref="UnlockAsync"/> there would do exactly that.
    /// <para>
    /// Same sentinel check and the same "wrong key and no recovery slot are indistinguishable" property
    /// as the real unlock; a key from another node's database unwraps nothing here. Only recovery
    /// slots are tried, so a user's password offered as a "recovery key" is refused. The caller owns the
    /// returned DEK buffer and must wipe it. Returns null when no recovery slot accepts the key.
    /// </para>
    /// <para>
    /// The result also names the OWNER of the slot that opened (<c>null</c> for a key issued before 2.12, whose slot has no owner):
    /// a recovery key is personal, and the password reset it powers may only reset that owner. The owner is read from the database
    /// row, which is authoritative even when the door itself was read from the boot store of a closed node.
    /// </para>
    /// </summary>
    public async Task<RecoveryKeyOpen?> TryOpenWithRecoveryKeyAsync(string recoveryKey)
    {
        await _recoverySemaphore.WaitAsync();
        try
        {
            var derived = await TryDeriveCoreAsync(recoveryKey, recoveryOnly: true, leaveOpen: false);
            if (derived == null) return null;
            await UpgradeOpenedDoorAsync(derived.Slot, derived.TakeKek(), derived.Dek);
            return new RecoveryKeyOpen(derived.Dek, derived.OwnerUserId);
        }
        finally
        {
            _recoverySemaphore.Release();
        }
    }

    private async Task<(bool Unlocked, int? OpenedSlotId)> UnlockCoreAsync(string password)
    {
        LastMigrationResult = null;
        long locksBefore;
        lock (_lock) locksBefore = _locks;

        // Somebody else has the database open for a moment (a password reset with a recovery key, a node reset): said before the password is
        // looked at. The check at the install covers one that opens, or gives its open back, while the key is being derived.
        if (gate is { IsSealed: true, State: VaultState.Opening }) throw new VaultBusyException(BusyWithAnotherAction);

        var derived = await TryDeriveCoreAsync(password, recoveryOnly: false, leaveOpen: true);
        if (derived == null) return (false, null);
        if (AfterDeriveForTests is { } pause) await pause();
        var dek = derived.Dek;
        var kek = derived.TakeKek();
        var openedSlotId = derived.Slot.SlotId;
        Task? completing;
        var installed = false;
        var busy = false;
        byte[]? current = null;
        // The KEK is zeroed on every path from here on: also when the bookkeeping of a sealed open below throws.
        try
        {
            lock (_lock)
            {
                var held = TryInstallKeyLocked(dek, derived.OpenedByGate, locksBefore);
                installed = ReferenceEquals(held, dek);
                current = (byte[]?)held?.Clone();   // this key, or the one a rotation installed since this password's door was read
                busy = held is null && _locking == 0 && _locks == locksBefore;   // refused although no lock came: the database's doing
            }
            // Locked while this unlock ran (longer than a lock waits for one), or being locked now: the lock has the last word.
            if (current is null)
            {
                if (derived.OpenedByGate) await gate!.GiveBackOpenAsync("locked");
                if (busy) throw new VaultBusyException(BusyWithAnotherAction);
                return (false, null);
            }

            // A sealed database the door just opened: the state moves to Importing at once (requests are served), the inbox import runs in the
            // background and is the first step of the post-unlock chain (spec 4.4 step 8).
            // The door's DEK fingerprint is written before the end of the open starts: the rewrite that ends it must find it.
            await RecordSealedUnlockAsync(derived);
            completing = derived.OpenedByGate ? CompleteOpen() : null;

            // A copy of the DEK for the upgrade: the session's own buffer is zeroed by a Lock() that may run meanwhile, and a door must never be
            // sealed to whatever is left in it.
            var upgradeDek = current;
            try
            {
                if (scopeFactory != null)
                {
                    using var scope = scopeFactory.CreateScope();
                    var migration = scope.ServiceProvider.GetRequiredService<LegacyPasswordSlotMigrationService>();
                    LastMigrationResult = await migration.MigrateIfNeededAsync();
                }
                // ADR 0012: the door this password just opened becomes a sealed door (after the legacy migration, which may have made it a user slot).
                await UpgradeOpenedDoorAsync(derived.Slot, kek, upgradeDek);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(upgradeDek);
            }
        }
        finally
        {
            if (kek != null) CryptographicOperations.ZeroMemory(kek);
            if (!installed) CryptographicOperations.ZeroMemory(dek);
            if (current is not null) CryptographicOperations.ZeroMemory(current);
        }
        await HealMissingSentinelAsync();
        TriggerPostUnlockCatchUp(completing);
        return (true, openedSlotId);
    }

    /// <summary>Result of attempting to open one user's door for authentication.</summary>
    public readonly record struct UserDoorOpenResult(byte[]? Dek, bool DerivationAttempted);

    /// <summary>
    /// Proves that <paramref name="password"/> opens one specific <c>user</c> door (<paramref name="slotId"/>)
    /// and yields a DEK matching this vault's sentinel (or current unlocked session DEK). Runs at most one Argon2
    /// derivation and does not unlock the session. Caller owns and clears the returned DEK buffer.
    /// </summary>
    public async Task<UserDoorOpenResult> TryOpenUserDoorAsync(int slotId, string password)
    {
        var slot = (await keySlotRepo.GetAllAsync()).FirstOrDefault(s => s.SlotId == slotId);
        if (slot is null
            || !string.Equals(slot.SlotType, KeySlotTypes.User, StringComparison.Ordinal)
            || slot.Salt is null || slot.Salt.Length == 0
            || !slot.ArgonMemory.HasValue || !slot.ArgonIterations.HasValue || !slot.ArgonParallelism.HasValue)
        {
            return new UserDoorOpenResult(null, false);
        }

        try
        {
            KeyDerivation.ValidateUntrustedParameters(slot.ArgonMemory.Value, slot.ArgonIterations.Value, slot.ArgonParallelism.Value);
        }
        catch (CryptographicException ex)
        {
            throw new SecurityException("Key slot has invalid KDF parameters; refusing authentication.", ex);
        }

        byte[]? kek = null;
        byte[]? dek = null;
        try
        {
            kek = KeyDerivation.DeriveKek(
                password, slot.Salt,
                slot.ArgonMemory.Value, slot.ArgonIterations.Value, slot.ArgonParallelism.Value);
            dek = Doors.OpenSlot(slot, kek);

            if (IsUnlocked)
            {
                var sessionDek = GetMasterDek();
                try
                {
                    if (CryptographicOperations.FixedTimeEquals(dek, sessionDek))
                        return new UserDoorOpenResult(dek, true);
                    Array.Clear(dek);
                    dek = null;
                    return new UserDoorOpenResult(null, true);
                }
                finally
                {
                    Array.Clear(sessionDek);
                }
            }

            if (scopeFactory != null)
            {
                using var sentinelScope = scopeFactory.CreateScope();
                var nodeIdentityRepo = sentinelScope.ServiceProvider.GetRequiredService<INodeIdentityRepository>();
                var sentinel = await nodeIdentityRepo.GetSentinelAsync();
                if (!MasterKeyManager.IsSentinelMissing(sentinel))
                {
                    if (MasterKeyManager.VerifySentinel(sentinel!, dek))
                        return new UserDoorOpenResult(dek, true);

                    var rewrapService = sentinelScope.ServiceProvider.GetService<ILazySlotRewrapService>();
                    if (rewrapService != null)
                    {
                        var result = await rewrapService.TryRewrapAsync(slot, kek, dek, sentinel!);
                        if (result.Success && result.RewrappedDek != null)
                        {
                            Array.Clear(dek);
                            dek = result.RewrappedDek;
                            return new UserDoorOpenResult(dek, true);
                        }
                    }

                    Array.Clear(dek);
                    dek = null;
                    return new UserDoorOpenResult(null, true);
                }
            }

            return new UserDoorOpenResult(dek, true);
        }
        catch (KdfBusyException)
        {
            if (dek != null) Array.Clear(dek);
            throw;
        }
        catch (CryptographicException)
        {
            if (dek != null) Array.Clear(dek);
            return new UserDoorOpenResult(null, true);
        }
        finally
        {
            if (kek != null) Array.Clear(kek);
        }
    }

    /// <summary>
    /// The upgrade of ADR 0012 at the first successful use of a password or recovery door: a v1 door that just opened is sealed again as a
    /// v2 door for the same secret (same salt and Argon2 parameters, same slot id), in the door-replacement order (<see cref="SlotDoors.ReplaceSlotDoorAsync"/>),
    /// and a door whose DEK was unknown gets its fingerprint. Only while the database is open and the session holds the current DEK; the row
    /// is replaced only while it still holds the door that was opened. Best effort: a failure is logged and the door stays as it was, and
    /// it is tried again at the next use. <paramref name="currentDek"/> is the DEK the open proved against the sentinel (kept by the caller);
    /// <paramref name="kek"/> is cleared.
    /// </summary>
    private async Task UpgradeOpenedDoorAsync(MasterKeyStore opened, byte[]? kek, byte[] currentDek)
    {
        try
        {
            // Only with the database open: a check that borrowed a closed sealed database has given it back.
            if (kek is null || BootDoorSource) return;
            using var scope = scopeFactory?.CreateScope();
            var row = (await keySlotRepo.GetAllAsync()).FirstOrDefault(s => s.SlotId == opened.SlotId);
            if (row is null || !row.EncryptedMasterDek.AsSpan().SequenceEqual(opened.EncryptedMasterDek)) return;   // replaced meanwhile
            // Without a mirror (a plain node, or a host that registers none) the replacement is the plain row update; the watcher of a sealed
            // node catches up with it as with any other writer.
            await SlotDoors.UpgradeOpenedSlotAsync(keySlotRepo, scope?.ServiceProvider.GetService<IUnlockMaterialMirror>(), row, kek, currentDek, logger);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "A door could not be upgraded at its use ({Type}); it stays as it was and is tried again next time.", ex.GetType().Name);
        }
        finally
        {
            if (kek is not null) CryptographicOperations.ZeroMemory(kek);
        }
    }

    /// <summary>
    /// A vault older than the sentinel has none (<c>tbl_node_identity.sentinel_value</c> is NULL; see <c>InitializationService.IsInitializedAsync</c>),
    /// and the checks that name the master key through it (the key envelope of a snapshot, the verification of an encrypted copy) then have nothing
    /// to work with. It is made here, once, and only from an OPEN session that a password has just opened: the slot's AES-GCM tag has proved that
    /// password and key belong together, and the database is open. Never from a door without a password (an agent key, OS auto-unlock) and never
    /// from <see cref="VerifyMasterPasswordAsync"/>, which opens nothing; those leave the vault as it is and the next password unlock heals it.
    /// A failure is logged and does not fail the unlock: the vault is as usable as it was.
    /// </summary>
    private async Task HealMissingSentinelAsync()
    {
        if (scopeFactory == null || !IsUnlocked) return;
        byte[]? dek = null;
        try
        {
            using var scope = scopeFactory.CreateScope();
            var identity = scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>();
            if (!MasterKeyManager.IsSentinelMissing(await identity.GetSentinelAsync())) return;
            if (await identity.GetAsync() is null) return;   // no identity row yet: nothing to store it in
            dek = GetMasterDek();
            var sentinel = MasterKeyManager.ComputeSentinel(dek);
            if (!MasterKeyManager.VerifySentinel(sentinel, dek)) return;
            if (await identity.StoreSentinelIfMissingAsync(sentinel))
                logger?.LogInformation("The vault had no sentinel (it is older than the check); one was made from the key of this unlock.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "The missing sentinel of this vault could not be made at unlock ({Type}); the unlock goes on.", ex.GetType().Name);
        }
        finally
        {
            if (dek != null) CryptographicOperations.ZeroMemory(dek);
        }
    }

    /// <summary>
    /// What a door gave: the master DEK, the boot door when the database was closed, whether the gate opened it for this call, the slot row
    /// that opened and its KEK (for the upgrade of ADR 0012; <see cref="TakeKek"/> hands it over once, the taker clears it).
    /// </summary>
    /// <param name="DoorDekFingerprint">The DEK the door itself yielded (before a lazy rewrap moved the session on to the current one): what its boot copy names.</param>
    /// <param name="OwnerUserId">The owner of the slot that opened, from the database row (null for a door with no owner, e.g. a pre-2.12 recovery key).</param>
    private sealed record Derived(byte[] Dek, BootDoor? Door, bool OpenedByGate, MasterKeyStore Slot, byte[]? Kek, string? DoorDekFingerprint = null, int? OwnerUserId = null)
    {
        private byte[]? _kek = Kek;

        public byte[]? TakeKek()
        {
            var kek = _kek;
            _kek = null;
            return kek;
        }
    }

    /// <summary>True while a sealed database is closed: the key slots are then read from the boot store (spec 4.4 step 1).</summary>
    private bool BootDoorSource => gate is { IsSealed: true } && bootDoors != null && gate.State is VaultState.Closed or VaultState.Closing;

    private async Task<List<(MasterKeyStore Slot, BootDoor? Door)>> ListSlotsAsync(bool recoveryOnly)
    {
        if (BootDoorSource)
        {
            var doors = await bootDoors!.ListAsync();
            return doors
                .Where(d => d.Kind == BootDoorKinds.Slot && d.SlotType is not null && (!recoveryOnly || d.SlotType == "recovery"))
                .Select(d => (new MasterKeyStore
                {
                    SlotId = (int)d.SourceId,
                    SlotType = d.SlotType!,
                    EncryptedMasterDek = d.EncryptedMasterDek,
                    IV = d.Iv,
                    Salt = d.Salt,
                    ArgonMemory = d.ArgonMemory,
                    ArgonIterations = d.ArgonIterations,
                    ArgonParallelism = d.ArgonParallelism,
                    DoorVersion = d.DoorVersion,
                    DoorPublicKey = d.DoorPublicKey,
                    DekFingerprint = d.DekFingerprint,
                }, (BootDoor?)d))
                .ToList();
        }
        return (await keySlotRepo.GetAllAsync()).Select(s => (s, (BootDoor?)null)).ToList();
    }

    /// <param name="leaveOpen">A sealed database that was closed stays open after a success (an unlock); false: it is opened for the checks only (a verify, a recovery) and closed again.</param>
    private async Task<Derived?> TryDeriveCoreAsync(string password, bool recoveryOnly, bool leaveOpen)
    {
        var fromBoot = BootDoorSource;
        var candidates = await ListSlotsAsync(recoveryOnly);
        var trySlots = candidates
            .Where(c => c.Slot.Salt != null && c.Slot.ArgonMemory.HasValue && (!recoveryOnly || c.Slot.SlotType == "recovery"))
            .ToList();

        foreach (var (slot, door) in trySlots)
        {
            try
            {
                KeyDerivation.ValidateUntrustedParameters(slot.ArgonMemory!.Value, slot.ArgonIterations!.Value, slot.ArgonParallelism!.Value);
            }
            catch (System.Security.Cryptography.CryptographicException ex)
            {
                throw new SecurityException("Key slot has invalid KDF parameters; refusing to unlock.", ex);
            }

            byte[]? kek = null;
            byte[]? unwrappedDek = null;
            // The row as the lazy rewrap left it: the upgrade after the unlock replaces the row only while it holds the door that
            // was opened, so the slot it is given must be the one written by the rewrap, not the one read before it.
            MasterKeyStore? rewrappedSlot = null;
            try
            {
                kek = KeyDerivation.DeriveKek(
                    password,
                    slot.Salt!,
                    slot.ArgonMemory!.Value,
                    slot.ArgonIterations!.Value,
                    slot.ArgonParallelism!.Value);

                unwrappedDek = Doors.OpenSlot(slot, kek);
            }
            catch (KdfBusyException)
            {
                // "Too busy to check", not "wrong password" -- let the caller report it as such.
                if (kek != null) Array.Clear(kek);
                throw;
            }
            catch
            {
                // Wrong password for this slot. Wipe the derived KEK before moving on so failed
                // login attempts don't accumulate key material on the heap until GC runs.
                if (kek != null) Array.Clear(kek);
                continue;
            }

            byte[] currentCandidate = unwrappedDek!;
            var doorDekFingerprint = DekFingerprint.Of(currentCandidate);
            bool sentinelMatch = false;
            bool authorized = true;
            var openedByGate = false;
            IAsyncDisposable? lease = null;
            // A slot read from the database already names its owner; a boot-store copy does not, and is filled from the row below.
            int? ownerUserId = slot.OwnerUserId;

            try
            {
                if (fromBoot)
                {
                    // Spec 4.4 step 3: the master DEK this door yielded unwraps the database key (a wrapper of the current generation) and
                    // the database opens. No wrapper, or a key that does not open the file: this door is refused like a wrong password.
                    var refusal = await OpenSealedAsync(unwrappedDek!, leaveOpen, l => lease = l);
                    if (refusal is not null)
                    {
                        await RecordRefusalAsync(refusal);
                        Array.Clear(currentCandidate, 0, currentCandidate.Length);
                        Array.Clear(kek, 0, kek.Length);
                        continue;
                    }
                    openedByGate = leaveOpen;
                }

                if (scopeFactory != null)
                {
                    using var sentinelScope = scopeFactory.CreateScope();
                    var nodeIdentityRepo = sentinelScope.ServiceProvider.GetRequiredService<INodeIdentityRepository>();
                    var sentinel = await nodeIdentityRepo.GetSentinelAsync();

                    if (!MasterKeyManager.IsSentinelMissing(sentinel))
                    {
                        // VerifySentinel decrypts the stored sentinel using the candidate DEK —
                        // ComputeSentinel can't be byte-compared because it generates a fresh random
                        // IV every call.
                        sentinelMatch = MasterKeyManager.VerifySentinel(sentinel!, currentCandidate);

                        if (!sentinelMatch)
                        {
                            var rewrapService = sentinelScope.ServiceProvider.GetService<ILazySlotRewrapService>();
                            if (rewrapService != null)
                            {
                                var result = await rewrapService.TryRewrapAsync(slot, kek, currentCandidate, sentinel!);
                                if (result.Success && result.RewrappedDek != null)
                                {
                                    Array.Clear(currentCandidate, 0, currentCandidate.Length);
                                    currentCandidate = result.RewrappedDek;
                                    sentinelMatch = true;
                                    rewrappedSlot = (await keySlotRepo.GetAllAsync()).FirstOrDefault(s => s.SlotId == slot.SlotId);
                                }
                            }
                        }
                    }
                    else
                    {
                        sentinelMatch = true;
                    }

                    // SECURITY: only a superadmin may unlock the shared, process-wide vault
                    // session — the same policy SessionEndpoints' /login enforces (a
                    // non-superadmin gets 403 "Server is locked" there instead of ever reaching
                    // UnlockAsync); without this check /unlock would accept ANY slot whose
                    // password matched. Checked HERE rather than via an X-User-Role header or any
                    // other caller-supplied claim, because this is the one point that cannot be
                    // lied to: the password has just been cryptographically proven (KEK unwrap +
                    // sentinel match) to belong to THIS row in tbl_key_slot, so asking tbl_user
                    // who owns the slot is authoritative regardless of what the caller claims.
                    //
                    // Only "user" slots need this check. "recovery" and legacy pre-migration
                    // "password" slots are intentionally exempt: a recovery key is never tied to
                    // any user account (it's the sole break-glass path back into the vault —
                    // rejecting it here would be a self-inflicted lockout), and a legacy
                    // "password" slot predates the user table / role concept — it IS the
                    // superadmin-equivalent credential until LegacyPasswordSlotMigrationService
                    // converts it to a "user" slot on a synthetic admin account. UserService only
                    // ever keeps a "user" slot for a superadmin (CreateUserAsync /
                    // RewrapOrProvisionKeySlotAsync / ProvisionMissingKeySlotAsync; UpdateUserAsync
                    // deletes the slot on demotion), so this is defence in depth against a future
                    // bug or hand-edited DB row — cheap enough to check unconditionally.
                    if (sentinelMatch && slot.SlotType == "user")
                    {
                        // GetRequiredService, not GetService: if IUserRepository is somehow not
                        // registered, this check cannot answer "is this slot's owner a
                        // superadmin?" — and a security check that cannot answer must not answer
                        // "yes". Throwing fails the unlock closed rather than silently letting
                        // every "user" slot through. Every real host registers it via AddStorage().
                        var userRepo = sentinelScope.ServiceProvider.GetRequiredService<IUserRepository>();
                        var owner = (await userRepo.ListActiveAsync())
                            .FirstOrDefault(u => u.KeySlotId == slot.SlotId);
                        authorized = owner != null && owner.Role == UserRoles.Superadmin;
                    }

                    // Spec 4.4 step 6: a door of the boot store is a copy; the slot it names must still be a row of the database (any
                    // content: a replaced slot is accepted once, 4.3). A door the sealed database no longer knows opens nothing.
                    if (fromBoot && sentinelMatch && authorized)
                    {
                        var row = (await keySlotRepo.GetAllAsync()).FirstOrDefault(s => s.SlotId == slot.SlotId);
                        authorized = row != null;
                        // The database is the authority on a door's owner; the boot copy does not carry it.
                        if (row != null) ownerUserId = row.OwnerUserId;
                    }
                }
                else
                {
                    sentinelMatch = true;
                }

                // A wrong password and a correct-password-but-not-permitted slot must be
                // indistinguishable to the caller: both just fall through to the next candidate
                // slot here, and if nothing else matches, UnlockAsync returns false exactly like
                // a plain wrong-password attempt — no separate error path that would turn this
                // endpoint into an oracle for "is this someone else's valid password".
                if (!sentinelMatch || !authorized)
                {
                    if (fromBoot) await RefuseOpenDoorAsync(openedByGate, lease, VaultOpenRefusals.DoorNotAuthorized);
                    Array.Clear(currentCandidate, 0, currentCandidate.Length);
                    Array.Clear(kek, 0, kek.Length);
                    continue;
                }

                // An unlock keeps the database open (the caller completes it); a check only borrowed it.
                if (fromBoot && !leaveOpen && lease != null) await lease.DisposeAsync();
                // hand on the row as the lazy rewrap wrote it (rewrappedSlot ?? slot), so a straggler door upgraded during this unlock is
                // seen as v2. carry the slot's owner (ownerUserId) so a recovery key opens as RecoveryKeyOpen and resets only its owner.
                return new Derived(currentCandidate, door, openedByGate, rewrappedSlot ?? slot, kek, doorDekFingerprint, ownerUserId);
            }
            catch
            {
                if (fromBoot) await RefuseOpenDoorAsync(openedByGate, lease, null);
                Array.Clear(currentCandidate, 0, currentCandidate.Length);
                if (kek != null) Array.Clear(kek, 0, kek.Length);
                throw;
            }
        }
        return null;
    }

    // ---- the sealed database (docs/design/step-b-spec.md 4.4, 4.7) ------------------------------------------------------------------------

    /// <summary>
    /// Opens the closed database with a master DEK a door yielded: for an unlock through the gate (stays open), for a check through a temporary
    /// open (closed again with the lease). Returns the refusal code, or null when it is open.
    /// </summary>
    private async Task<string?> OpenSealedAsync(byte[] masterDek, bool leaveOpen, Action<IAsyncDisposable> lease)
    {
        if (gate is null) return VaultOpenRefusals.Broken;
        if (leaveOpen)
        {
            var result = await gate.OpenAsync(masterDek);
            if (result.Opened) return null;
            if (result.Refusal == VaultOpenRefusals.Busy) throw new VaultBusyException();
            return result.Refusal ?? VaultOpenRefusals.NoWrapper;
        }
        try
        {
            lease(await gate.OpenTemporarilyAsync(masterDek));
            return null;
        }
        catch (VaultKeyMismatchException)
        {
            return VaultOpenRefusals.KeyMismatch;
        }
        catch (VaultSealedException)
        {
            return VaultOpenRefusals.NoWrapper;
        }
    }

    /// <summary>
    /// A door that opened the database and was then refused: the pair diagnosis names the reason, the database closes again (spec 4.4 steps 5-7),
    /// unless another action has it open for a moment - then it stays that action's.
    /// </summary>
    private async Task RefuseOpenDoorAsync(bool openedByGate, IAsyncDisposable? lease, string? code)
    {
        if (code is not null)
        {
            var reason = code;
            try
            {
                if (diagnostics != null && gate is { IsSealed: true } && await diagnostics.IsDatabaseOlderThanBootStoreAsync())
                {
                    reason = VaultOpenRefusals.StoreStale;
                    logger?.LogWarning("The unlock was refused and the database is older than its boot store: restore the data directory from one backup set.");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger?.LogDebug(ex, "The pair diagnosis failed."); }
            await RecordRefusalAsync(reason);
        }
        if (lease != null) await lease.DisposeAsync();
        else if (openedByGate && gate != null) await gate.GiveBackOpenAsync("refused");
    }

    private async Task RecordRefusalAsync(string code)
    {
        logger?.LogWarning("An unlock of the encrypted database was refused ({Code}).", code);
        if (diagnostics != null) await diagnostics.RecordRefusalAsync(code);
    }

    /// <summary>Starts the end of the open (spec 4.4 step 8). The state change is synchronous; the returned task is the inbox import.</summary>
    private Task? CompleteOpen()
    {
        try
        {
            return gate!.CompleteOpenAsync();
        }
        catch (InvalidOperationException ex)
        {
            logger?.LogWarning(ex, "The database was closed again before the unlock finished.");
            return null;
        }
    }

    /// <summary>After a successful unlock: which master DEK the door yielded (spec 3.4) and the cleared last refusal. Best effort.</summary>
    private async Task RecordSealedUnlockAsync(Derived derived)
    {
        if (!derived.OpenedByGate) return;
        try
        {
            // The DEK this door yields, not the session's: after a lazy rewrap they differ, and a boot copy that named the newer DEK would let
            // the pruning rule drop the wrapper this very copy needs (ADR 0012).
            if (derived.Door is { } door && bootDoors != null)
                await bootDoors.SetDekFingerprintAsync(door.DoorId, derived.DoorDekFingerprint ?? DekFingerprint.Of(derived.Dek));
            if (diagnostics != null) await diagnostics.RecordRefusalAsync(null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogDebug(ex, "The unlock was not recorded in the boot store (the rewrite repairs it).");
        }
    }

    /// <summary>
    /// Opens a closed sealed database for a forgotten-password reset (docs/design/step-b-spec.md 3.7): the recovery key's door opens it
    /// temporarily, the session stays locked, and the lease closes it again. Null when the node is not sealed and closed, or no recovery slot
    /// accepts the key (the caller then answers like any other refusal).
    /// </summary>
    public Task<IAsyncDisposable?> OpenForRecoveryAsync(string recoveryKey) => OpenTemporarilyBySecretAsync(recoveryKey, recoveryOnly: true);

    /// <summary>
    /// Opens a closed sealed database for one action that needs the master password but must not unlock the session (the node reset, a CLI verb;
    /// spec 5.7, 13.1): a door the password opens (a superadmin's slot, a recovery slot, the legacy slot) gives the master DEK, the gate opens
    /// temporarily with it, and the lease closes it again. Null when the node is not sealed and closed or no door accepts the password.
    /// </summary>
    public Task<IAsyncDisposable?> OpenForPasswordAsync(string password) => OpenTemporarilyBySecretAsync(password, recoveryOnly: false);

    private async Task<IAsyncDisposable?> OpenTemporarilyBySecretAsync(string secret, bool recoveryOnly)
    {
        if (!BootDoorSource) return null;
        await _recoverySemaphore.WaitAsync();
        try
        {
            var candidates = (await ListSlotsAsync(recoveryOnly)).Where(c => c.Slot.Salt != null && c.Slot.ArgonMemory.HasValue).ToList();
            foreach (var (slot, _) in candidates)
            {
                byte[]? kek = null;
                byte[]? dek = null;
                try
                {
                    KeyDerivation.ValidateUntrustedParameters(slot.ArgonMemory!.Value, slot.ArgonIterations!.Value, slot.ArgonParallelism!.Value);
                    kek = KeyDerivation.DeriveKek(secret, slot.Salt!, slot.ArgonMemory!.Value, slot.ArgonIterations!.Value, slot.ArgonParallelism!.Value);
                    dek = Doors.OpenSlot(slot, kek);
                    return await gate!.OpenTemporarilyAsync(dek);
                }
                catch (KdfBusyException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not VaultBusyException)
                {
                    // Not this slot's key, or a key the boot store has no wrapper for: the next slot, then the generic refusal.
                    logger?.LogDebug(ex, "A slot did not open the database.");
                }
                finally
                {
                    if (kek != null) Array.Clear(kek);
                    if (dek != null) Array.Clear(dek);
                }
            }
            return null;
        }
        finally
        {
            _recoverySemaphore.Release();
        }
    }

    /// <summary>
    /// The no-password form of <see cref="UnlockAsync"/> for a master DEK a door of the boot store yielded (an agent key, OS auto-unlock, the
    /// update hand-off, "start unlocked after a restart", the iPhone's quick unlock; docs/design/step-b-spec.md 4.7). On a sealed node whose
    /// database is closed it opens first, then checks the sentinel (the order of the old paths is reversed), then the door (the slot or the agent
    /// row must still exist and may unlock), and only then installs the DEK; any refusal closes the database again and returns false. On a plain
    /// node it checks the sentinel and installs. The caller keeps <paramref name="masterDek"/> and clears it; the session holds its own copy.
    /// </summary>
    public async Task<bool> TryUnlockWithDekAsync(byte[] masterDek, BootDoor? door, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(masterDek);
        await _unlockSemaphore.WaitAsync(ct);
        try
        {
            if (IsUnlocked) return true;

            long locksBefore;
            lock (_lock) locksBefore = _locks;
            var openedByGate = false;
            if (gate is { IsSealed: true } && !gate.IsUsable)
            {
                var refusal = await OpenSealedAsync(masterDek, leaveOpen: true, _ => { });
                if (refusal is not null)
                {
                    await RecordRefusalAsync(refusal);
                    return false;
                }
                openedByGate = true;
            }

            bool ok;
            try
            {
                ok = await SentinelMatchesAsync(masterDek) && (door is null || await DoorStillAuthorizedAsync(door));
            }
            catch
            {
                if (openedByGate) await gate!.GiveBackOpenAsync("refused");
                throw;
            }
            if (!ok)
            {
                if (openedByGate) await RefuseOpenDoorAsync(openedByGate: true, lease: null, VaultOpenRefusals.DoorNotAuthorized);
                return false;
            }

            var own = (byte[])masterDek.Clone();
            byte[]? held;
            lock (_lock) held = TryInstallKeyLocked(own, openedByGate, locksBefore);
            if (held is null)
            {
                CryptographicOperations.ZeroMemory(own);
                if (openedByGate) await gate!.GiveBackOpenAsync("locked");
                return false;
            }
            if (openedByGate)
                await RecordSealedUnlockAsync(new Derived(own, door, true, new MasterKeyStore(), null));
            if (!ReferenceEquals(held, own)) CryptographicOperations.ZeroMemory(own);   // a newer key stayed
            var completing = openedByGate ? CompleteOpen() : null;
            TriggerPostUnlockCatchUp(completing);
            return true;
        }
        finally
        {
            _unlockSemaphore.Release();
        }
    }

    private async Task<bool> SentinelMatchesAsync(byte[] masterDek)
    {
        if (scopeFactory == null) return true;
        using var scope = scopeFactory.CreateScope();
        var sentinel = await scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>().GetSentinelAsync();
        return MasterKeyManager.IsSentinelMissing(sentinel) || MasterKeyManager.VerifySentinel(sentinel!, masterDek);
    }

    /// <summary>Spec 4.4 step 6 for a door that came with a DEK: a slot still in the database that may unlock, or an agent that may.</summary>
    private async Task<bool> DoorStillAuthorizedAsync(BootDoor door)
    {
        if (scopeFactory == null) return false;   // a door cannot be judged without the database: refuse
        using var scope = scopeFactory.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<IUserRepository>();

        if (door.Kind == BootDoorKinds.Slot)
        {
            var slot = (await keySlotRepo.GetAllAsync()).FirstOrDefault(s => s.SlotId == door.SourceId);
            if (slot == null) return false;
            if (slot.SlotType != "user") return true;
            var owner = (await users.ListActiveAsync()).FirstOrDefault(u => u.KeySlotId == slot.SlotId);
            return owner != null && owner.Role == UserRoles.Superadmin;
        }

        if (door.Kind == BootDoorKinds.Agent && door.KeyHash is { Length: > 0 } keyHash)
        {
            var agent = await scope.ServiceProvider.GetRequiredService<IAgentRepository>().GetByKeyHashAsync(keyHash);
            if (agent == null || agent.Id != door.SourceId || agent.Status != "A" || !agent.CanAutoUnlock) return false;
            var owner = await users.GetByIdAsync(agent.OwnerUserId);
            return owner != null && owner.IsActive && owner.Role == UserRoles.Superadmin;
        }
        return false;
    }

    /// <summary>
    /// The no-password form of <see cref="UnlockAsync"/>, for callers that already hold an unwrapped
    /// master DEK (OS auto-unlock, agent-token unlock). Same process-wide effect: the vault opens for
    /// the web UI and every MCP agent at once, not just for whoever called. Ownership of
    /// <paramref name="masterDek"/> transfers to this instance — do not wipe or reuse the buffer
    /// afterwards.
    /// <para>
    /// Nothing is verified here: the caller must already have established that the DEK is the right
    /// one. OS auto-unlock checks it against the sentinel; the agent path relies on the AES-GCM tag,
    /// which fails to authenticate for a wrong API key. This is never the way to test a credential —
    /// see <see cref="VerifyMasterPasswordAsync"/>.
    /// </para>
    /// </summary>
    public void UnlockWithDek(byte[] masterDek)
    {
        lock (_lock)
        {
            // This key came without opening anything, so a database that is still "opening" is somebody else's.
            if (!ReferenceEquals(TryInstallKeyLocked(masterDek, openedByGate: false), masterDek))
            {
                if (!ReferenceEquals(masterDek, _masterDek)) CryptographicOperations.ZeroMemory(masterDek);
                return;
            }
        }
        TriggerPostUnlockCatchUp();
    }

    private const string BusyWithAnotherAction = "This node is busy with another operation. Try again in a moment.";

    /// <summary>
    /// The one check of whether an unlock may put its key into the session, and the one place it does. Returns the key the session holds after the
    /// call: <paramref name="dek"/> itself, which the session then owns, or a newer one that stays (an unlock that read its door before a rotation
    /// committed must not put the old key back). Null, with nothing changed, when no key may enter now: while a lock is under way, after a lock that
    /// came since the caller began (<paramref name="locksSeen"/>), and over a sealed database that is closed, closing, or being opened by somebody
    /// else - "opening" is good enough only when this unlock opened it (<paramref name="openedByGate"/>). Otherwise the key would stay in memory
    /// behind a closed database, with the session saying it is unlocked. Call under <c>_lock</c>.
    /// </summary>
    private byte[]? TryInstallKeyLocked(byte[] dek, bool openedByGate, long? locksSeen = null)
    {
        if (_locking > 0 || (locksSeen is { } seen && seen != _locks)) return null;
        if (gate is { IsSealed: true, State: var state }   // read once: the gate moves on its own
            && (state is VaultState.Closed or VaultState.Closing || (state == VaultState.Opening && !openedByGate)))
            return null;
        if (_masterDek != null)
        {
            if (ReferenceEquals(_masterDek, dek)) return _masterDek;
            if (_retiredDeks.Concat(_persistedRetiredDeks).Any(old => old.AsSpan().SequenceEqual(dek))) return _masterDek;
            Array.Clear(_masterDek);
        }
        _masterDek = dek;
        LoadPersistedRetiredDeksLocked();
        return _masterDek;
    }

    /// <summary>
    /// Opens every retired master DEK stored by earlier rotations with the current key. A row that
    /// does not open (sealed under a key this node never had) is skipped: it can only mean the row
    /// is foreign or damaged, and the unlock must not fail over a key that exists only as a fallback.
    /// Called under <c>_lock</c> right after <c>_masterDek</c> is set.
    /// </summary>
    private void LoadPersistedRetiredDeksLocked()
    {
        foreach (var old in _persistedRetiredDeks) Array.Clear(old);
        _persistedRetiredDeks.Clear();
        if (retiredDekStore == null || _masterDek == null) return;

        IReadOnlyList<(string Name, byte[]? Wrapped, byte[]? Iv)> rows;
        try { rows = retiredDekStore.ListWrapped(); }
        catch { return; } // a store failure must not fail the unlock; reads just have fewer keys to try

        foreach (var (name, wrapped, iv) in rows)
        {
            if (NodeDataKeyEnvelope.TryUnwrap(name, wrapped, iv, _masterDek) is { } dek)
                _persistedRetiredDeks.Add(dek);
        }
    }

    /// <summary>
    /// Post-unlock catch-up work, shared by the password unlock and <see cref="UnlockWithDek"/>
    /// (OS auto-unlock, agent-token unlock). A node that ONLY ever unlocks via one of the latter —
    /// exactly the auto-unlock server-mode use case — must still retry a DEK rotation auto-accept
    /// or network-restore that was pending while it was locked, and migrate a legacy v=0
    /// plaintext node identity key. All three are idempotent/safe-to-retry, so running them
    /// unconditionally on every unlock is safe.
    /// </summary>
    private void TriggerPostUnlockCatchUp(Task? openCompletion = null)
    {
        if (scopeFactory == null) return;
        var capturedScopeFactory = scopeFactory;

        // On a sealed node the chain starts after the inbox import has replayed what was received while the database was closed
        // (docs/design/step-b-spec.md 4.4 step 8, 14.4 item 6): the drain of held events and the rest see the log as an open node has it.
        async Task AfterOpenAsync()
        {
            if (openCompletion == null) return;
            try { await openCompletion; }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger?.LogWarning(ex, "The end of the database open failed; the catch-up goes on."); }
        }

        // Retry any deferred auto-accept DEK rotations whose COMMIT arrived while the
        // session was locked. Then publish this node's own pending metadata key (spec 4.4), then apply the events held while
        // locked (docs/design/step-a-spec.md 6.7), in this order: a metadata key of the rotation just accepted opens only once the
        // rotation's DEK is in the session.
        TrackPostUnlockCatchUp(Task.Run(async () =>
        {
            await AfterOpenAsync();
            try
            {
                using var s = capturedScopeFactory.CreateScope();
                try
                {
                    var dekApplier = s.ServiceProvider.GetService<IDekRotationApplier>();
                    if (dekApplier != null)
                    {
                        await dekApplier.RetryPendingAutoAcceptsAsync();
                        await dekApplier.RetryFailedAutoAcceptsAsync();
                    }
                }
                catch { /* logged inside the applier */ }
                // A DEK rotation this node started and could not finish publishing the new metadata key for (a crash, a failed
                // write): the step is repeated now that the new DEK is back in the session, before anything else is written
                // sealed (spec 4.4). Failures are logged and retried by the service's own timer.
                try
                {
                    var publish = s.ServiceProvider.GetService<BeeMemoryBank.Vault.Metadata.MetadataKeyPublishService>();
                    if (publish != null) await publish.TryPublishAsync();
                }
                catch { /* logged inside the service */ }
                // ...and then the rest of that rotation (completion audit, Completed, compaction), which a restart would otherwise
                // have taken with it: it is read from the record the rotation's own transaction wrote.
                try
                {
                    var dekApplier = s.ServiceProvider.GetService<IDekRotationApplier>();
                    if (dekApplier != null) await dekApplier.FinishPendingCompletionAsync();
                }
                catch { /* logged inside the applier; its own timer repeats it */ }
                // ADR 0012: the OS and server auto-unlock doors seal themselves again as v2 doors now that the node is open and holds
                // the current DEK (after any pending rotation above).
                foreach (var upgrade in s.ServiceProvider.GetServices<IUnlockedDoorUpgrade>())
                {
                    try { await upgrade.UpgradeAsync(); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { logger?.LogDebug(ex, "A door upgrade failed; it is tried at the next unlock."); }
                }
                try
                {
                    var sharedDoorsApplier = s.ServiceProvider.GetService<ISharedDoorsApplier>();
                    if (sharedDoorsApplier != null) await sharedDoorsApplier.ApplyPendingAsync();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogWarning(ex, "Applying pending shared doors at unlock failed; retried on next delivery or unlock.");
                }
                try
                {
                    var notifier = s.ServiceProvider.GetService<ISuperadminDoorsNotifier>();
                    if (notifier != null) await notifier.NotifyChangedAsync(immediate: false);
                }
                catch { /* best effort on unlock */ }
                try
                {
                    switch (s.ServiceProvider.GetService<BeeMemoryBank.Sync.Metadata.IHeldEventDrain>())
                    {
                        case BeeMemoryBank.Vault.Metadata.HeldEventDrainService drain:
                            await drain.DrainAsync();
                            break;
                        case { } other:
                            other.RequestDrain();
                            break;
                    }
                }
                catch { /* the drain runs again on its period and at the next unlock */ }
            }
            catch { /* no scope: the host is shutting down */ }
        }));

        // An identity re-key that crashed (or failed) right after its commit: its audit line, the phone pairing records signed again with the new key
        // and the announcement of the new fingerprint run now, once (the marker its transaction wrote; P11 O3). Needs the DEK for the new seed.
        TrackPostUnlockCatchUp(Task.Run(async () =>
        {
            await AfterOpenAsync();
            try
            {
                using var s = capturedScopeFactory.CreateScope();
                if (s.ServiceProvider.GetService<BeeMemoryBank.Sync.NodeIdentityRekeyService>() is { } rekey)
                    await rekey.FinishInterruptedFollowUpAsync();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning("Finishing an interrupted identity re-key failed ({Type}); it is tried again at the next unlock.", ex.GetType().Name);
            }
        }));

        // Seal any comment still stored as plaintext and drop plaintext comment events from the log
        // (an Android build wrote comments unencrypted, BMB-35). Needs the DEK, hence after unlock.
        TrackPostUnlockCatchUp(Task.Run(async () =>
        {
            await AfterOpenAsync();
            try
            {
                using var s = capturedScopeFactory.CreateScope();
                var comments = s.ServiceProvider.GetService<CommentService>();
                if (comments != null) await comments.SealLegacyPlaintextAsync();
            }
            catch { /* best effort; retried at the next unlock */ }
        }));

        // A password-protected article keeps no readable earlier text (see ProtectedHistoryCleanup). Needs the DEK.
        TrackPostUnlockCatchUp(Task.Run(async () =>
        {
            await AfterOpenAsync();
            try
            {
                using var s = capturedScopeFactory.CreateScope();
                var history = s.ServiceProvider.GetService<BeeMemoryBank.Core.Interfaces.IConflictVersionRepository>();
                if (history != null) await ProtectedHistoryCleanup.RunAsync(history, this);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning("Cleaning the history of protected articles failed ({Type}); it is tried again at the next unlock.", ex.GetType().Name);
            }
        }));

        // Same pattern for stuck network-restore events. EventApplier auto-accepts
        // restore via fire-and-forget Task.Run — if that Task throws (network blip
        // mid-download, locked session at apply time, process crash before startup
        // sweep), state stays Pending/Downloading/Applying with no automatic retry, so it
        // is retried here like the DEK rotation above. AcceptRestoreAsync is idempotent.
        TrackPostUnlockCatchUp(Task.Run(async () =>
        {
            await AfterOpenAsync();
            try
            {
                using var s = capturedScopeFactory.CreateScope();
                var restoreRetrier = s.ServiceProvider.GetService<IRestoreRetrier>();
                if (restoreRetrier != null) await restoreRetrier.RetryPendingRestoresAsync();
            }
            catch { /* logged inside the retrier */ }
        }));

        // Blind-node recovery material (plan 6.4, 6.8): publish a chain link for every DEK this node
        // retired and re-seal secrets still under a retired key. Needs the DEK; silent when nothing
        // is missing, so running it on every unlock is what makes it "continuous".
        TrackPostUnlockCatchUp(Task.Run(async () =>
        {
            await AfterOpenAsync();
            try
            {
                using var s = capturedScopeFactory.CreateScope();
                var reconciler = s.ServiceProvider.GetService<IRecoveryReconciler>();
                if (reconciler != null) await reconciler.ReconcileAsync();
            }
            catch { /* logged inside the reconciler */ }
        }));

        // Lazy migration of legacy v=0 plaintext private key in tbl_node_identity.
        // Existing nodes (created before the v=1 flip) have a plaintext seed in
        // ed25519_private_key. On first successful unlock we re-encrypt under the
        // master DEK and bump v=1. New nodes are already created at v=1 in
        // InitializationService / InitEndpoints / JoinCommand. Idempotent: subsequent
        // unlocks find v=1 and do nothing. AAD = "bmb-node-pk" || nodeId, matching
        // the encrypt-on-init binding.
        byte[]? migrationDek;
        lock (_lock)
        {
            if (_masterDek == null) return; // shouldn't happen — caller just set it — but be safe
            migrationDek = (byte[])_masterDek.Clone();
        }
        TrackPostUnlockCatchUp(Task.Run(async () =>
        {
            await AfterOpenAsync();
            try
            {
                using var s = capturedScopeFactory.CreateScope();
                var nodeRepo = s.ServiceProvider.GetService<INodeIdentityRepository>();
                if (nodeRepo == null) return;
                var current = await nodeRepo.GetAsync();
                if (current == null || current.Ed25519PrivateKeyV != 0) return;

                var (wrapped, iv) = NodeIdentityVault.EncryptPrivateKey(
                    current.Ed25519PrivateKey, migrationDek, current.NodeId);
                await nodeRepo.UpgradePrivateKeyToV1Async(current.NodeId, wrapped, iv);
            }
            catch { /* best-effort — next unlock retries */ }
            finally
            {
                Array.Clear(migrationDek);
            }
        }));
    }

    /// <summary>Replaces the session's key with the one a rotation committed, and takes ownership of the buffer.</summary>
    /// <returns>False, with the buffer wiped, when the session is locked or being locked: a rotation that commits behind a lock does not
    /// open it again (the next unlock finds the new key).</returns>
    public bool SwapMasterDek(byte[] newMasterDek)
    {
        // DEK rotation race: the outgoing DEK goes to a small retired cache (capped, evicted
        // FIFO), not a timed "drain then Array.Clear" — a timed drain is racy under load (slow
        // IO outlasts it) and does not help peers receiving an event encrypted with the old DEK
        // after they rotated. EventApplier's unwrap path queries GetCandidateDeks() and tries
        // them on CryptographicException, so late-arriving cross-DEK events decrypt naturally.
        // Local in-flight writes complete with their captured Clone. ClearPendingDek is kept
        // for API compatibility; there is no timed clear.
        byte[]? oldDek;
        lock (_lock)
        {
            if (_masterDek is null || _locking > 0)
            {
                CryptographicOperations.ZeroMemory(newMasterDek);
                return false;
            }
            oldDek = _masterDek;
            _masterDek = newMasterDek;
            _pendingClearDek = null; // legacy field — we don't use a single drained slot anymore.

            if (oldDek != null)
            {
                _retiredDeks.AddLast(oldDek);
                while (_retiredDeks.Count > MaxRetiredDeks)
                {
                    var evicted = _retiredDeks.First!.Value;
                    _retiredDeks.RemoveFirst();
                    Array.Clear(evicted);
                }
            }
        }
        return true;
    }

    /// <summary>
    /// Returns clones of every DEK that could plausibly decrypt a recently-arrived event:
    /// the current master DEK first, then up to MaxRetiredDeks previous ones in
    /// most-recently-retired order. Caller MUST Array.Clear each returned buffer in a
    /// finally block. Used by EventApplier on CryptographicException to walk the rotation
    /// chain. Returns empty if locked.
    /// </summary>
    public byte[][] GetCandidateDeks()
    {
        lock (_lock)
        {
            if (_masterDek == null) return Array.Empty<byte[]>();
            var result = new byte[1 + _retiredDeks.Count + _persistedRetiredDeks.Count][];
            result[0] = (byte[])_masterDek.Clone();
            int i = 1;
            // Iterate from most-recent retired (Last) to oldest (First) — the most recent
            // retirement is the most likely match for an in-flight event.
            for (var node = _retiredDeks.Last; node != null; node = node.Previous)
                result[i++] = (byte[])node.Value.Clone();
            // Then the persisted ones, newest first. Right after a rotation a key can be in both
            // lists; that costs one extra failed tag check, nothing else.
            for (var j = _persistedRetiredDeks.Count - 1; j >= 0; j--)
                result[i++] = (byte[])_persistedRetiredDeks[j].Clone();
            return result;
        }
    }

    /// <summary>
    /// Wipes the pending-clear DEK slot, if set (<see cref="SwapMasterDek"/> never sets it; see
    /// there). ONLY for the host shutdown hook — any other caller can race with rotation by
    /// clearing before in-flight ops finish reading their `GetMasterDek().Clone()` snapshot.
    /// Internal by convention (this doc comment), since there is no InternalsVisibleTo.
    /// </summary>
    public void ClearPendingDek()
    {
        byte[]? toClear;
        lock (_lock)
        {
            toClear = _pendingClearDek;
            _pendingClearDek = null;
        }
        if (toClear != null)
            Array.Clear(toClear);
    }

    /// <summary>
    /// Wipes every cached key (current DEK, retired DEKs, pending-clear DEK) and raises
    /// <see cref="Locked"/>. Process-wide, like its counterparts: this locks the vault for the web UI
    /// and every MCP agent, not for one caller.
    /// <para>
    /// It is not a durable state on a node that can unlock itself. A superadmin-owned agent key
    /// carries a wrapped master DEK and re-opens the session through
    /// <c>UnlockWithDek</c> on its next request (AgentAuthMiddleware), and OS auto-unlock re-opens it
    /// at the next process start. See SECURITY.md → Trust Model → "Lock is advisory".
    /// </para>
    /// </summary>
    public void Lock()
    {
        // An unlock in progress finishes first, so that it cannot install its key behind this lock. Bounded: a lock is never refused.
        var entered = _unlockSemaphore.Wait(LockWaitsForUnlock);
        lock (_lock)
        {
            _locking++;
            _locks++;
        }
        try
        {
            ClearKeys();
            // Outside the lock: subscriber code (see Locked's doc comment) shouldn't run while we're
            // holding our own internal lock — it has no reason to touch _masterDek et al., and
            // invoking arbitrary handlers from inside a lock risks reentrancy/deadlock for no benefit.
            Locked?.Invoke();
            CloseSealedDatabase();
        }
        finally
        {
            lock (_lock) _locking--;
            if (entered) _unlockSemaphore.Release();
        }
    }

    /// <summary>How long a lock waits for an unlock in progress before it goes on anyway (a test shortens it).</summary>
    internal TimeSpan LockWaitsForUnlock { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How many locks there have been: an unlock that a lock did not wait for sees that one came, and installs nothing.</summary>
    private long _locks;

    /// <summary>Test seam only: runs in an unlock by password between deriving the key and installing it.</summary>
    internal Func<Task>? AfterDeriveForTests { get; set; }

    private void ClearKeys()
    {
        lock (_lock)
        {
            if (_masterDek != null)
            {
                Array.Clear(_masterDek);
                _masterDek = null;
            }
            // Wipe retired-DEK cache: explicit lock means "evict ALL key material" so a
            // process memory dump after lock yields no usable keys.
            foreach (var retired in _retiredDeks)
                Array.Clear(retired);
            _retiredDeks.Clear();
            foreach (var persisted in _persistedRetiredDeks)
                Array.Clear(persisted);
            _persistedRetiredDeks.Clear();
            if (_pendingClearDek != null)
            {
                Array.Clear(_pendingClearDek);
                _pendingClearDek = null;
            }
        }
    }

    /// <summary>
    /// A sealed database closes with the lock (docs/design/step-b-spec.md 5.4), after every subscriber of <see cref="Locked"/> has cleared its
    /// keys, so the state is published as Closed only when no key of this process is left. Returns when it is closed (30 s at most). Nothing on a
    /// plain node.
    /// </summary>
    private void CloseSealedDatabase()
    {
        if (gate is not { IsSealed: true }) return;
        try
        {
            gate.CloseAsync("lock").GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogError(ex, "The encrypted database could not be closed cleanly at the lock; its keys are cleared all the same.");
        }
    }

    public byte[] GetMasterDek()
    {
        lock (_lock)
        {
            if (_masterDek == null)
                throw new SessionLockedException("Session is locked. Call UnlockAsync first.");
            return (byte[])_masterDek.Clone();
        }
    }

    /// <summary>
    /// Tries each candidate DEK (current master first, then retired DEKs in MRU order) until
    /// the supplied unwrap function succeeds or all are exhausted. Used by EventApplier on
    /// CryptographicException during cross-node article-body decryption: a peer that just
    /// rotated may receive an event wrapped with the local node's old master DEK during the
    /// rotation window. Returns the unwrap result, or throws the LAST exception if none worked.
    /// Each candidate DEK is wiped after use.
    /// </summary>
    public T TryUnwrapWithCandidates<T>(Func<byte[], T> unwrap)
    {
        var candidates = GetCandidateDeks();
        if (candidates.Length == 0)
            throw new SessionLockedException("Session is locked.");

        Exception? lastError = null;
        try
        {
            foreach (var candidate in candidates)
            {
                try
                {
                    return unwrap(candidate);
                }
                catch (System.Security.Cryptography.CryptographicException ex)
                {
                    lastError = ex;
                    // try next candidate
                }
            }
        }
        finally
        {
            foreach (var c in candidates) Array.Clear(c);
        }
        throw lastError ?? new System.Security.Cryptography.CryptographicException(
            "Could not unwrap with any candidate DEK.");
    }
}

/// <summary>
/// What a recovery key opened (<see cref="SessionService.TryOpenWithRecoveryKeyAsync"/>): the master DEK it yields and the owner of the slot
/// that opened. The caller owns <paramref name="Dek"/> and must wipe it. <paramref name="OwnerUserId"/> is null for a key issued before 2.12
/// (its slot names nobody); a key with an owner may only reset that owner's password.
/// </summary>
/// <param name="Dek">The master DEK the recovery key unwrapped. Never logged; the caller wipes it.</param>
/// <param name="OwnerUserId">The superadmin the key belongs to, or null for an ownerless (pre-2.12) key.</param>
public sealed record RecoveryKeyOpen(byte[] Dek, int? OwnerUserId);
