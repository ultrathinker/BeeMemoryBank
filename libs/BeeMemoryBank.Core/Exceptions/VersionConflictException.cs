using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Core.Exceptions;

/// <summary>
/// A write named the version it was based on and the article is no longer at it: somebody else wrote in between.
/// Nothing was written. <see cref="Current"/> is the article as it is now.
/// </summary>
public sealed class VersionConflictException(Article current)
    : InvalidOperationException("The article was changed after it was read, so nothing was written.")
{
    public Article Current { get; } = current;

    public string CurrentVersion => ArticleVersionToken.Of(Current);
}

/// <summary>A write of the text of a password-protected article came without its password.</summary>
public sealed class PassphraseRequiredException()
    : InvalidOperationException("This article is password-protected: its text is saved only with its password.");
