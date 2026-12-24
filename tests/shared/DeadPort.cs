namespace BeeMemoryBank.TestSupport;

/// <summary>
/// An address of this machine where nobody listens. Port 1 is outside the range a system hands out to a server that asks for any port, so no
/// server of a test can get it, and a connection is refused at once on Linux, Windows and macOS. A port found free and given back can go to
/// the test's own server; a port that is taken but not listened on is refused on Linux and Windows, while macOS lets the connection hang.
/// </summary>
public static class DeadPort
{
    public const string Url = "http://127.0.0.1:1";
    public const string HttpsUrl = "https://127.0.0.1:1";
}
