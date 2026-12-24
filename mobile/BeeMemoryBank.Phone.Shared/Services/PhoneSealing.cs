using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync.Metadata;
using BeeMemoryBank.Vault.Metadata;
using BeeMemoryBank.Vault.Sealed;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Phone.Shared.Services;

/// <summary>Why this phone's database could not be encrypted; <see cref="Exception.Message"/> is the reason, for the person.</summary>
public sealed class PhoneSealingException(string code, string message) : Exception(message)
{
    /// <summary>The network does not encrypt its metadata yet (and this phone may not switch it on for everybody).</summary>
    public const string OldNetwork = "old_network";

    public string Code { get; } = code;
}

/// <summary>
/// Every phone database is encrypted, with no button (the same rule as the desktops' FreshNodeSealing): a vault made on this phone right
/// after it is made, a joined one right after the join. The setup writes down beside the database that it is owed this
/// (<see cref="PhoneVaultLifecycle.EncryptionOwedFile"/>) before it writes anything else, so whatever cuts the encryption short - the screen
/// taken away, the app left or killed - the next sign-in does it (<see cref="SealOwedAsync"/>). A join is encrypted only once the database it
/// was given holds the network's activation of the sync format, and waits in silence until then. A plain database of an older build carries no
/// such note and is not converted: that phone is set up again. It runs the same "Encrypt this node" migration the button ran
/// (<see cref="SealMigrationService"/>, its verification, swap and wipe included); only the phone's "no other copy" question is answered here,
/// because there is nothing to lose: a new vault holds next to nothing, a joined one is also on the computer it came from. The vault stays
/// open afterwards.
/// </summary>
public sealed class PhoneSealing(IServiceProvider services)
{
    // What the note says about the setup that made it.
    private const string MadeHere = "create";
    private const string Joined = "join";

    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    /// <summary>Writes down, beside the database, that it is owed its encryption. The setup calls it before it writes anything.</summary>
    internal static void Promise(DbConnectionFactory database, bool madeHere) =>
        File.WriteAllText(NoteBeside(database), madeHere ? MadeHere : Joined);

    /// <summary>Takes the note back: the setup that wrote it failed and left no node.</summary>
    internal static void Forget(DbConnectionFactory database) => File.Delete(NoteBeside(database));

    private static string NoteBeside(DbConnectionFactory database) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(database.FilePath))!, PhoneVaultLifecycle.EncryptionOwedFile);

    private string Note => NoteBeside(services.GetRequiredService<DbConnectionFactory>());

    // What the note says, or null when there is none.
    private string? ReadNote() => File.Exists(Note) ? File.ReadAllText(Note) : null;

    /// <summary>True while this phone's database is still a plain file and the vault is open, so it can be encrypted now.</summary>
    public bool IsNeeded =>
        services.GetService<PhoneVaultLifecycle>() is { IsSealed: false }
        && services.GetService<SealMigrationService>() is not null
        && services.GetRequiredService<SessionService>().IsUnlocked;

    /// <summary>
    /// True when a sign-in has the encryption to do before it shows anything: this database is owed it, the vault is open and it can be done
    /// now, or another caller is doing it. An encrypted phone answers false without looking further.
    /// </summary>
    public bool IsOwed => _oneAtATime.CurrentCount == 0 || (IsNeeded && ReadNote() is { } madeBy && CanBePaid(madeBy));

    /// <summary>
    /// Does the encryption this database is owed; true when this call did it. False when nothing is owed, or when it cannot be done yet (the
    /// vault locked meanwhile, a join that has not brought its data): the note stays and the next sign-in tries. One at a time: a second
    /// caller waits for the first.
    /// </summary>
    /// <exception cref="PhoneSealingException">
    /// As <see cref="SealAsync"/>. A network on the old sync format is refused once: the note goes. Any other failure is tried again at the
    /// next sign-in.
    /// </exception>
    public async Task<bool> SealOwedAsync(CancellationToken ct = default)
    {
        await _oneAtATime.WaitAsync(ct);
        try
        {
            if (!IsNeeded || ReadNote() is not { } madeBy || !CanBePaid(madeBy)) return false;
            var startsNetwork = madeBy == MadeHere && await IsAloneAsync();
            try
            {
                await SealAsync(startsNetwork, ct);
            }
            catch (PhoneSealingException ex) when (ex.Code == PhoneSealingException.OldNetwork)
            {
                File.Delete(Note);
                throw;
            }
            // The vault locked before the migration could begin: nothing was done.
            if (services.GetRequiredService<PhoneVaultLifecycle>() is { IsSealed: false }) return false;
            File.Delete(Note);
            return true;
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    // A vault made here can always be tried. A join waits until the database it was given holds the network's activation of the sync format:
    // without it there is nothing to say yet. The first-sync mark is not asked - a join that was cut short never gets it on an iPhone.
    private bool CanBePaid(string madeBy)
    {
        if (madeBy == MadeHere) return true;
        var policy = services.GetRequiredService<ISyncProtocolPolicy>();
        policy.RecheckNow();
        return policy.SealsMetadata;
    }

    // No other device in the list: a vault made here still starts its own network and may switch the new sync format on.
    private async Task<bool> IsAloneAsync()
    {
        using var scope = services.CreateScope();
        var self = (await scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>().GetAsync())?.NodeId;
        var peers = await scope.ServiceProvider.GetRequiredService<IWhitelistRepository>().GetAllActiveAsync();
        return peers.All(p => p.NodeId == self);
    }

    /// <summary>The share of the work done (0..1) and the step, while it runs.</summary>
    public (double Done, string Step)? Progress =>
        services.GetService<SealMigrationService>()?.Progress is { } p ? (p.Percent / 100.0, p.Step ?? "") : null;

    /// <summary>
    /// Encrypts the open plain database. <paramref name="startsNetwork"/>: a vault made on this phone, which starts its own network, switches
    /// the metadata encryption on first (the desktops' setup does the same); a phone in an existing network never switches it on for everybody.
    /// </summary>
    /// <exception cref="PhoneSealingException">It did not happen; the database is as it was, or encrypted and locked when the message says so.</exception>
    public async Task SealAsync(bool startsNetwork, CancellationToken ct = default)
    {
        if (!IsNeeded) return;
        var policy = services.GetRequiredService<ISyncProtocolPolicy>();
        policy.RecheckNow();
        if (startsNetwork && !policy.SealsMetadata)
        {
            using var scope = services.CreateScope();
            var outcome = await scope.ServiceProvider.GetRequiredService<MetadataActivationService>().ActivateAsync(FreshNodeSealing.SetupActor, ct);
            if (!outcome.Activated)
                throw new PhoneSealingException("activation", "the new sync format could not be switched on ("
                    + string.Join(", ", outcome.Blockers.Select(b => b.Code)) + ")");
        }
        if (!policy.SealsMetadata)
            throw new PhoneSealingException(PhoneSealingException.OldNetwork, "the network still uses the old sync format");

        var seal = services.GetRequiredService<SealMigrationService>();
        var done = await seal.RunAsync(new SealOptions(AcceptNoSnapshot: true), ct);
        if (done.Phase != SealProgress.Done)
            throw new PhoneSealingException(done.ErrorCode ?? "failed", done.Error ?? "the encryption did not finish");
    }
}
