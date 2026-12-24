using System.Resources;

namespace BeeMemoryBank.Phone.Shared;

/// <summary>
/// Everything the shared screens ask of the app they run in: the places where the two phones look or behave differently. Each app
/// implements it once; a new difference is a new member here, so neither app can leave one out.
/// </summary>
public interface IPhoneLook
{
    /// <summary>The app's own strings (its Resources/Strings/AppResources).</summary>
    ResourceManager Strings { get; }

    /// <summary>The file of an icon the app's pages set from code, in the appearance shown now.</summary>
    string Icon(string name);

    /// <summary>The same for an icon of a dark and light pair, as the shared controls name theirs.</summary>
    string PairedIcon(string name);

    /// <summary>The rounded card around the content of the input pop-up.</summary>
    View InputCard(View content);

    /// <summary>The input pop-up's page appeared: where the card stands.</summary>
    void PlaceInputPopup(ContentPage page, View popup);

    /// <summary>A bottom sheet appeared: what the platform needs for the panel to rise from the bottom of the screen.</summary>
    void SettleBottomSheet(ContentPage page, Layout dim, View panel);

    /// <summary>One segment button of the segmented control, before it is shown.</summary>
    void PrepareSegment(Button segment);

    /// <summary>Whether the segmented control gives every segment the width of the widest caption.</summary>
    bool FitSegmentsToText { get; }

    /// <summary>Shows a chip of the tag line, or hides one that does not fit.</summary>
    void ShowChip(View chip, bool shown);

    /// <summary>What the header's sync badge reads; a new one for every badge.</summary>
    ISyncBadgeSource SyncBadge();
}

/// <summary>The app's sync service as the header badge needs it.</summary>
public interface ISyncBadgeSource
{
    /// <summary>Starts to report changes, on any thread.</summary>
    void Attach(Action changed);

    void Detach();

    /// <summary>"synced", "syncing", "offline", "unreachable", "error", "pending" or "invisible".</summary>
    string State();

    /// <summary>The badge was tapped.</summary>
    void Open();
}

/// <summary>The app's look, set once by its MauiProgram before anything else runs.</summary>
public static class PhoneLook
{
    private static IPhoneLook? _current;

    public static IPhoneLook Current
    {
        get => _current ?? throw new InvalidOperationException("The app did not set PhoneLook.Current.");
        set => _current = value;
    }
}
