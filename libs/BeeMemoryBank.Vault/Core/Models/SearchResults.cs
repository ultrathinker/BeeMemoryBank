namespace BeeMemoryBank.Core.Models;

public record SearchResults(
    List<Folder> Folders,
    List<Article> Articles)
{
    /// <summary>The keyword index is behind on some articles of the bank: matches from their bodies may be missing.</summary>
    public bool IndexBuilding { get; init; }

    /// <summary>
    /// How many articles of the whole bank the keyword index is behind on. Null for a caller whose folder rules hide a part of
    /// the bank: the number would tell how much is there.
    /// </summary>
    public int? IndexPending { get; init; }
}
