using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Core.Services;

/// <summary>The paths a set of folder rules denies, allows and makes read-only (see <see cref="FolderAccessService.IsAccessDenied"/>).</summary>
public sealed record FolderRuleSets(HashSet<string> Deny, HashSet<string> Allow, HashSet<string> ReadOnly);

/// <summary>
/// The one place that turns folder rules into what a person may see. <see cref="FolderAccessService"/> asks it for every request; a screen that
/// says who would see something after a change (Dream's move advice) asks the same.
/// </summary>
public static class FolderRuleResolver
{
    /// <param name="rules">The rules of the person and of their role, together.</param>
    /// <param name="listed">The role or the person says <see cref="AccessModes.Listed"/>: without an allow rule nothing is visible.</param>
    /// <param name="folderById">The folder row of a rule, deleted rows included.</param>
    public static async Task<FolderRuleSets> ResolveAsync(
        IEnumerable<IFolderRule> rules, bool listed, Func<Guid, Task<Folder?>> folderById)
    {
        var deny = new HashSet<string>(StringComparer.Ordinal);
        var allow = new HashSet<string>(StringComparer.Ordinal);
        var readOnly = new HashSet<string>(StringComparer.Ordinal);

        foreach (var rule in rules)
        {
            // A rule whose folder was deleted for good has only its path: it forbids, and grants nothing.
            var folder = rule.KeptPath is null ? await folderById(rule.FolderId) : null;
            var path = rule.KeptPath ?? folder?.Path;
            if (path is null) continue;

            if (rule.Effect == AclEffect.Deny)
            {
                // Deleted folders count: a deny must not stop applying because the folder was deleted and could be restored.
                deny.Add(path);
                continue;
            }

            // An allow grants only while the folder it was given for is there. A folder made again at its path is another folder: somebody has to
            // say again who may see it. The read-only mark is a restriction and stays with the path.
            if (folder is { Status: "A" }) allow.Add(path);
            if (rule.IsReadOnly) readOnly.Add(path);
        }

        if (listed && allow.Count == 0)
            deny.Add("/");

        return new FolderRuleSets(deny, allow, readOnly);
    }
}
