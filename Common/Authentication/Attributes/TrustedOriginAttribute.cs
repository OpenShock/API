using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Net.Http.Headers;
using OpenShock.Common.Errors;
using OpenShock.Common.Options;

namespace OpenShock.Common.Authentication.Attributes;

/// <summary>
/// Refuses a request a browser sends from a page that is not the frontend. For the endpoints that hand a
/// browser a credential or act on one it holds without a session: signing up, signing in, and completing
/// a signup.
/// </summary>
/// <remarks>
/// CORS lets any origin call the API with cookies, and <c>SameSite</c> does not stop a sibling subdomain.
/// Without this, any page could sign the visitor's browser in to credentials of its own choosing, which
/// for a pending signup makes that browser the one holding it (see <see cref="SignupBrowserCookie"/>):
/// whoever signed up with someone else's address could have that person complete the signup for them.
/// <para>
/// Browsers add <c>Origin</c> to every cross-origin request and to every same-origin one that is not a
/// GET or HEAD, and a page cannot change it. A request without one does not come from a page, and whoever
/// sends it has no browser's cookies to abuse, so it is let through.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class TrustedOriginAttribute : Attribute, IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var request = context.HttpContext.Request;

        if (!request.Headers.TryGetValue(HeaderNames.Origin, out var origin) || origin.Count == 0) return;

        var frontendOptions = context.HttpContext.RequestServices.GetRequiredService<FrontendOptions>();

        // Anything but one well-formed origin is refused, "null" (a sandboxed or file page) included.
        if (origin.Count == 1
            && Uri.TryCreate(origin[0], UriKind.Absolute, out var originUri)
            && (IsOwnOrigin(request, originUri) || frontendOptions.IsFrontendOrigin(originUri)))
        {
            return;
        }

        context.Result = AuthorizationError.OriginNotTrusted.ToObjectResult(context.HttpContext);
    }

    /// <summary>
    /// A page the API serves itself, like its own documentation. Goes by host and port only: behind a
    /// proxy that terminates TLS the scheme this side sees need not be the one the browser used.
    /// </summary>
    private static bool IsOwnOrigin(HttpRequest request, Uri origin)
        => request.Host.HasValue && string.Equals(origin.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
}
