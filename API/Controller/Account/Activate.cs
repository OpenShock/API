using System.ComponentModel.DataAnnotations;
using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using OpenShock.API.Services.Account;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication;
using OpenShock.Common.Constants;
using OpenShock.Common.Errors;
using OpenShock.Internal.Common.Problems;
using DbUser = OpenShock.Common.OpenShockDb.User;
using Results = OpenShock.Common.Results;

namespace OpenShock.API.Controller.Account;

public sealed partial class AccountController
{
    /// <summary>
    /// Complete the signup this browser holds with the code mailed to its address
    /// </summary>
    /// <remarks>
    /// The signup is identified by a cookie, set when the signup was started and again when its password or
    /// linked provider is used to sign in. The code only works together with it: anyone can sign up with
    /// somebody else's address, so the mail alone proves nothing about who chose the account's credential.
    /// The account is created by this call. It does not sign in.
    /// </remarks>
    /// <response code="200">Account created</response>
    /// <response code="400">This browser holds no pending signup, the code is wrong, or it has expired</response>
    /// <response code="409">The email or username was taken while the signup was pending</response>
    [HttpPost("activate")]
    [ApiVersion(1)]
    [EnableRateLimiting("auth")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)] // AccountActivationNotFound, AccountActivationCodeInvalid, AccountActivationCodeExpired
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)] // UsernameOrEmailExists
    public async Task<IActionResult> Activate([FromBody] ActivateRequest body, CancellationToken cancellationToken)
    {
        if (!SignupBrowserCookie.TryGetSignupId(HttpContext, out var signupId))
        {
            // Tampered or expired (a no-op when there is no cookie), so the frontend stops offering the form.
            ActivationResendCookie.Remove(HttpContext);
            return Problem(AccountError.AccountActivationNotFound);
        }

        var result = await _accountService.ActivatePendingSignupAsync(signupId.Value, body.Code, cancellationToken);

        // Completed or gone: the cookies have nothing left to do.
        if (result is DbUser or Results.NotFound)
            ActivationResendCookie.Remove(HttpContext);

        return result switch
        {
            DbUser => Ok(),
            ActivationCodeInvalid invalid => Problem(AccountError.AccountActivationCodeInvalid(invalid.AttemptsRemaining)),
            ActivationCodeExpired => Problem(AccountError.AccountActivationCodeExpired),
            AccountWithEmailOrUsernameExists => Problem(SignupError.UsernameOrEmailExists),
            Results.NotFound => Problem(AccountError.AccountActivationNotFound)
        };
    }

    public sealed class ActivateRequest
    {
        /// <summary>The code from the activation email.</summary>
        [Required]
        [StringLength(AuthConstants.ActivationCodeLength, MinimumLength = AuthConstants.ActivationCodeLength)]
        public required string Code { get; init; }
    }
}
