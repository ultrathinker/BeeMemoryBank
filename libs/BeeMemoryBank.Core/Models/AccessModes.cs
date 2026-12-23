namespace BeeMemoryBank.Core.Models;

/// <summary>
/// What a person or a role may see, said outright (<c>access_mode</c>, migration 053). A person is restricted when their role OR their own
/// account says <see cref="Listed"/>. Losing a rule row never turns <see cref="Listed"/> back into <see cref="All"/>; only the explicit
/// "open the whole vault" action does.
/// </summary>
public static class AccessModes
{
    /// <summary>The whole vault, less what deny rules hide.</summary>
    public const string All = "all";

    /// <summary>Only what an allow rule lists, and nothing when there is none.</summary>
    public const string Listed = "listed";

    public static bool IsValid(string? value) => value is All or Listed;
}
