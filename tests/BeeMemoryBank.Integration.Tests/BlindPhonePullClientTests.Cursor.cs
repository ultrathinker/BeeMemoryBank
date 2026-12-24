using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using BeeMemoryBank.Sync.Blind;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>Kept apart from the rest of the class: the blind node's test project compiles that file too and does not see
/// inside the storage assembly.</summary>
public sealed partial class BlindPhonePullClientTests
{
    [Fact]
    public async Task Pull_WritesTheReceiveCursorOnlyWhenNothingOfThePageIsStillUnpersisted()
    {
        var (source, _, _, target) = await PreparePullAsync();
        var (authorPublic, authorSeed) = Ed25519Signer.GenerateKeyPair();
        var author = Guid.NewGuid();
        await _phone.Services.GetRequiredService<IWhitelistRepository>().CreateAsync(Whitelist(author, authorPublic));
        var events = await AppendThreeEventsToTheSourceAsync(author, authorSeed);
        var unpersisted = new List<bool>();
        var pull = new BlindPhonePullClient(
            new SubstitutingScopeFactory(_phone.Services.GetRequiredService<IServiceScopeFactory>(), (inner, type) =>
                type == typeof(ISyncPositionRepository)
                    ? Intercept((inner.GetService(type) as ISyncPositionRepository)!, (method, _) =>
                    {
                        if (method.Name == nameof(ISyncPositionRepository.UpsertAsync)) unpersisted.Add(ReceiveBatch.AnythingUnpersisted);
                    })
                    : null),
            _phone.Services.GetRequiredService<INodeAuthSigner>(), NullLogger<BlindPhonePullClient>.Instance);
        using var http = new HttpClient(_source.Server.CreateHandler());

        await pull.SyncOnceAsync(http, target, CancellationToken.None);

        (await _phone.Services.GetRequiredService<IEventLogRepository>().ExistsAsync(events[^1].EventId)).Should().BeTrue();
        unpersisted.Should().Equal([false], "the cursor is written after the full commit");
        (await _phone.Services.GetRequiredService<ISyncPositionRepository>().GetAsync(source.NodeId))!
            .LastSequenceNum.Should().Be(events[^1].SequenceNum);
    }
}
