namespace BeeMemoryBank.Web.Services;

/// <summary>
/// How long the sign-in page waits for the node's answer before it says that the node is still opening. Below the minute after which a reverse
/// proxy usually gives up on a request, so that the person reads that sentence and not the proxy's error. The node goes on meanwhile.
/// </summary>
public sealed record SignInPatience(TimeSpan Wait);
