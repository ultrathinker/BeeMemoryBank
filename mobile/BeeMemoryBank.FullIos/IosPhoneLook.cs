using System.Resources;
using BeeMemoryBank.FullIos.Services;
using Microsoft.Maui.Controls.Shapes;

namespace BeeMemoryBank.FullIos;

/// <summary>How the shared screens look and behave on the iPhone (BeeMemoryBank.Phone.Shared, IPhoneLook).</summary>
internal sealed class IosPhoneLook : IPhoneLook
{
    public ResourceManager Strings { get; } =
        new("BeeMemoryBank.FullIos.Resources.Strings.AppResources", typeof(IosPhoneLook).Assembly);

    // "icon_x" gives icon_x_light.png in the light appearance (dark strokes) and the dark file in the dark one. The rasterizer names
    // the dark file either icon_x_dark.png or icon_x.png (it strips the _dark suffix for some inputs), so the bundle is asked which
    // of the two exists. The XAML picks the pair with AppThemeBinding.
    public string Icon(string name)
    {
        var suffix = ThemeManager.Effective == AppTheme.Light ? "_light" : "_dark";
        if (Foundation.NSBundle.MainBundle.PathForResource(name + suffix, "png") is not null)
            return name + suffix + ".png";
        return name + (ThemeManager.Effective == AppTheme.Light ? "_light" : "") + ".png";
    }

    public string PairedIcon(string name) => Icon(name);

    // The card sits at the TOP of the dim, not centred: the keyboard rises from the bottom, and the card with its buttons must stay
    // fully above it while typing.
    public View InputCard(View content)
    {
        var resources = Application.Current!.Resources;
        var card = new Border
        {
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(24) },
            Padding = 20,
            MaximumWidthRequest = 400,
            Margin = new Thickness(16, 24, 16, 0),
            VerticalOptions = LayoutOptions.Start,
            HorizontalOptions = LayoutOptions.Center,
            Content = content,
        };
        card.SetAppThemeColor(VisualElement.BackgroundColorProperty, (Color)resources["BmbSurfaceLight"], (Color)resources["BmbSurface"]);
        card.SetAppTheme<Brush>(Border.StrokeProperty,
            new SolidColorBrush((Color)resources["BmbBorderStrongLight"]), new SolidColorBrush((Color)resources["BmbBorderStrong"]));
        return card;
    }

    public void PlaceInputPopup(ContentPage page, View popup)
    {
        // Just under the page header when the whole card still fits above the keyboard; otherwise keep the higher place. The card is
        // measured once laid out.
        page.Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(100), () =>
        {
            if (page.Window is not { } window || popup.Height <= 0) return;
            var safeTop = (window.Handler?.PlatformView as UIKit.UIWindow)?.SafeAreaInsets.Top ?? 0;
            const double navBar = 44;
            const double keyboard = 340;
            var top = safeTop + navBar + popup.Height <= window.Height - keyboard ? navBar : 24;
            popup.Margin = new Thickness(16, top, 16, 0);
        });
    }

    public void SettleBottomSheet(ContentPage page, Layout dim, View panel)
    {
        // A Shell modal keeps its content above the home indicator whatever the safe-area switches say (checked on the simulator:
        // neither lifts it). The sheet must rise from the very bottom of the screen, so measure the leftover gap once laid out and
        // reach down by it; the home indicator then draws over the panel's bottom padding.
        page.Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(100), () =>
        {
            if (page.Window is not { } window) return;
            var gap = window.Height - (panel.Y + panel.Height);
            if (gap > 1)
                dim.Margin = new Thickness(0, 0, 0, -gap);
        });
    }

    public void PrepareSegment(Button segment)
    {
        segment.LineBreakMode = LineBreakMode.NoWrap;
        segment.HorizontalOptions = LayoutOptions.Fill;
    }

    public bool FitSegmentsToText => true;

    // IsVisible: a chip arranged at a 0x0 rectangle still draws its border as a dot.
    public void ShowChip(View chip, bool shown) => chip.IsVisible = shown;

    public ISyncBadgeSource SyncBadge() => new IosSyncBadge();
}

/// <summary>
/// The header badge on the iPhone reads <see cref="FullSync"/> (a round running, a failure it reported, the local network iOS refused)
/// and the phone's connectivity. A tap opens the Sync tab.
/// </summary>
internal sealed class IosSyncBadge : ISyncBadgeSource
{
    private FullSync? _sync;
    private Action? _changed;

    public void Attach(Action changed)
    {
        _sync = IPlatformApplication.Current!.Services.GetRequiredService<FullSync>();
        _changed = changed;
        _sync.Changed += changed;
    }

    public void Detach()
    {
        if (_sync != null && _changed != null) _sync.Changed -= _changed;
        _sync = null;
        _changed = null;
    }

    public string State()
    {
        var access = Connectivity.Current.NetworkAccess;
        if (access != NetworkAccess.Internet && access != NetworkAccess.ConstrainedInternet)
            return "offline";

        if (_sync is { IsRunning: true }) return "syncing";
        if (_sync?.LastRound?.Problem is not null || _sync?.LocalNetworkNotice is not null) return "error";
        // A computer that is simply away is not an error: yellow, never red.
        if (_sync?.LastRound is { Unreachable: > 0 }) return "unreachable";
        return "synced";
    }

    public void Open() => _ = Shell.Current?.GoToAsync("//sync");
}
