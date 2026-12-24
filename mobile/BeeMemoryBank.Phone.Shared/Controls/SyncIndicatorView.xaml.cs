using BeeMemoryBank.Phone.Shared.Localization;

namespace BeeMemoryBank.Phone.Shared.Controls;

/// <summary>
/// The sync state badge of the header, in the shape and colours of the design's .sync-badge-btn.
/// The state is the real one, read from the app's own sync service and the phone's connectivity
/// (<see cref="ISyncBadgeSource"/>); here it is only drawn. A tap goes to the app's Sync page.
/// </summary>
public partial class SyncIndicatorView : ContentView
{
    private ISyncBadgeSource? _source;
    private bool _spinning;
    private bool _collapsed;

    public SyncIndicatorView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Icon-only mode for a crowded header (a large system font): the pill keeps its colours and
    /// its tap, the words hide so the page title gets the room back. The shell restores the text
    /// when it fits again.
    /// </summary>
    public bool Collapsed
    {
        get => _collapsed;
        set
        {
            if (_collapsed == value) return;
            _collapsed = value;
            StateLabel.IsVisible = !value;
        }
    }

    protected override void OnHandlerChanged()
    {
        base.OnHandlerChanged();
        if (Handler != null)
        {
            _source?.Detach();
            _source = PhoneLook.Current.SyncBadge();
            _source.Attach(OnSyncChanged);
            Connectivity.Current.ConnectivityChanged += OnConnectivityChanged;
            if (Application.Current is { } app) app.RequestedThemeChanged += OnRequestedThemeChanged;
            UpdateState();
        }
        else
        {
            _source?.Detach();
            Connectivity.Current.ConnectivityChanged -= OnConnectivityChanged;
            if (Application.Current is { } app) app.RequestedThemeChanged -= OnRequestedThemeChanged;
            StopSpin();
            _source = null;
        }
    }

    private void OnSyncChanged() => MainThread.BeginInvokeOnMainThread(UpdateState);

    private void OnConnectivityChanged(object? sender, ConnectivityChangedEventArgs e)
        => MainThread.BeginInvokeOnMainThread(UpdateState);

    private void OnRequestedThemeChanged(object? sender, AppThemeChangedEventArgs e) => UpdateState();

    private void UpdateState()
    {
        var state = _source?.State() ?? "synced";

        string foreground, border, background, icon, labelKey;
        switch (state)
        {
            case "syncing":
                foreground = "AccentText"; border = "AccentBorder"; background = "AccentSoft";
                icon = "sync_run"; labelKey = "SyncBadgeSyncing";
                break;
            case "offline":
                foreground = "TextMuted"; border = "Border"; background = "Surface";
                icon = "sync_off"; labelKey = "SyncBadgeOffline";
                break;
            case "error":
                foreground = "Error"; border = "ErrorBorder"; background = "ErrorBackground";
                icon = "sync_err"; labelKey = "SyncBadgeError";
                break;
            case "unreachable":
                foreground = "Warning"; border = "WarningBorder"; background = "WarningBackground";
                icon = "sync_off"; labelKey = "SyncBadgeUnreachable";
                break;
            case "pending":
                foreground = "Error"; border = "ErrorBorder"; background = "ErrorBackground";
                icon = "sync_err"; labelKey = "SyncBadgePending";
                break;
            case "invisible":
                foreground = "TextMuted"; border = "Border"; background = "Surface";
                icon = "sync_off"; labelKey = "SyncBadgeInvisible";
                break;
            default:
                foreground = "Success"; border = "SuccessBorder"; background = "SuccessBackground";
                icon = "sync_ok"; labelKey = "SyncBadgeSynced";
                break;
        }

        var fg = ThemeManager.Token(foreground);
        Badge.BackgroundColor = ThemeManager.Token(background);
        Badge.Stroke = ThemeManager.Token(border);
        StateLabel.TextColor = fg;
        StateLabel.Text = AppStrings.Get(labelKey);
        StateIcon.Source = ThemeManager.PairedIcon("icon_" + icon);
        SemanticProperties.SetDescription(Badge, AppStrings.Format("SyncBadgeAccessibility", StateLabel.Text));

        if (state == "syncing") StartSpin();
        else StopSpin();
    }

    // The mock-up spins the badge's icon while a sync runs (.is-syncing .od-icon).
    private void StartSpin()
    {
        if (_spinning) return;
        _spinning = true;
        new Animation(v => StateIcon.Rotation = v, 0, 360)
            .Commit(this, "SyncBadgeSpin", length: 1100, easing: Easing.Linear, repeat: () => true);
    }

    private void StopSpin()
    {
        if (!_spinning) return;
        this.AbortAnimation("SyncBadgeSpin");
        StateIcon.Rotation = 0;
        _spinning = false;
    }

    // busy-exempt: opens the app's Sync page; no work that waits is started
    private void OnBadgeTapped(object? sender, TappedEventArgs e) => _source?.Open();
}
