using System.Data;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Core.Services;

/// <summary>
/// No-op implementation for hosts and tests without sync.
/// </summary>
public sealed class NullEventLogger : IEventLogger
{
    public Task LogCreateAsync(Article article, EncryptedArticleBody body, string[] conceptTags, IDbTransaction? transaction = null) => Task.CompletedTask;
    public Task LogUpdateAsync(Article article, EncryptedArticleBody? body, string[] conceptTags, IDbTransaction? transaction = null,
        string? baseVersion = null, bool protectionReset = false) => Task.CompletedTask;
    public Task<RowVersion> LogDeleteAsync(Guid articleId, IDbTransaction? transaction = null, string? treePath = null,
        Guid? folderId = null) => Task.FromResult(default(RowVersion));
    public void SignalSync() { }
    public Task<RowVersion> LogWhitelistAddAsync(WhitelistEntry entry, Guid? eventId = null) => Task.FromResult(default(RowVersion));
    public Task<RowVersion> LogWhitelistRevokeAsync(Guid nodeId) => Task.FromResult(default(RowVersion));
    public Task<RowVersion> LogWhitelistUpdateAsync(Guid nodeId, string? apiAddress, string? displayName, bool? isSuperadmin = null, string? tlsSpki = null, string? tlsTrust = null, string? ownership = null, Guid? ownerPersonId = null, string? ownerLabel = null) => Task.FromResult(default(RowVersion));
    public Task LogMasterPasswordChangedAsync(DateTime changedAt) => Task.CompletedTask;
    public Task LogCommentCreateAsync(Comment comment, IDbTransaction? transaction = null) => Task.CompletedTask;
    public Task LogCommentDeleteAsync(Guid commentId, IDbTransaction? transaction = null) => Task.CompletedTask;
    public Task LogFolderCreateAsync(Folder folder, IDbTransaction? transaction = null) => Task.CompletedTask;
    public Task LogFolderRenameAsync(Guid folderId, string oldPath, string newPath, string newName, string? newParentPath, long lamportTs, DateTime updatedAt, IDbTransaction? transaction = null) => Task.CompletedTask;
    public Task<RowVersion> LogFolderDeleteAsync(Guid folderId, string path, DateTime deletedAt, IDbTransaction? transaction = null) => Task.FromResult(default(RowVersion));
    public Task LogMediaCreateAsync(Media media, byte[] ciphertext, System.Data.IDbTransaction? transaction = null) => Task.CompletedTask;
    public Task LogMediaDeleteAsync(Guid mediaId, System.Data.IDbTransaction? transaction = null) => Task.CompletedTask;
    public Task<RowVersion> LogConceptTagRenameAsync(string oldName, string newName, IDbTransaction? transaction = null) => Task.FromResult(default(RowVersion));
    public Task<RowVersion> LogConceptTagMergeAsync(string source, string target, IDbTransaction? transaction = null) => Task.FromResult(default(RowVersion));
    public Task<RowVersion> LogConceptTagDeleteAsync(string name, IDbTransaction? transaction = null) => Task.FromResult(default(RowVersion));
    public Task LogMediaLinkAsync(Guid mediaId, Guid articleId, long lamportTs, IDbTransaction? transaction = null) => Task.CompletedTask;
    public Task LogHardDeleteAsync(string entityType, string entityIdentifier, long lamportTs, IDbTransaction? transaction = null,
        HardDeleteScope? scope = null) => Task.CompletedTask;
    public Task LogSnapshotCheckpointAsync(long cpSeq, int eventsRemoved, string snapshotFileName, string snapshotSha256, string? prevCheckpointSha256, DateTime producedAt) => Task.CompletedTask;
}
