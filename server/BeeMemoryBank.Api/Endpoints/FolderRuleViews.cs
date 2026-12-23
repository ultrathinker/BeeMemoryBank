using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Api.Endpoints;

/// <summary>
/// One folder rule as the rules dialog shows it: the path (also of a folder that is deleted or deleted for good), the state of that folder, and,
/// for an allow of a folder that was made again at the same path, the folder the administrator can confirm it for.
/// </summary>
public sealed record FolderRuleView(
    Guid FolderId, string FolderPath, string Effect, bool IsReadOnly, DateTime CreatedAt, string FolderState, Guid? ConfirmFolderId);

internal static class FolderRuleViews
{
    public const string Live = "live";
    public const string Deleted = "deleted";
    /// <summary>The folder row is gone; the rule is kept by path and only forbids.</summary>
    public const string Kept = "kept";

    public static async Task<List<FolderRuleView>> BuildAsync(
        IEnumerable<(IFolderRule Rule, DateTime CreatedAt)> rules, IFolderRepository folders)
    {
        var list = rules.ToList();
        var views = new List<FolderRuleView>(list.Count);
        // An allow the person or role already has on a folder that is there: nothing to confirm for that path again.
        var allowedFolders = list.Where(r => r.Rule.Effect == AclEffect.Allow && r.Rule.KeptPath is null).Select(r => r.Rule.FolderId).ToHashSet();
        var offered = new HashSet<string>(StringComparer.Ordinal);

        var folderOf = new Dictionary<Guid, Folder?>();
        foreach (var id in list.Where(r => r.Rule.KeptPath is null).Select(r => r.Rule.FolderId).Distinct())
            folderOf[id] = await folders.GetByIdAsync(id, includeDeleted: true);

        // A read-only mark carried to a folder made again is kept under the id of the folder it was on: listed once with that folder's rule
        // (removing the one removes the other), not as a second line.
        var listed = list.Where(r => r.Rule.KeptPath is null).Select(r => (r.Rule.FolderId, folderOf[r.Rule.FolderId]?.Path)).ToHashSet();
        var keptSeen = new HashSet<(Guid, string, AclEffect)>();
        // What the folder that is there now says for a path: the same said of an earlier folder of it is not a second line (removing the one
        // removes the other).
        var saidLive = list.Where(r => r.Rule.KeptPath is null && folderOf[r.Rule.FolderId] is { Status: "A" })
            .Select(r => (Path: folderOf[r.Rule.FolderId]!.Path, r.Rule.Effect, r.Rule.IsReadOnly)).ToList();

        foreach (var (rule, createdAt) in list)
        {
            if (rule.KeptPath is { } keptPath && (listed.Contains((rule.FolderId, keptPath)) || !keptSeen.Add((rule.FolderId, keptPath, rule.Effect))))
                continue;

            var folder = rule.KeptPath is null ? folderOf[rule.FolderId] : null;
            var path = rule.KeptPath ?? folder?.Path ?? "(deleted)";
            if (rule.KeptPath is null && folder is not { Status: "A" }
                && saidLive.Any(s => s.Path == path && s.Effect == rule.Effect && (s.IsReadOnly || !rule.IsReadOnly)))
                continue;
            var state = rule.KeptPath is not null ? Kept : folder is { Status: "A" } ? Live : Deleted;

            Guid? confirm = null;
            if (rule.Effect == AclEffect.Allow && state != Live && !offered.Contains(path)
                && await folders.GetByPathAsync(path) is { } again && !allowedFolders.Contains(again.Id))
            {
                confirm = again.Id;
                offered.Add(path);
            }

            views.Add(new FolderRuleView(rule.FolderId, path, rule.Effect.ToString().ToLowerInvariant(), rule.IsReadOnly, createdAt, state, confirm));
        }
        return views;
    }
}
