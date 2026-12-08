using System.Diagnostics;
using System.Security.Claims;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.API.Services.Signup;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using OpenShock.API.Models.Requests;
using OpenShock.API.Models.Response;
using OpenShock.API.OAuth;
using OpenShock.API.Services.Account;
using OpenShock.API.Services.OAuthConnection;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication;
using OpenShock.Common.Errors;
using OpenShock.Common.Extensions;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Options;
using OpenShock.Common.Utils;

namespace OpenShock.API.Controller.OAuth;

public sealed partial class OAuthController
{
    /// <summary>
    /// Finalize an OAuth flow by creating a new account with the external identity.
    /// </summary>
    /// <remarks>
    /// Authenticates via the temporary OAuth flow cookie (set during the provider callback).
    /// When the provider verified the email, the account is created and the regular session cookie set.
    /// Otherwise an activation code is mailed and the response has <c>isVerified</c> false: the account is
    /// created once that code is entered in this browser, see POST /1/account/activate.
    /// No access/refresh tokens are returned.
    /// </remarks>
    /// <param name="provider">Provider key (e.g. <c>discord</c>).</param>
    /// <param name="body">Request body containing optional <c>Email</c> and <c>Username</c> overrides.</param>
    /// <param name="connectionService"></param>
    /// <param name="accountOptions"></param>
    /// <param name="cancellationToken"></param>
    [HttpPost("{provider}/signup-finalize")]
    [ApiVersion(1)]
    [TrustedOrigin]
    [EnableRateLimiting("auth")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> OAuthSignupFinalize(
        [FromRoute] string provider,
        [FromBody] OAuthFinalizeRequest body,
        [FromServices] IOAuthConnectionService connectionService,
        [FromServices] AccountOptions accountOptions,
        CancellationToken cancellationToken)
    {
        if (!accountOptions.RegistrationEnabled)
            return Problem(SignupError.RegistrationDisabled);

        // If domain is not supported for cookies, cancel the flow
        var domain = GetCurrentCookieDomain();
        if (string.IsNullOrEmpty(domain))
        {
            await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);
            return Problem(OAuthError.InternalError);
        }
        
        var result = await ValidateOAuthFlowAsync();
        if (result is not ValidatedFlowContext auth)
        {
            return result switch
            {
                OAuthFlowStateMissing => Problem(OAuthError.FlowNotFound),
                OAuthFlowDataInvalid => Problem(OAuthError.InternalError),
                // The compiler treats a union that was just tested against a type as possibly empty.
                ValidatedFlowContext or null => throw new UnreachableException()
            };
        }
        
        if (User.HasOpenShockUserIdentity())
        {
            return Problem(OAuthError.FlowRequiresAnonymous);
        }

        // 1) Defense-in-depth: ensure the flow’s provider matches the route
        if (!string.Equals(auth.Provider, provider, StringComparison.OrdinalIgnoreCase) || auth.Flow != OAuthFlow.LoginOrCreate)
        {
            await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);
            return Problem(OAuthError.FlowMismatch);
        }

        // External identity basics from claims (added by your handler)
        var externalAccountEmail = auth.Principal.FindFirst(ClaimTypes.Email)?.Value;
        var username = body.Username ?? auth.ExternalAccountDisplayName ?? auth.ExternalAccountName;
        var email = body.Email ?? externalAccountEmail;

        if (string.IsNullOrWhiteSpace(auth.ExternalAccountId) || string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(username))
        {
            return Problem(OAuthError.FlowMissingData);
        }

        var isVerifiedString = auth.Principal.FindFirst(OAuthConstants.ClaimEmailVerified)?.Value;
        var isEmailTrusted = StringUtils.IsTruthy(isVerifiedString) && string.Equals(externalAccountEmail, email, StringComparison.InvariantCultureIgnoreCase);

        // Do not allow creation if this external is already linked anywhere.
        var alreadyLinked = await connectionService.ConnectionExistsAsync(provider, auth.ExternalAccountId, cancellationToken);
        if (alreadyLinked)
        {
            await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);
            return Problem(OAuthError.ExternalAlreadyLinked);
        }

        // Replaces whatever signup this identity left unfinished, most likely because the email was
        // mistyped and the code never arrived.
        var signup = await _signups.SignUpWithOAuthAsync(
            email,
            username,
            provider,
            auth.ExternalAccountId,
            auth.ExternalAccountDisplayName ?? auth.ExternalAccountName,
            isEmailTrusted,
            cancellationToken
        );

        switch (signup.Value)
        {
            case User newUser:
                // The provider vouches for the address, so the account exists: sign in.
                await CreateSession(newUser.Id, domain);
                await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);
                return Ok(LoginV2OkResponse.FromUser(newUser));

            case PendingSignup pending:
                // Lets this browser enter the code mailed to the address, and ask for it again.
                SignupBrowserCookie.Set(HttpContext, pending.Id);
                await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);
                return Ok(LoginV2OkResponse.FromPendingSignup(pending));

            case TooManyActivationEmails:
                // The flow cookie is kept here too: a different address can still be tried.
                return Problem(AccountError.AccountActivationResendTooMany);

            default:
                // Username or email already exists: conflict.
                // Do NOT clear the flow cookie so the frontend can retry with a different username.
                return Problem(SignupError.UsernameOrEmailExists);
        }
    }
}
