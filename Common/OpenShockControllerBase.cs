using Microsoft.AspNetCore.Mvc;
using OpenShock.Common.Authentication;
using OpenShock.Common.Constants;
using OpenShock.Common.Extensions;
using OpenShock.Common.Models;
using OpenShock.Common.Options;
using OpenShock.Common.Services.Geo;
using OpenShock.Common.Services.Session;
using OpenShock.Common.Utils;

namespace OpenShock.Common;

// Inherits Problem(OpenShockProblem) from OpenShock.Internal.Common.OpenShockControllerBase;
// the members below are OpenShock-API-specific and stay local.
public abstract class OpenShockControllerBase : Internal.Common.OpenShockControllerBase
{
    /// <summary>
    /// Convenience wrapper for <see cref="OpenShock.Common.Extensions.HttpContextExtensions.GetRequiredItemByType{T}(HttpContext)"/>.
    /// </summary>
    [NonAction]
    protected T GetRequiredItem<T>() where T : class => HttpContext.GetRequiredItemByType<T>();

    /// <summary>
    /// Convenience wrapper for <see cref="OpenShock.Common.Extensions.HttpContextExtensions.GetItemByType{T}(HttpContext)"/>.
    /// </summary>
    [NonAction]
    protected T? GetOptionalItem<T>() where T : class => HttpContext.GetItemByType<T>();

    [NonAction]
    protected OkObjectResult LegacyDataOk<T>(T data, string message = "") where T : notnull
    {
        return Ok(new LegacyDataResponse<T>(data, message));
    }

    [NonAction]
    protected CreatedResult LegacyDataCreated<T>(string? uri, T data) where T : notnull
    {
        return Created(uri, new LegacyDataResponse<T>(data));
    }

    [NonAction]
    protected OkObjectResult LegacyEmptyOk(string message = "")
    {
        return Ok(new LegacyEmptyResponse(message));
    }

    [NonAction]
    protected string? GetCurrentCookieDomain()
    {
        var cookieDomains = HttpContext.RequestServices.GetRequiredService<FrontendOptions>().CookieDomains;
        return DomainUtils.GetBestMatchingCookieDomain(HttpContext.Request.Host.Host, cookieDomains);
    }

    /// <param name="accountId"></param>
    /// <param name="domain"></param>
    /// <param name="isStillAllowed">
    /// Asked once the session exists, for a sign-in whose credential may have been replaced while it was
    /// being checked. It has to be asked afterwards: whatever replaced the credential also signs out every
    /// session, and only a session that already exists is caught by that. When it answers false, or
    /// cannot answer, the session is dropped again.
    /// </param>
    /// <returns>False when the session was dropped; nothing was set on the response.</returns>
    [NonAction]
    protected async Task<bool> CreateSession(Guid accountId, string domain, Func<Task<bool>>? isStillAllowed = null)
    {
        var frontendOptions = HttpContext.RequestServices.GetRequiredService<FrontendOptions>();
        var sessionService = HttpContext.RequestServices.GetRequiredService<ISessionService>();
        var enrichmentService = HttpContext.RequestServices.GetRequiredService<IIpEnrichmentService>();

        var remoteIp = HttpContext.GetRemoteIP();
        var userAgent = HttpContext.GetUserAgent();
        var enrichment = enrichmentService.Enrich(remoteIp);

        var session = await sessionService.CreateSessionAsync(accountId, userAgent, remoteIp, actorId: accountId, enrichment: enrichment);

        if (isStillAllowed is not null)
        {
            var allowed = false;
            try
            {
                allowed = await isStillAllowed();
            }
            finally
            {
                if (!allowed) await TryDeleteSessionAsync(sessionService, session.Id);
            }

            if (!allowed) return false;
        }

        HttpContext.Response.Cookies.Append(AuthConstants.UserSessionCookieName, session.Token, new CookieOptions
        {
            Expires = DateTimeOffset.UtcNow.Add(Duration.LoginSessionLifetime),
            // Either signal is enough to mark the cookie Secure: the request scheme is the authoritative
            // one (X-Forwarded-Proto is honoured for trusted proxies), and the configured frontend
            // scheme covers a proxy that fails to forward it. Only a plain-HTTP request against a
            // plain-HTTP frontend - dev and integration tests - yields a non-secure cookie.
            Secure = HttpContext.Request.IsHttps || frontendOptions.CookieSecure,
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Domain = domain
        });

        return true;
    }

    /// <summary>Deletes a session that must not be used. Does not throw, so it never hides why it was called.</summary>
    private async Task TryDeleteSessionAsync(ISessionService sessionService, Guid sessionId)
    {
        try
        {
            await sessionService.DeleteSessionByIdAsync(sessionId);
        }
        catch (Exception ex)
        {
            HttpContext.RequestServices.GetRequiredService<ILogger<OpenShockControllerBase>>()
                .LogError(ex, "Failed to delete session {SessionId} of a sign-in that is no longer allowed", sessionId);
        }
    }

    [NonAction]
    protected void RemoveSessionKeyCookie()
    {
        var cookieDomains = HttpContext.RequestServices.GetRequiredService<FrontendOptions>().CookieDomains;
        foreach (var domain in cookieDomains)
        {
            HttpContext.Response.Cookies.Delete(AuthConstants.UserSessionCookieName, new CookieOptions { Domain = domain });
        }
    }
}
