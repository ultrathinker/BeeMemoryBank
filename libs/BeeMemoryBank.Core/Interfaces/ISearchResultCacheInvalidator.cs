namespace BeeMemoryBank.Core.Interfaces;

/// <summary>
/// Clears cached search results when a change must vanish from search immediately
/// (for example, enabling protection on an article locally or from a remote event).
/// </summary>
public interface ISearchResultCacheInvalidator
{
    void Clear();
}
