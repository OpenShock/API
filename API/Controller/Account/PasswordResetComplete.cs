using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using OpenShock.API.Services.Account;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.DataAnnotations;
using OpenShock.Common.Errors;
using OpenShock.Internal.Common.Problems;
using Results = OpenShock.Common.Results;

namespace OpenShock.API.Controller.Account;

public sealed partial class AccountController
{
    /// <summary>
    /// Complete a password reset process. Retired: use POST /1/account/password-reset/complete instead.
    /// </summary>
    [Obsolete("Retired. Use POST /1/account/password-reset/complete instead.")]
    [HttpPost("recover/{passwordResetId}/{secret}")]
    [ApiVersion(1)]
    [ApiExplorerSettings(IgnoreApi = true)]
    public IActionResult PasswordResetCompleteLegacy([FromRoute] Guid passwordResetId, [FromRoute] string secret)
        => Problem(GoneError.EndpointRetired("POST /1/account/password-reset/complete"));

    /// <summary>
    /// Complete a password reset process. Retired: use POST /1/account/password-reset/complete instead.
    /// </summary>
    [Obsolete("Retired. Use POST /1/account/password-reset/complete instead.")]
    [HttpPost("password-reset/{passwordResetId}/{secret}/complete")]
    [ApiVersion(1)]
    [ApiExplorerSettings(IgnoreApi = true)]
    public IActionResult PasswordResetCompleteRetired([FromRoute] Guid passwordResetId, [FromRoute] string secret)
        => Problem(GoneError.EndpointRetired("POST /1/account/password-reset/complete"));

    /// <summary>
    /// Complete a password reset with the mailed code
    /// </summary>
    /// <remarks>
    /// The reset is the one named by <c>id</c>, which the mail's link carries, or else the one this browser
    /// asked for. Reading the mail is what proves control of the account, so the link works in any browser;
    /// a frontend offers that as a choice when it is not the browser that asked.
    /// A wrong code counts as an attempt. Every session of the account is signed out; this call does not sign in.
    /// </remarks>
    /// <response code="200">Password successfully changed</response>
    /// <response code="400">The code is wrong, or the reset has expired or was guessed at too often</response>
    /// <response code="401">The account has been deactivated</response>
    /// <response code="404">No id was given and this browser asked for no password reset</response>
    [HttpPost("password-reset/complete")]
    [ApiVersion(1)]
    [TrustedOrigin]
    [EnableRateLimiting("auth")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)] // PasswordResetCodeInvalid
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status401Unauthorized, MediaTypeNames.Application.ProblemJson)] // AccountDeactivated
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // PasswordResetNotFound
    public async Task<IActionResult> PasswordResetComplete([FromBody] PasswordResetCompleteRequest body, CancellationToken cancellationToken)
    {
        var heldId = HeldPasswordResetId();
        var resetId = body.Id ?? heldId;
        if (resetId is null)
            return Problem(PasswordResetError.PasswordResetNotFound);

        var result = await _accountService.CompletePasswordResetFlowAsync(resetId.Value, body.Code, body.Password, cancellationToken);

        // Only when it was this browser's reset: one completed from a link leaves another reset of this browser alone.
        if (result is Results.Success && heldId == resetId)
            FlowBrowserCookie.Remove(HttpContext, BrowserFlow.PasswordReset);

        // A reset that is gone answers like a wrong code: one that never existed must not stand out.
        return result switch
        {
            Results.Success => Ok(),
            MailCodeInvalid or Results.NotFound => Problem(PasswordResetError.PasswordResetCodeInvalid),
            AccountDeactivated => Problem(AccountError.AccountDeactivated)
        };
    }

    public sealed class PasswordResetCompleteRequest
    {
        /// <summary>The reset, as the mail's link names it. Left out, the one this browser asked for.</summary>
        public Guid? Id { get; init; }

        /// <summary>The code from the password reset email. Case and the dash do not matter.</summary>
        [MailCode]
        public required string Code { get; init; }

        [Password(true)]
        public required string Password { get; init; }
    }
}
