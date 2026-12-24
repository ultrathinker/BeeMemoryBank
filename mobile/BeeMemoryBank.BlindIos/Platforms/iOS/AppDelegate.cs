using BeeMemoryBank.BlindIos.Platforms.iOS;
using Foundation;
using UIKit;

namespace BeeMemoryBank.BlindIos;

[Register("AppDelegate")]
public class AppDelegate : MauiUIApplicationDelegate
{
    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

    public override bool FinishedLaunching(UIApplication application, NSDictionary? launchOptions)
    {
        var started = base.FinishedLaunching(application, launchOptions);
        // The background task handlers must be registered before launching ends, also when iOS starts the app only to run one of them.
        IPlatformApplication.Current?.Services.GetService<IosBlindBackground>()?.Register();
        return started;
    }
}
