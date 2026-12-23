using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;

namespace BeeMemoryBank.Api.Services;

/// <summary>
/// Clears the Api-owned state a node reset must not leave behind. Runs as an
/// <see cref="INodeResetHook"/> because none of it belongs to Core's
/// <see cref="NodeResetService"/>, which only knows about the vault database and its media files.
///
/// <para>
/// <b>Issued sync tokens</b> — held in memory by <see cref="SyncTokenStore"/> and validated against
/// that table alone, without re-checking the whitelist. The wipe empties the whitelist, so a peer
/// that authenticated shortly before the reset would otherwise keep a working pull token against
/// the NEW vault until it expired.
/// </para>
/// <para>
/// <b>chat.db</b> — sits in the same data directory and holds this node's AI-chat history:
/// conversation transcripts and tool-result JSON that can include decrypted article bodies the AI
/// read during a turn (see McpResponseManager / ChatEndpoints). The provider keys go too, the built-in
/// OpenRouter provider's (chat_api_key) and every other provider's (chat_provider_key). chat_model,
/// chat_provider, chat_provider_model and chat_settings are left alone: they are node-local operational
/// config (the providers, the model catalogue, the global chat toggle), not vault content. A provider's
/// approval is sealed under the chat key of the old vault, so after a reset no provider but the
/// built-in OpenRouter one (approved by its fixed address) is approved until a superadmin approves it again.
/// </para>
/// <para>
/// <b>Dream</b> (also chat.db) — its runs, advice, journal, dismiss rules and examined registry name the old vault's
/// articles, folders and tags, so they go too; its settings row stays with the schedule turned off.
/// </para>
/// </summary>
public sealed class ApiStateResetHook(ChatDbConnectionFactory chatDbConnFactory, SyncTokenStore syncTokens) : INodeResetHook
{
    public Task AfterVaultWipedAsync(CancellationToken ct)
    {
        // Issued sync tokens live in memory and are validated against that table alone — the
        // whitelist row that authorized them is not consulted again. The wipe empties the
        // whitelist, so without this a peer that authenticated just before the reset would keep a
        // working pull token against the NEW vault for the remainder of its hour.
        syncTokens.Clear();

        using var chatConn = chatDbConnFactory.CreateConnection();
        using var chatTx = chatConn.BeginWriteTransaction();
        foreach (var chatTable in new[] { "chat_attachment", "chat_message", "chat_conversation", "chat_api_key", "chat_provider_key" }
                     .Concat(BeeMemoryBank.Api.Dream.DreamSchema.ResetTables))
        {
            using var chatDel = chatConn.CreateCommand();
            chatDel.Transaction = chatTx;
            chatDel.CommandText = $"DELETE FROM [{chatTable}]";
            chatDel.ExecuteNonQuery();
        }
        // Dream's settings row stays (limits, model choice), but the nightly run is turned off: it is enabled per node
        // on purpose, and a reset node is a different vault.
        using (var dreamSchedule = chatConn.CreateCommand())
        {
            dreamSchedule.Transaction = chatTx;
            dreamSchedule.CommandText = BeeMemoryBank.Api.Dream.DreamSchema.ResetSettingsSql;
            dreamSchedule.ExecuteNonQuery();
        }
        chatTx.Commit();
        return Task.CompletedTask;
    }
}
