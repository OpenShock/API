using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using OpenShock.Common.Constants;
using OpenShock.Common.Options;

namespace OpenShock.Common.Authentication;

/// <summary>
/// Cookie set while this browser has a signup waiting for its activation code. It tells the frontend that
/// there is one (so it can offer the code form and the "didn't get the email?" button) and lets the browser
/// ask for the code again without typing an address, so the resend endpoint can't be aimed at arbitrary
/// inboxes or used to probe which emails are registered. The cookie alone is enough for a (rate limited) resend.
/// </summary>
/// <remarks>
/// The value is a time-limited data protection payload holding the pending signup's id (keys are persisted to
/// the database, so every API instance can read it); it cannot be forged or pointed at another signup.
/// <para>
/// Deliberately not HttpOnly: the frontend is a static SPA and reads the cookie's presence to decide what to
/// show. HttpOnly would buy little anyway - script on the page could call the endpoint with the cookie attached
/// regardless - and a leaked token can only resend (rate limited) codes to that signup's own inbox.
/// </para>
/// <para>
/// It is not proof of anything else. What lets a browser enter the code is
/// <see cref="SignupBrowserCookie"/>, which is set and removed together with this one.
/// </para>
/// </remarks>
public static class ActivationResendCookie
{
    private const string ProtectorPurpose = "OpenShock.ActivationResendCookie";

    public static string CreateToken(IDataProtectionProvider provider, Guid signupId)
        => GetProtector(provider).Protect(signupId.ToString(), Duration.ActivationResendWindow);

    public static void Set(HttpContext context, Guid signupId, string domain)
    {
        var provider = context.RequestServices.GetRequiredService<IDataProtectionProvider>();
        var frontendOptions = context.RequestServices.GetRequiredService<FrontendOptions>();

        context.Response.Cookies.Append(AuthConstants.ActivationResendCookieName, CreateToken(provider, signupId), new CookieOptions
        {
            Expires = DateTimeOffset.UtcNow.Add(Duration.ActivationResendWindow),
            Secure = context.Request.IsHttps || frontendOptions.CookieSecure,
            HttpOnly = false,
            SameSite = SameSiteMode.Lax,
            Domain = domain
        });

        SignupBrowserCookie.Set(context, signupId);
    }

    public static bool TryGetSignupId(HttpContext context, [NotNullWhen(true)] out Guid? signupId)
    {
        signupId = null;
        if (!context.Request.Cookies.TryGetValue(AuthConstants.ActivationResendCookieName, out var token) || string.IsNullOrEmpty(token))
            return false;

        var provider = context.RequestServices.GetRequiredService<IDataProtectionProvider>();
        try
        {
            if (!Guid.TryParse(GetProtector(provider).Unprotect(token), out var id)) return false;
            signupId = id;
            return true;
        }
        catch (CryptographicException)
        {
            // Tampered, expired, or signed with a revoked key.
            return false;
        }
    }

    /// <summary>Deletes the cookie, if the request carries one, on every configured cookie domain.</summary>
    public static void Remove(HttpContext context)
    {
        SignupBrowserCookie.Remove(context);

        if (!context.Request.Cookies.ContainsKey(AuthConstants.ActivationResendCookieName)) return;

        // A service without frontend options (the LiveControlGateway) never issues this cookie and does not
        // know the domains to remove it from: leave it for the API, rather than fail the request over it.
        var frontendOptions = context.RequestServices.GetService<FrontendOptions>();
        if (frontendOptions is null) return;

        foreach (var domain in frontendOptions.CookieDomains)
        {
            context.Response.Cookies.Delete(AuthConstants.ActivationResendCookieName, new CookieOptions { Domain = domain });
        }
    }

    private static ITimeLimitedDataProtector GetProtector(IDataProtectionProvider provider)
        => provider.CreateProtector(ProtectorPurpose).ToTimeLimitedDataProtector();
}
