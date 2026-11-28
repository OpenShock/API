using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using OpenShock.API.OAuth;
using OpenShock.API.Services.OAuthConnection;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication;
using OpenShock.Common.Extensions;
using OpenShock.Common.Options;
using OpenShock.Common.Utils;

namespace OpenShock.API.Controller.OAuth;

public sealed partial class OAuthController
{
    /// <summary>
    /// Handoff after provider callback. Decides next step (create, link, or direct sign-in).
    /// </summary>
    /// <remarks>
    /// Reads the temp OAuth flow principal (flow cookie set by middleware).
    /// If a matching connection exists -> signs in and redirects home.
    /// Otherwise -> redirects frontend to continue the chosen flow.
    /// </remarks>
    [HttpGet("{provider}/handoff")]
    [ApiVersion(1)]
    [EnableRateLimiting("auth")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> OAuthHandOff(
        [FromRoute] string provider,
        [FromServices] IOAuthConnectionService connectionService,
        [FromServices] FrontendOptions frontendOptions,
        CancellationToken cancellationToken)
    {
        var result = await ValidateOAuthFlowAsync();
        if (result is not ValidatedFlowContext auth)
        {
            var error = (OAuthValidationError)result.Value!;
            return error switch
            {
                OAuthValidationError.FlowStateMissing => RedirectFrontendError("oauthFlowNotStarted"),
                OAuthValidationError.FlowDataMissingOrInvalid => RedirectFrontendError("internalError"),
                _ => throw new ArgumentOutOfRangeException(nameof(error), error, null)
            };
        }

        // 1) Defense-in-depth: ensure the flow’s provider matches the route
        if (!string.Equals(auth.Provider, provider, StringComparison.OrdinalIgnoreCase))
        {
            await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);
            return RedirectFrontendError("providerMismatch");
        }

        var connection = await connectionService
            .GetByProviderExternalIdAsync(provider, auth.ExternalAccountId, cancellationToken);

        switch (auth.Flow)
        {
            case OAuthFlow.LoginOrCreate:
            {
                if (User.HasOpenShockUserIdentity())
                {
                    await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);
                    return RedirectFrontendError("mustBeAnonymous");
                }

                if (connection is null)
                {
                    // If the provider returned an email that already belongs to an existing OpenShock
                    // user, do not allow creating a second account with the same email. The user must
                    // log in to that account and link the provider from the connections settings.
                    // Only for an address the provider verified: an unverified one is whatever the caller typed
                    // at the provider, and answering for it would tell anyone which emails are registered.
                    var externalEmail = auth.Principal.FindFirst(ClaimTypes.Email)?.Value;
                    if (!string.IsNullOrWhiteSpace(externalEmail) &&
                        StringUtils.IsTruthy(auth.Principal.FindFirst(OAuthConstants.ClaimEmailVerified)?.Value) &&
                        await _accountService.IsEmailRegisteredAsync(externalEmail, cancellationToken))
                    {
                        await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);
                        return RedirectFrontendError("emailAlreadyRegistered");
                    }

                    // The identity started a signup that was never completed. The caller just proved they hold
                    // the identity, so this browser holds the signup from now on and can enter its code. A new
                    // code is mailed as well (rate limited inside the service). The flow cookie is kept: the
                    // signup form lets someone who mistyped their email start over with the right one instead
                    // of waiting for a mail that never arrives (see OAuthSignupFinalize).
                    var pending = await _accountService.GetPendingSignupByOAuthIdentityAsync(provider, auth.ExternalAccountId, cancellationToken);
                    if (pending is not null && GetCurrentCookieDomain() is { } pendingCookieDomain)
                    {
                        ActivationResendCookie.Set(HttpContext, pending.Id, pendingCookieDomain);

                        try
                        {
                            await _accountService.ResendActivationCodeAsync(pending.Id, cancellationToken);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // Best effort: the redirect below still tells the user what is going on.
                            _logger.LogError(ex, "Failed to resend activation code on OAuth login");
                        }

                        return RedirectFrontendPath($"/oauth/{Uri.EscapeDataString(provider)}/create?pending=1");
                    }

                    // No connection -> continue to CREATE flow on frontend
                    return RedirectFrontendPath($"/oauth/{Uri.EscapeDataString(provider)}/create");
                }

                // Session auth rejects (and deletes) sessions of deactivated users, so creating one here would
                // bounce the user silently back to the login page. Surface the reason instead.
                if (connection.User.UserDeactivation is not null)
                {
                    await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);
                    return RedirectFrontendError("accountDeactivated");
                }

                // Direct sign-in
                var domain = GetCurrentCookieDomain();
                if (string.IsNullOrEmpty(domain))
                {
                    await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);
                    return RedirectFrontendError("internalError");
                }

                await CreateSession(connection.UserId, domain);

                // Flow cookie no longer needed
                await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);

                return RedirectFrontendPath("/home");
            }

            case OAuthFlow.Link:
            {
                var identity = User.TryGetOpenShockUserIdentity();
                if (identity is null)
                {
                    await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);
                    return RedirectFrontendError("mustBeAuthenticated");
                }

                var userId = identity.GetClaimValueAsGuid(ClaimTypes.NameIdentifier);

                if (connection is not null)
                {
                    await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);
                    return RedirectFrontendConnections(connection.UserId == userId ? "alreadyLinked" : "linkedToAnotherAccount");
                } 
                
                var ok = await connectionService.TryAddConnectionAsync(userId, provider, auth.ExternalAccountId, auth.ExternalAccountDisplayName ?? auth.ExternalAccountName, actorId: userId, cancellationToken);
                if (!ok)
                {
                    await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);
                    return RedirectFrontendConnections("linkFailed");
                }

                // Direct sign-in
                var domain = GetCurrentCookieDomain();
                if (string.IsNullOrEmpty(domain))
                {
                    await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);
                    return RedirectFrontendConnections("internalError");
                }

                await CreateSession(userId, domain);

                // Flow cookie no longer needed
                await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);

                return RedirectFrontendConnections("linked");
            }

            default:
                await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);
                return RedirectFrontendError("internalError");
        }

        // --- helpers ---

        RedirectResult RedirectFrontendPath(string path)
        {
            return Redirect(new Uri(frontendOptions.BaseUrl, path).ToString());
        }

        RedirectResult RedirectFrontendError(string errorType)
            => RedirectFrontendPath($"/oauth/error?error={Uri.EscapeDataString(errorType)}");
        
        RedirectResult RedirectFrontendConnections(string statusType)
            => RedirectFrontendPath($"/settings/connections?status={Uri.EscapeDataString(statusType)}");
    }
}
