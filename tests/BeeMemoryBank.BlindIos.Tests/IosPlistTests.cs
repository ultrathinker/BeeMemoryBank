using System.Xml;
using System.Xml.Linq;
using BeeMemoryBank.BlindIos.Services;
using BeeMemoryBank.Boundary;

namespace BeeMemoryBank.BlindIos.Tests;

/// <summary>
/// What the app declares to iOS (Platforms/iOS/Info.plist, Entitlements.plist, PrivacyInfo.xcprivacy): the two background tasks and no
/// other background mode, nothing that loosens App Transport Security, the local-network reason, the call-code link, and a Keychain group
/// of its own.
/// </summary>
public class IosPlistTests
{
    private static string PlatformFile(string name) =>
        Path.Combine(VaultBoundary.RepoRoot(), "mobile", "BeeMemoryBank.BlindIos", "Platforms", "iOS", name);

    private static XElement Dict(string file)
    {
        using var reader = XmlReader.Create(PlatformFile(file), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
        return XDocument.Load(reader).Root!.Element("dict")!;
    }

    /// <summary>The value element that follows &lt;key&gt;name&lt;/key&gt; in a plist dict, or null.</summary>
    private static XElement? Value(XElement dict, string key) =>
        dict.Elements("key").FirstOrDefault(k => k.Value == key)?.ElementsAfterSelf().First();

    private static List<string> Strings(XElement? array) => array?.Elements("string").Select(s => s.Value).ToList() ?? [];

    [Fact]
    public void TheBackgroundTasks_AreExactlyTheTwoTheAppRegisters_AndNoOtherBackgroundModeIsDeclared()
    {
        var info = Dict("Info.plist");
        Strings(Value(info, "BGTaskSchedulerPermittedIdentifiers"))
            .Should().BeEquivalentTo(IosBackgroundRounds.SyncTaskId, IosBackgroundRounds.WorkTaskId);
        // No audio, VoIP, location or remote-notification tricks to stay alive: a blind copy keeps no socket and listens on no port.
        Strings(Value(info, "UIBackgroundModes")).Should().BeEquivalentTo("fetch", "processing");
    }

    [Fact]
    public void AppTransportSecurity_IsNotLoosened_AndTheLocalNetworkReasonIsGiven()
    {
        var info = Dict("Info.plist");
        // The node is reached through the managed handler and its pin; nothing here opens plain http or arbitrary loads.
        Value(info, "NSAppTransportSecurity").Should().BeNull();
        File.ReadAllText(PlatformFile("Info.plist")).Should().NotContain("NSAllowsArbitraryLoads").And.NotContain("NSExceptionDomains");
        Value(info, "NSLocalNetworkUsageDescription")!.Value.Should().Contain("node");
    }

    [Fact]
    public void TheCallCodeLink_OpensTheApp()
    {
        var types = Value(Dict("Info.plist"), "CFBundleURLTypes")!;
        types.Descendants("string").Select(s => s.Value).Should().Contain("bmb-blind-call");
    }

    [Fact]
    public void TheInvitationLink_OpensTheApp_NextToTheCallCodeLink_EachSchemeUnderANameOfItsOwn()
    {
        // The system Camera opens a custom-scheme link in the app that registered it: a bmb-invite: QR code needs no scanner in the app.
        var types = Value(Dict("Info.plist"), "CFBundleURLTypes")!.Elements("dict").ToList();
        var schemes = types.SelectMany(t => Strings(Value(t, "CFBundleURLSchemes"))).ToList();
        schemes.Should().BeEquivalentTo(IosLinks.CallCodeScheme, IosLinks.InvitationScheme);
        schemes.Should().Contain("bmb-invite").And.Contain("bmb-blind-call");
        types.Select(t => Value(t, "CFBundleURLName")!.Value).Should().OnlyHaveUniqueItems().And.HaveCount(2);
        // Nothing else is asked of the system for it: no camera permission (the Camera app does the reading), no associated domains.
        File.ReadAllText(PlatformFile("Info.plist")).Should().NotContain("NSCameraUsageDescription");
        Dict("Entitlements.plist").Elements("key").Select(k => k.Value).Should().Equal("keychain-access-groups");
    }

    [Fact]
    public void TheBundleVersion_IsDerivedFromTheRepositoryVersion_AndNotHardCodedInThePlist()
    {
        var project = File.ReadAllText(Path.Combine(VaultBoundary.RepoRoot(), "mobile", "BeeMemoryBank.BlindIos", "BeeMemoryBank.BlindIos.csproj"));
        project.Should().Contain("<ApplicationDisplayVersion>$(_BmbCoreVersion)</ApplicationDisplayVersion>")
            .And.Contain("<ApplicationVersion>$([MSBuild]::Add(");
        var plist = File.ReadAllText(PlatformFile("Info.plist"));
        plist.Should().NotContain("CFBundleShortVersionString").And.NotContain("CFBundleVersion");
    }

    /// <summary>
    /// iOS 27 ends an app built with its SDK at launch when the app has not adopted the scene life cycle. The manifest must name MAUI's own
    /// configuration and the class that is registered in the code; with scenes the links come to the scene delegate, never to the app delegate.
    /// </summary>
    [Fact]
    public void TheApp_AdoptsTheSceneLifeCycle_WithOneWindow_AndTakesItsLinksThere()
    {
        var manifest = Value(Dict("Info.plist"), "UIApplicationSceneManifest")!;
        Value(manifest, "UIApplicationSupportsMultipleScenes")!.Name.LocalName.Should().Be("false");
        var scene = Value(Value(manifest, "UISceneConfigurations")!, "UIWindowSceneSessionRoleApplication")!.Elements("dict").Single();
        Value(scene, "UISceneConfigurationName")!.Value.Should().Be("__MAUI_DEFAULT_SCENE_CONFIGURATION__");

        var source = File.ReadAllText(PlatformFile("SceneDelegate.cs"));
        source.Should().Contain($"[Register(\"{Value(scene, "UISceneDelegateClassName")!.Value}\")]").And.Contain(": MauiUISceneDelegate");
        source.Should().Contain("HandleLinks(connectionOptions.UrlContexts)").And.Contain("HandleLinks(urlContexts)");
        File.ReadAllText(PlatformFile("AppDelegate.cs")).Should().NotContain("OpenUrl", "with scenes iOS never calls it there");
    }

    [Fact]
    public void TheOnlyEntitlement_IsTheAppsOwnKeychainGroup()
    {
        var entitlements = Dict("Entitlements.plist");
        entitlements.Elements("key").Select(k => k.Value).Should().Equal("keychain-access-groups");
        // Its own group (team prefix + its bundle id), never a group shared with another app, no iCloud.
        Strings(Value(entitlements, "keychain-access-groups")).Should().Equal("$(AppIdentifierPrefix)$(CFBundleIdentifier)");
    }

    [Fact]
    public void ThePrivacyManifest_DeclaresNoTracking_AndTheReasonsOfTheApisTheRuntimeUses()
    {
        var privacy = Dict("PrivacyInfo.xcprivacy");
        Value(privacy, "NSPrivacyTracking")!.Name.LocalName.Should().Be("false");
        var categories = Value(privacy, "NSPrivacyAccessedAPITypes")!.Elements("dict").Select(d => Value(d, "NSPrivacyAccessedAPIType")!.Value);
        categories.Should().BeEquivalentTo("NSPrivacyAccessedAPICategoryFileTimestamp", "NSPrivacyAccessedAPICategorySystemBootTime",
            "NSPrivacyAccessedAPICategoryDiskSpace", "NSPrivacyAccessedAPICategoryUserDefaults");
    }
}
