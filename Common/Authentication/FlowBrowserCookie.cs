using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using OpenShock.Common.Constants;
using OpenShock.Common.Options;
using OpenShock.Common.Services.Geo;
using OpenShock.Common.Utils;

namespace OpenShock.Common.Authentication;

/// <summary>A flow whose mailed code only works in the browser that started it, see <see cref="FlowBrowserCookie"/>.</summary>
public enum BrowserFlow
{
    Signup,
    PasswordReset,
    EmailChange
}

/// <summary>
/// Marks the browser that started a mailed flow (a signup, a password reset or an email change), so the
/// mailed code is only accepted there, and a link from the mail can tell whether it was opened there.
/// </summary>
/// <remarks>
/// It is the only trace of the flow in the browser, and it is a credential, so nothing but the API gets
/// to see it: <c>HttpOnly</c>, no <c>Domain</c>, and over HTTPS the <c>__Host-</c> name prefix, which
/// browsers refuse to accept from anything but this exact host. A cookie shared across the cookie domain
/// could be planted by any sibling subdomain, and planting one would let someone who started a flow for
/// another person's address have that person complete it for them. The frontend cannot read it either; it
/// asks the API whether this browser holds the flow.
/// <para>
/// It also carries the country the flow was started from, when that could be resolved. Presented from a
/// different country it is ignored, and the flow has to be started again. Country and not address:
/// addresses change too often on mobile networks for an exact match to be worth the false alarms. A
/// request whose country cannot be resolved is let through, so a missing GeoIP database does not disable
/// the cookie.
/// </para>
/// Each flow has its own cookie, so starting one does not abandon another.
/// </remarks>
public static class FlowBrowserCookie
{
    private const char PayloadSeparator = '|';

    /// <summary>The cookie name used for a request: <c>__Host-</c> prefixed whenever cookies are secure.</summary>
    public static string GetName(HttpContext context, BrowserFlow flow) => IsSecure(context)
        ? GetNames(flow).Secure
        : GetNames(flow).Plain;

    /// <param name="provider"></param>
    /// <param name="flow"></param>
    /// <param name="flowId"></param>
    /// <param name="countryCode">Country the flow was started from, or null when it is not known.</param>
    public static string CreateToken(IDataProtectionProvider provider, BrowserFlow flow, Guid flowId, string? countryCode = null)
        => GetProtector(provider, flow).Protect($"{flowId}{PayloadSeparator}{countryCode}", GetLifetime(flow));

    public static void Set(HttpContext context, BrowserFlow flow, Guid flowId)
    {
        var provider = context.RequestServices.GetRequiredService<IDataProtectionProvider>();

        context.Response.Cookies.Append(GetName(context, flow), CreateToken(provider, flow, flowId, GetCountryCode(context)), new CookieOptions
        {
            Expires = DateTimeOffset.UtcNow.Add(GetLifetime(flow)),
            Secure = IsSecure(context),
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Path = "/"
        });
    }

    public static bool TryGetFlowId(HttpContext context, BrowserFlow flow, [NotNullWhen(true)] out Guid? flowId)
    {
        flowId = null;

        // Only the name that matches this deployment: over HTTPS an unprefixed cookie is exactly what a
        // sibling subdomain could have planted.
        if (!context.Request.Cookies.TryGetValue(GetName(context, flow), out var token) || string.IsNullOrEmpty(token))
            return false;

        var provider = context.RequestServices.GetRequiredService<IDataProtectionProvider>();
        try
        {
            var payload = GetProtector(provider, flow).Unprotect(token).AsSpan();
            var separator = payload.IndexOf(PayloadSeparator);
            if (separator < 0 || !Guid.TryParse(payload[..separator], out var id)) return false;

            // Only a known mismatch counts: unknown on either side says nothing.
            var flowCountry = payload[(separator + 1)..];
            var currentCountry = flowCountry.IsEmpty ? null : GetCountryCode(context);
            if (currentCountry is not null
                && !flowCountry.Equals(currentCountry, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            flowId = id;
            return true;
        }
        catch (CryptographicException)
        {
            // Tampered, expired, or signed with a revoked key.
            return false;
        }
    }

    /// <summary>Deletes the cookie, if the request carries one, under either of its names.</summary>
    /// <remarks>
    /// Only called once the flow is completed or gone.
    /// Goes by what the request carries instead of <see cref="GetName"/>, so a cookie left from before the deployment switched to HTTPS is cleared as well.
    /// </remarks>
    public static void Remove(HttpContext context, BrowserFlow flow)
    {
        var (plain, secure) = GetNames(flow);

        // A __Host- cookie only exists as a secure one, and browsers ignore its removal unless that is secure too.
        if (context.Request.Cookies.ContainsKey(secure))
            Delete(context, secure, secure: true);

        if (context.Request.Cookies.ContainsKey(plain))
            Delete(context, plain, secure: context.Request.IsHttps);
    }

    private static void Delete(HttpContext context, string name, bool secure)
    {
        context.Response.Cookies.Delete(name, new CookieOptions
        {
            Secure = secure,
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Path = "/"
        });
    }

    private static (string Plain, string Secure) GetNames(BrowserFlow flow) => flow switch
    {
        BrowserFlow.Signup => (AuthConstants.SignupBrowserCookieName, AuthConstants.SignupBrowserSecureCookieName),
        BrowserFlow.PasswordReset => (AuthConstants.PasswordResetBrowserCookieName, AuthConstants.PasswordResetBrowserSecureCookieName),
        BrowserFlow.EmailChange => (AuthConstants.EmailChangeBrowserCookieName, AuthConstants.EmailChangeBrowserSecureCookieName),
        _ => throw new ArgumentOutOfRangeException(nameof(flow), flow, null)
    };

    private static TimeSpan GetLifetime(BrowserFlow flow) => flow switch
    {
        BrowserFlow.Signup => Duration.PendingSignupLifetime,
        BrowserFlow.PasswordReset => Duration.PasswordResetRequestLifetime,
        BrowserFlow.EmailChange => Duration.EmailChangeRequestLifetime,
        _ => throw new ArgumentOutOfRangeException(nameof(flow), flow, null)
    };

    // The signup purpose predates the other flows and is kept, so cookies already handed out stay readable.
    private static ITimeLimitedDataProtector GetProtector(IDataProtectionProvider provider, BrowserFlow flow)
        => provider.CreateProtector(flow == BrowserFlow.Signup ? "OpenShock.SignupBrowserCookie" : $"OpenShock.FlowBrowserCookie.{flow}").ToTimeLimitedDataProtector();

    private static string? GetCountryCode(HttpContext context)
    {
        var countryCode = context.RequestServices.GetRequiredService<IIpEnrichmentService>().Enrich(context.GetRemoteIP())?.CountryCode;
        return string.IsNullOrEmpty(countryCode) ? null : countryCode;
    }

    private static bool IsSecure(HttpContext context)
        => context.Request.IsHttps || context.RequestServices.GetRequiredService<FrontendOptions>().CookieSecure;
}
