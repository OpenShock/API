using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.DataProtection;

namespace OpenShock.Common.Authentication;

/// <summary>
/// <see cref="FlowBrowserCookie"/> for a pending signup: the browser that started it, or one that has since signed in with the credential the signup carries.
/// Only such a browser can enter the mailed activation code, so the code is worth nothing to whoever merely receives the mail, and a signup started by someone else cannot be completed by the person the mail went to.
/// </summary>
/// <remarks>
/// Signing in to an account does not remove it: the signup may be for another account, and its cookie is still the only way this browser can complete it.
/// </remarks>
public static class SignupBrowserCookie
{
    public static string GetName(HttpContext context) => FlowBrowserCookie.GetName(context, BrowserFlow.Signup);

    public static string CreateToken(IDataProtectionProvider provider, Guid signupId, string? countryCode = null)
        => FlowBrowserCookie.CreateToken(provider, BrowserFlow.Signup, signupId, countryCode);

    public static void Set(HttpContext context, Guid signupId) => FlowBrowserCookie.Set(context, BrowserFlow.Signup, signupId);

    public static bool TryGetSignupId(HttpContext context, [NotNullWhen(true)] out Guid? signupId)
        => FlowBrowserCookie.TryGetFlowId(context, BrowserFlow.Signup, out signupId);

    public static void Remove(HttpContext context) => FlowBrowserCookie.Remove(context, BrowserFlow.Signup);
}
