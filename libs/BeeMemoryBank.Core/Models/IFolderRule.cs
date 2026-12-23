namespace BeeMemoryBank.Core.Models;

/// <summary>One folder rule of a person or of a role, as the access calculation reads it.</summary>
public interface IFolderRule
{
    Guid FolderId { get; }
    AclEffect Effect { get; }
    bool IsReadOnly { get; }

    /// <summary>
    /// The path of a rule that lost its folder row (a permanent deletion) and is kept by path; null for a rule on a folder row. Such a rule
    /// forbids (deny, read-only) and never grants.
    /// </summary>
    string? KeptPath { get; }
}
