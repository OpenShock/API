using System.Net.Mime;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.API.Services.Signup;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using OpenShock.API.Services.Account;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication;
using OpenShock.Common.DataAnnotations;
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
    /// <response code="409">The email or username was taken while the signup was pending. The signup is gone: sign up again</response>
    [HttpPost("activate")]
    [ApiVersion(1)]
    [TrustedOrigin]
    [EnableRateLimiting("auth")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)] // AccountActivationNotFound, AccountActivationCodeInvalid, AccountActivationCodeExpired
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)] // UsernameOrEmailExists
    public async Task<IActionResult> Activate([FromBody] ActivateRequest body, CancellationToken cancellationToken)
    {
        // An unusable cookie is left in place: it may only be unusable from here (see the country check in
        // SignupBrowserCookie), and it expires on its own.
        if (!SignupBrowserCookie.TryGetSignupId(HttpContext, out var signupId))
            return Problem(AccountError.AccountActivationNotFound);

        var result = await _signups.ActivatePendingSignupAsync(signupId.Value, body.Code, cancellationToken);

        // Completed, gone, or deleted because it can no longer be completed: the cookie has nothing left to do.
        if (result is DbUser or Results.NotFound or AccountWithEmailOrUsernameExists)
            SignupBrowserCookie.Remove(HttpContext);

        return result switch
        {
            DbUser => Ok(),
            ActivationCodeInvalid invalid => Problem(AccountError.AccountActivationCodeInvalid(invalid.AttemptsRemaining)),
            ActivationCodeExpired => Problem(AccountError.AccountActivationCodeExpired),
            AccountWithEmailOrUsernameExists => Problem(SignupError.UsernameOrEmailExists),
            Results.NotFound => Problem(AccountError.AccountActivationNotFound)
        };
    }

    /// <summary>
    /// The signup this browser holds and can complete, if any
    /// </summary>
    /// <remarks>
    /// The cookie that marks a browser as holding a signup is not readable by script, so this is how a
    /// frontend finds out whether to offer the code form, which address the code went to, whether a new
    /// code can be requested yet, and whether a link from an activation mail was opened in this browser
    /// (the link carries the id).
    /// </remarks>
    /// <response code="200">This browser holds a pending signup</response>
    /// <response code="400">This browser holds no pending signup</response>
    [HttpGet("activate")]
    [ApiVersion(1)]
    [TrustedOrigin]
    [ProducesResponseType<PendingActivationResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)] // AccountActivationNotFound
    public async Task<IActionResult> GetPendingActivation(CancellationToken cancellationToken)
    {
        if (!SignupBrowserCookie.TryGetSignupId(HttpContext, out var signupId))
            return Problem(AccountError.AccountActivationNotFound);

        var status = await _signups.GetPendingSignupStatusAsync(signupId.Value, cancellationToken);
        if (status is null)
        {
            SignupBrowserCookie.Remove(HttpContext);
            return Problem(AccountError.AccountActivationNotFound);
        }

        return Ok(new PendingActivationResponse
        {
            Id = signupId.Value,
            Email = status.Email,
            Username = status.Username,
            ResendAvailableAt = status.ResendAvailableAt,
            ResendsRemaining = status.ResendsRemaining
        });
    }

    public sealed class PendingActivationResponse
    {
        /// <summary>The id the activation mail's link carries.</summary>
        public required Guid Id { get; init; }

        /// <summary>The address the code was mailed to.</summary>
        public required string Email { get; init; }

        public required string Username { get; init; }

        /// <summary>When a new code can be requested. In the past when one can be requested now.</summary>
        public required DateTime ResendAvailableAt { get; init; }

        /// <summary>How many more codes can be requested today. At zero a resend is refused whatever the time.</summary>
        public required int ResendsRemaining { get; init; }
    }

    public sealed class ActivateRequest
    {
        /// <summary>The code from the activation email. Case and the dash do not matter.</summary>
        [MailCode]
        public required string Code { get; init; }
    }
}
