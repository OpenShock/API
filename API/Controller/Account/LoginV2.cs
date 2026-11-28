using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using OpenShock.API.Errors;
using OpenShock.API.Models.Requests;
using OpenShock.API.Models.Response;
using OpenShock.API.Services.Account;
using OpenShock.API.Services.Turnstile;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication;
using OpenShock.Common.Errors;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Services.AutomationTokens;
using OpenShock.Internal.Common.Problems;
using Results = OpenShock.Common.Results;

namespace OpenShock.API.Controller.Account;

public sealed partial class AccountController
{
    /// <summary>
    /// Authenticate a user
    /// </summary>
    /// <response code="200">User successfully logged in</response>
    /// <response code="401">Invalid username or password</response>
    [HttpPost("login")]
    [ApiVersion(2)]
    [EnableRateLimiting("auth")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<LoginV2OkResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status401Unauthorized, MediaTypeNames.Application.ProblemJson)] // InvalidCredentials
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status403Forbidden, MediaTypeNames.Application.ProblemJson)] // InvalidDomain, AutomationTokenNotAllowedForAccount
    public async Task<IActionResult> LoginV2(
        [FromBody] LoginV2 body,
        [FromServices] ICloudflareTurnstileService turnstileService,
        [FromServices] IAutomationTokenService automationTokens,
        CancellationToken cancellationToken)
    {
        var cookieDomain = GetCurrentCookieDomain();
        if (cookieDomain is null) return Problem(LoginError.InvalidDomain);

        var turnstileError = await VerifyTurnstileAsync(turnstileService, body.TurnstileResponse, cancellationToken);
        if (turnstileError is not null) return turnstileError;

        // Checked before the password is: with Turnstile and rate limits lifted, an automation token must not
        // be usable to guess passwords of privileged accounts.
        if (!await automationTokens.CanUseForLoginAsync(body.UsernameOrEmail, cancellationToken))
            return Problem(AutomationTokenError.NotAllowedForAccount);

        var getAccountResult = await _accountService.GetAccountByCredentialsAsync(body.UsernameOrEmail, body.Password, cancellationToken);
        return getAccountResult switch
        {
            User account => await CompleteLoginAsync(account, cookieDomain),
            Results.NotFound => Problem(LoginError.InvalidCredentials),
            AccountDeactivated => Problem(AccountError.AccountDeactivated),
            AccountNotActivated => Problem(AccountError.AccountNotActivated),
            AccountIsOAuthOnly => Problem(AccountError.AccountOAuthOnly),
            PendingSignupCredentials pending => await ResumeSignupAndRejectAsync(pending.PendingSignupId, cookieDomain)
        };

        async Task<IActionResult> CompleteLoginAsync(User account, string domain)
        {
            if (!await automationTokens.TryRecordUseAsync(account.Id, AutomationTokenFlow.Login, cancellationToken))
                return Problem(AutomationTokenError.NotAllowedForAccount);

            // The password was checked against the account as it was read; if it was replaced since, this
            // sign-in used the old one.
            var signedIn = await CreateSession(account.Id, domain, account.SecurityStamp);
            if (!signedIn) return Problem(LoginError.InvalidCredentials);

            return Ok(LoginV2OkResponse.FromUser(account));
        }

        // The password is the one a signup was started with, so the caller is whoever started it: this
        // browser holds the signup from now on and can enter its code. A new code is mailed as well (rate
        // limited inside the service), and the response is the same whether or not a mail went out.
        async Task<IActionResult> ResumeSignupAndRejectAsync(Guid pendingSignupId, string domain)
        {
            ActivationResendCookie.Set(HttpContext, pendingSignupId, domain);

            try
            {
                await _accountService.ResendActivationCodeAsync(pendingSignupId, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Best effort: a failed resend must not turn the AccountNotActivated answer into a 500.
                _logger.LogError(ex, "Failed to resend activation code on login");
            }

            return Problem(AccountError.AccountNotActivated);
        }
    }
}
