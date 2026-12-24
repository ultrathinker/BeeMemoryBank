using System.Resources;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Mobile;

/// <summary>How the shared screens look and behave on Android (BeeMemoryBank.Phone.Shared, IPhoneLook).</summary>
internal sealed class AndroidPhoneLook : IPhoneLook
{
    public ResourceManager Strings { get; } =
        new("BeeMemoryBank.Mobile.Resources.Strings.AppResources", typeof(AndroidPhoneLook).Assembly);

    // A toolbar icon set from code: "icon_x" gives icon_x_light.svg in the light appearance (dark strokes) and icon_x.svg in the dark
    // one. The XAML picks the same pair with AppThemeBinding.
    public string Icon(string name) => name + (ThemeManager.Effective == AppTheme.Light ? "_light" : "") + ".svg";

    public string PairedIcon(string name) => name + (ThemeManager.Effective == AppTheme.Light ? "_light" : "_dark") + ".svg";

    // A centred card of one width.
#pragma warning disable CS0618 // Frame: a Border draws this card differently on Android, and the dialog is to look as it did.
    public View InputCard(View content)
    {
        var resources = Application.Current!.Resources;
        var card = new Frame
        {
            CornerRadius = 24,
            Padding = 20,
            HasShadow = false,
            WidthRequest = 320,
            VerticalOptions = LayoutOptions.Center,
            HorizontalOptions = LayoutOptions.Center,
            Content = content,
        };
        card.SetAppThemeColor(VisualElement.BackgroundColorProperty, (Color)resources["BmbSurfaceLight"], (Color)resources["BmbSurface"]);
        card.SetAppThemeColor(Frame.BorderColorProperty, (Color)resources["BmbBorderStrongLight"], (Color)resources["BmbBorderStrong"]);
        return card;
    }
#pragma warning restore CS0618

    public void PlaceInputPopup(ContentPage page, View popup) { }

    public void SettleBottomSheet(ContentPage page, Layout dim, View panel) { }

    // The multi-line Button mapper in MauiProgram wraps every button; a segment carries the marker that keeps it on one line.
    public void PrepareSegment(Button segment) => Controls.BmbButton.SetSingleLine(segment, true);

    public bool FitSegmentsToText => false;

    // Opacity, not IsVisible, keeps a hidden chip measurable for the next width change (rotation); arranged to nothing as well.
    public void ShowChip(View chip, bool shown)
    {
        chip.Opacity = shown ? 1 : 0;
        if (!shown) chip.Arrange(new Rect(0, 0, 0, 0));
    }

    public ISyncBadgeSource SyncBadge() => new AndroidSyncBadge();
}

/// <summary>
/// The header badge on Android reads <see cref="Services.SyncStatusService"/> (a sync running, a failure it reported, the invisible
/// mode) and the phone's connectivity. A tap opens the Sync tab.
/// </summary>
internal sealed class AndroidSyncBadge : ISyncBadgeSource
{
    private Services.SyncStatusService? _status;
    private Services.SyncNotificationService? _syncNotify;
    private Action? _changed;

    public void Attach(Action changed)
    {
        var services = IPlatformApplication.Current!.Services;
        _status = services.GetRequiredService<Services.SyncStatusService>();
        _syncNotify = services.GetRequiredService<Services.SyncNotificationService>();
        _changed = changed;
        _status.PropertyChanged += OnStatusPropertyChanged;
        // Seed the registration finding so the badge is right even when the Sync tab was never opened (the flag is only a default until
        // a refresh has read the peer channels).
        _ = _status.RefreshAsync();
    }

    public void Detach()
    {
        if (_status != null) _status.PropertyChanged -= OnStatusPropertyChanged;
        _status = null;
        _syncNotify = null;
        _changed = null;
    }

    private void OnStatusPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Services.SyncStatusService.StatusText)
            or nameof(Services.SyncStatusService.IsRegisteredOnServer)
            or nameof(Services.SyncStatusService.IsStatusKnown)
            or nameof(Services.SyncStatusService.LastProblemCode)
            or nameof(Services.SyncStatusService.LastUnreachable))
            _changed?.Invoke();
    }

    public string State()
    {
        // The action-required state dominates: the phone knows no way to reach a peer, so it waits for approval. Only once a refresh has
        // actually read the channels (the flag is a default before that).
        if (_status is { IsStatusKnown: true, IsRegisteredOnServer: false })
            return "pending";

        var access = Connectivity.Current.NetworkAccess;
        if (access != NetworkAccess.Internet && access != NetworkAccess.ConstrainedInternet)
            return "offline";

        var text = _status?.StatusText ?? "";
        if (text.StartsWith("Syncing", StringComparison.Ordinal)) return "syncing";
        // A real failure is red; a computer that is simply away is yellow, never red.
        if (_status?.LastProblemCode is not null) return "error";
        if (_status is { LastUnreachable: > 0 }) return "unreachable";
        if (text == "Invisible") return "invisible";
        return "synced";
    }

    public void Open()
    {
        _syncNotify?.ClearPendingUpdates();
        _ = Shell.Current?.GoToAsync("//status");
    }
}
