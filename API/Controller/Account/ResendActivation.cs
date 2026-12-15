using System.Net.Mime;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.API.Services.Signup;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using OpenShock.API.Services.Account;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication;
using OpenShock.Common.Errors;
using OpenShock.Internal.Common.Problems;
using Results = OpenShock.Common.Results;

namespace OpenShock.API.Controller.Account;

public sealed partial class AccountController
{
    /// <summary>
    /// Mail a new activation code for the signup this browser holds
    /// </summary>
    /// <remarks>
    /// Identifies the signup by the signup cookie, not by an email address, so it can only target
    /// a signup this browser started (or signed in to) and can't be used to probe registered emails. The new
    /// code replaces the previous one.
    /// </remarks>
    /// <response code="200">Activation email enqueued</response>
    /// <response code="400">No pending signup for this browser (missing/expired cookie, or already completed)</response>
    /// <response code="429">An activation email was sent too recently</response>
    [HttpPost("activate/resend")]
    [ApiVersion(1)]
    [TrustedOrigin]
    [EnableRateLimiting("auth")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)] // AccountActivationResendUnavailable
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status429TooManyRequests, MediaTypeNames.Application.ProblemJson)] // AccountActivationResendTooMany
    public async Task<IActionResult> ResendActivation(CancellationToken cancellationToken)
    {
        if (!SignupBrowserCookie.TryGetSignupId(HttpContext, out var signupId))
        {
            return Problem(AccountError.AccountActivationResendUnavailable);
        }

        var result = await _signups.ResendActivationCodeAsync(signupId.Value, cancellationToken: cancellationToken);

        // Completed or gone: the cookie has nothing left to do.
        if (result is Results.NotFound)
            SignupBrowserCookie.Remove(HttpContext);

        return result switch
        {
            Results.Success => Ok(),
            TooManyActivationEmails => Problem(AccountError.AccountActivationResendTooMany),
            Results.NotFound => Problem(AccountError.AccountActivationResendUnavailable)
        };
    }
}
