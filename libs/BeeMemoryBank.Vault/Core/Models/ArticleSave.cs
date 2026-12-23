namespace BeeMemoryBank.Core.Models;

/// <summary>What a save does to the password protection of an article.</summary>
public enum ProtectionChange
{
    Keep,
    Enable,
    ChangePassphrase,
    Disable
}

/// <summary>
/// One save of an article: everything a person or an agent changes at once, written together or not at all. A member
/// left null is not changed.
/// </summary>
public sealed record ArticleSave
{
    public string? Title { get; init; }
    public string? TreePath { get; init; }
    public List<string>? Tags { get; init; }

    /// <summary>The text as the person reads it. For a protected article it is sealed under its password here.</summary>
    public string? Content { get; init; }

    public string? ProtectionHint { get; init; }
    public bool UpdateHint { get; init; }
    public ProtectionChange Protection { get; init; }

    /// <summary>The current password of a protected article.</summary>
    public string? Passphrase { get; init; }

    /// <summary>The password to set (<see cref="ProtectionChange.Enable"/>, <see cref="ProtectionChange.ChangePassphrase"/>).</summary>
    public string? NewPassphrase { get; init; }

    /// <summary>The version the change is based on (<see cref="ArticleVersionToken"/>); null writes over whatever is there.</summary>
    public string? ExpectedVersion { get; init; }
}
