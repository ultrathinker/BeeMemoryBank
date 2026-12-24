using BeeMemoryBank.Hosting.AspNetCore;

namespace BeeMemoryBank.Web.Middleware;

/// <summary>
/// Per-IP throttling for the Web layer's anonymous, password-checking endpoints.
///
/// <para>
/// The API has its own <c>RateLimitMiddleware</c>, and it exempts the Web layer via the internal
/// key, not by IP — so the Web process's loopback hop does not double-throttle browser traffic.
/// The split is deliberate: the API's limiter keys on the trusted-inside exception (the key the
/// Web layer presents), and this limiter keys on the real remote client IP that
/// <c>ForwardedHeadersExtensions</c> already rewrote. Without it, two password oracles would be
/// unbounded from the internet, each spending a full Argon2id derivation (64 MiB, t=3) per guess:
/// </para>
/// <list type="bullet">
/// <item><description>
/// <c>POST /Login</c> — ordinary sign-in, plus (via a named handler on the same page)
/// <c>ContinueWithoutBackup</c>, which verifies the master password. Both are anonymous by
/// necessity: they exist for people who cannot authenticate yet.
/// </description></item>
/// <item><description>
/// <c>POST /Admin/ResetNode</c> — WIPES THE NODE on a correct master password. Not
/// anonymous (the page is superadmin-only), but throttled anyway: the master password is a second
/// credential in front of a destructive action, and a hijacked admin session must not get unlimited
/// guesses at it. There is deliberately no anonymous route onto this wipe (no
/// <c>/Login?handler=Reset</c>, no <c>/api-proxy/init/reset</c>); do not add one.
/// </description></item>
/// <item><description>
/// <c>POST /RecoverAccess</c> — "Forgot your password?": checks a recovery key and, on a match,
/// replaces a superadmin's password. Anonymous by necessity (the person cannot sign in), and each
/// attempt is an Argon2id derivation per recovery slot, so it has a budget of its own, small and
/// not shared with sign-in: nobody mistypes a 44-character key twenty times in good faith.
/// </description></item>
/// </list>
///
/// <para>
/// Runs after <c>UseLoopbackForwardedHeaders()</c> so <c>RemoteIpAddress</c> is the real client
/// when a trusted loopback reverse proxy is configured, and the direct peer otherwise. It never
/// reads <c>X-Forwarded-For</c> itself — an untrusted client could forge a fresh IP per request
/// and shed the limit entirely.
/// </para>
/// </summary>
public class PublicRateLimitMiddleware(RequestDelegate next, ILogger<PublicRateLimitMiddleware> logger)
{
    /// <summary>A page puts this in <c>HttpContext.Items</c> when the node was too busy to take the request: it used up none of the budget.</summary>
    public const string NotAnAttempt = "rate-limit.not-an-attempt";

    // Sign-in: generous enough that an office sharing one NAT address does not lock itself out on
    // a Monday morning, and any success clears the bucket outright (see OnSuccess below), so the
    // window only fills while nobody is getting in. Still turns "unlimited guesses" into ~240/hour.
    private static readonly SlidingWindowRateLimiter LoginLimiter = new(20, TimeSpan.FromMinutes(5));

    // Node reset: destructive and never routine. A legitimate admin needs one or two tries.
    private static readonly SlidingWindowRateLimiter ResetLimiter = new(5, TimeSpan.FromMinutes(15));

    // Forgot-password: a legitimate owner needs a try or two (a mistyped key, a password the rules
    // refuse), and the node keeps its own per-username budget behind this per-IP one.
    private static readonly SlidingWindowRateLimiter RecoverAccessLimiter = new(5, TimeSpan.FromMinutes(15));

    // "Show my password hint": no key derivation is spent, but the answer is still a username oracle ("this
    // name has a hint"), so it is bounded per address here and again per address on the node. The node keeps no
    // per-username budget: it would let a stranger lock a real person out of their own hint.
    private static readonly SlidingWindowRateLimiter PasswordHintLimiter = new(10, TimeSpan.FromMinutes(15));

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Method != HttpMethods.Post)
        {
            await next(context);
            return;
        }

        var path = RateLimitPath.Normalize(context.Request.Path.Value);

        // Classification lives in RateLimitPath so it can be unit-tested: both mistakes possible
        // here are silent ones. The same page serves several handlers and they are not equally
        // dangerous — most pages of the Admin area post routine config, /Admin/ResetNode WIPES THE NODE.
        //
        // The bucket key is the ROUTE CLASS, not the path, so any second route onto the same
        // destructive action shares one budget instead of doubling it.
        var route = RateLimitPath.Classify(path, context.Request.Query["handler"]);
        var (limiter, label, keySuffix) = route switch
        {
            RateLimitedRoute.NodeReset => (ResetLimiter, "node reset", "reset"),
            RateLimitedRoute.Login => (LoginLimiter, "login", "login"),
            RateLimitedRoute.RecoverAccess => (RecoverAccessLimiter, "recovery-key reset", "recover"),
            RateLimitedRoute.PasswordHint => (PasswordHintLimiter, "password hint", "hint"),
            _ => (null, "", "")
        };
        if (limiter == null)
        {
            await next(context);
            return;
        }

        var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var key = $"{ip}:{keySuffix}";

        if (!limiter.TryAcquire(key, out var attempt))
        {
            logger.LogWarning("Rate limit exceeded for {IP} on {Path} ({Label})", ip, path, label);
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = ((int)limiter.Window.TotalSeconds).ToString();
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("Too many attempts. Try again later.");
            return;
        }

        await next(context);

        if (IsSuccess(path, context.Response.StatusCode))
            limiter.Reset(key);
        else if (context.Items.ContainsKey(NotAnAttempt))
            limiter.Refund(key, attempt);
    }

    /// <summary>
    /// TEST-ONLY: drops every recorded /RecoverAccess attempt. The limiters are process-wide statics, so
    /// without this a test that burns the budget would starve every later test of the same process.
    /// </summary>
    internal static void ResetRecoverAccessForTests() => RecoverAccessLimiter.ResetAll();

    /// <summary>TEST-ONLY: drops every recorded "Show my password hint" attempt (the limiter is a process-wide static).</summary>
    internal static void ResetPasswordHintForTests() => PasswordHintLimiter.ResetAll();

    /// <summary>
    /// Whether the completed request actually got in — the signal that this IP is a legitimate
    /// user rather than a guesser, so its window can be forgiven.
    /// </summary>
    /// <remarks>
    /// A failed Razor login re-renders the page as 200 with an error message; only success
    /// redirects (to the return URL). So for /Login a 3xx is the only success signal and 200
    /// explicitly is not (/RecoverAccess works the same way). The Admin reset handler always redirects — to /Setup on success, back to
    /// /Admin/ResetNode with an <c>err</c> query value on a wrong password — so a status code cannot tell the
    /// two apart, and its bucket is deliberately never reset: five wipe attempts per 15 minutes is
    /// already far above what a legitimate admin needs.
    /// </remarks>
    private static bool IsSuccess(string path, int statusCode) => path switch
    {
        RateLimitPath.LoginPath => statusCode is >= 300 and < 400,
        // Like /Login: a refused attempt re-renders the page as 200, a changed password redirects
        // to the "done" screen, so only a 3xx forgives the address.
        RateLimitPath.RecoverAccessPath => statusCode is >= 300 and < 400,
        _ => false
    };
}
