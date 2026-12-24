using Foundation;
using UIKit;

namespace BeeMemoryBank.FullIos;

/// <summary>
/// The app's one window, in the scene life cycle (Info.plist, UIApplicationSceneManifest). An app built with the iOS 27 SDK that does not
/// adopt it is ended by iOS 27 at launch, before anything is on the screen. With scenes the links come here, not to the app delegate.
/// </summary>
[Register("SceneDelegate")]
public class SceneDelegate : MauiUISceneDelegate
{
    /// <summary>A bmb-join: link that started the app comes with the connection; it is kept before the window is made and shown once the start is over.</summary>
    public override void WillConnect(UIScene scene, UISceneSession session, UISceneConnectionOptions connectionOptions)
    {
        HandleLinks(connectionOptions.UrlContexts);
        base.WillConnect(scene, session, connectionOptions);
    }

    /// <summary>A bmb-join: link while the app runs (the Camera scanned a computer's join QR code, or the code was tapped).</summary>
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
