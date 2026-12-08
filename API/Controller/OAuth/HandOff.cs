using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using OpenShock.API.OAuth;
using OpenShock.API.Services.Account;
using OpenShock.API.Services.OAuthConnection;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Extensions;
using OpenShock.Common.OpenShockDb;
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
        var target = await ValidateOAuthFlowAsync() switch
        {
            OAuthFlowStateMissing => HandOffTarget.Error("oauthFlowNotStarted"),
            OAuthFlowDataInvalid => HandOffTarget.Error("internalError"),
            ValidatedFlowContext auth => await HandOffAsync(auth, provider, connectionService, cancellationToken)
        };

        if (!target.KeepFlow) await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);

        return Redirect(new Uri(frontendOptions.BaseUrl, target.Path).ToString());
    }

    /// <summary>
    /// Where the handoff sends the browser. The flow cookie is dropped unless the flow continues on the frontend.
    /// </summary>
    private readonly record struct HandOffTarget(string Path, bool KeepFlow = false)
    {
        public static HandOffTarget Home => new("/home");

        public static HandOffTarget Error(string errorType)
            => new($"/oauth/error?error={Uri.EscapeDataString(errorType)}");

        public static HandOffTarget Connections(string statusType)
            => new($"/settings/connections?status={Uri.EscapeDataString(statusType)}");

        /// <summary>
        /// The flow cookie is kept: the signup form needs it, and it lets someone who mistyped their email
        /// start over with the right one instead of waiting for a mail that never arrives (see OAuthSignupFinalize).
        /// </summary>
        public static HandOffTarget ContinueSignup(string provider, bool pending)
            => new($"/oauth/{Uri.EscapeDataString(provider)}/create{(pending ? "?pending=1" : "")}", KeepFlow: true);
    }

    private async Task<HandOffTarget> HandOffAsync(ValidatedFlowContext auth, string provider, IOAuthConnectionService connectionService, CancellationToken cancellationToken)
    {
        // Defense-in-depth: ensure the flow’s provider matches the route
        if (!string.Equals(auth.Provider, provider, StringComparison.OrdinalIgnoreCase)) return HandOffTarget.Error("providerMismatch");

        var connection = await connectionService.GetByProviderExternalIdAsync(provider, auth.ExternalAccountId, cancellationToken);

        return auth.Flow switch
        {
            OAuthFlow.LoginOrCreate => await HandOffLoginOrCreateAsync(auth, provider, connection, cancellationToken),
            OAuthFlow.Link => await HandOffLinkAsync(auth, provider, connection, connectionService, cancellationToken),
            _ => HandOffTarget.Error("internalError")
        };
    }

    private async Task<HandOffTarget> HandOffLoginOrCreateAsync(ValidatedFlowContext auth, string provider, UserOAuthConnection? connection, CancellationToken cancellationToken)
    {
        if (User.HasOpenShockUserIdentity()) return HandOffTarget.Error("mustBeAnonymous");

        if (connection is null)
        {
            // If the provider returned an email that already belongs to an existing OpenShock
            // user, do not allow creating a second account with the same email. The user must
            // log in to that account and link the provider from the connections settings.
            // Only for an address the provider verified: an unverified one is whatever the caller typed
            // at the provider, and answering for it would tell anyone which emails are registered.
            var externalEmail = auth.Principal.FindFirst(ClaimTypes.Email)?.Value;
            if (!string.IsNullOrWhiteSpace(externalEmail) &&
                StringUtils.IsTruthy(auth.Principal.FindFirst(OAuthConstants.ClaimEmailVerified)?.Value))
            {
                var emailRegistered = await _accountService.IsEmailRegisteredAsync(externalEmail, cancellationToken);
                if (emailRegistered) return HandOffTarget.Error("emailAlreadyRegistered");
            }

            // The identity started a signup that was never completed. The caller just proved they hold
            // the identity, so this browser holds the signup from now on and can enter its code. A new
            // code is mailed as well (rate limited inside the service).
            var pending = await _signups.GetPendingSignupByOAuthIdentityAsync(provider, auth.ExternalAccountId, cancellationToken);
            if (pending is not null)
            {
                await HttpContext.ResumePendingSignupAsync(_signups, pending.Id, _logger, cancellationToken);
            }

            // No connection -> continue to CREATE flow on frontend
            return HandOffTarget.ContinueSignup(provider, pending: pending is not null);
        }

        // Session auth rejects (and deletes) sessions of unactivated or deactivated users, so creating
        // one here would bounce the user silently back to the login page. Surface the reason instead.
        if (connection.User.UserDeactivation is not null) return HandOffTarget.Error("accountDeactivated");

        // Accounts are created activated. The ones that are not predate that and were left for an
        // admin to look at (see the PendingSignups migration); only an admin can activate them.
        if (connection.User.ActivatedAt is null) return HandOffTarget.Error("accountNotActivated");

        // Direct sign-in
        var domain = GetCurrentCookieDomain();
        if (string.IsNullOrEmpty(domain)) return HandOffTarget.Error("internalError");

        await CreateSession(connection.UserId, domain);

        return HandOffTarget.Home;
    }

    private async Task<HandOffTarget> HandOffLinkAsync(ValidatedFlowContext auth, string provider, UserOAuthConnection? connection, IOAuthConnectionService connectionService, CancellationToken cancellationToken)
    {
        var identity = User.TryGetOpenShockUserIdentity();
        if (identity is null) return HandOffTarget.Error("mustBeAuthenticated");

        var userId = identity.GetClaimValueAsGuid(ClaimTypes.NameIdentifier);

        if (connection is not null) return HandOffTarget.Connections(connection.UserId == userId ? "alreadyLinked" : "linkedToAnotherAccount");

        var ok = await connectionService.TryAddConnectionAsync(userId, provider, auth.ExternalAccountId, auth.ExternalAccountDisplayName ?? auth.ExternalAccountName, actorId: userId, cancellationToken);
        if (!ok) return HandOffTarget.Connections("linkFailed");

        // Direct sign-in
        var domain = GetCurrentCookieDomain();
        if (string.IsNullOrEmpty(domain)) return HandOffTarget.Connections("internalError");

        await CreateSession(userId, domain);

        return HandOffTarget.Connections("linked");
    }
}
