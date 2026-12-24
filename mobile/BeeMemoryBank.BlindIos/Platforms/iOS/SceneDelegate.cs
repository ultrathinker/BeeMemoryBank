using Foundation;
using UIKit;

namespace BeeMemoryBank.BlindIos;

/// <summary>
/// The app's one window, in the scene life cycle (Info.plist, UIApplicationSceneManifest). An app built with the iOS 27 SDK that does not
/// adopt it is ended by iOS 27 at launch, before anything is on the screen. With scenes the links come here, not to the app delegate.
/// </summary>
[Register("SceneDelegate")]
public class SceneDelegate : MauiUISceneDelegate
{
    /// <summary>A link that started the app comes with the connection; it is opened once the window is made, in that window's pages.</summary>
    public override void WillConnect(UIScene scene, UISceneSession session, UISceneConnectionOptions connectionOptions)
    {
        base.WillConnect(scene, session, connectionOptions);
        HandleLinks(connectionOptions.UrlContexts);
    }

    /// <summary>A bmb-blind-call: or bmb-invite: link while the app runs (the Camera scanned a QR code, or a pasted link was tapped).</summary>
    public override bool OpenUrl(UIScene scene, NSSet<UIOpenUrlContext> urlContexts) =>
        HandleLinks(urlContexts) || base.OpenUrl(scene, urlContexts);

    private static bool HandleLinks(NSSet<UIOpenUrlContext>? contexts)
    {
        var handled = false;
        foreach (var context in contexts?.ToArray() ?? [])
            handled |= App.TryHandleLink(context.Url?.AbsoluteString);
        return handled;
    }
}
