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
    /// Check if a password reset is in progress. Retired: the reset is completed with the mailed code in the browser that asked for it.
    /// </summary>
    [Obsolete("Retired. Use GET /1/account/password-reset instead.")]
    [HttpHead("recover/{passwordResetId}/{secret}")]
    [ApiVersion(1)]
    [ApiExplorerSettings(IgnoreApi = true)]
    public IActionResult PasswordResetCheckValidLegacy([FromRoute] Guid passwordResetId, [FromRoute] string secret)
        => Problem(GoneError.EndpointRetired("GET /1/account/password-reset"));

    /// <summary>
    /// Check if a password reset is in progress. Retired: the reset is completed with the mailed code in the browser that asked for it.
    /// </summary>
    [Obsolete("Retired. Use GET /1/account/password-reset instead.")]
    [HttpGet("password-reset/{passwordResetId}/{secret}")]
    [ApiVersion(1)]
    [ApiExplorerSettings(IgnoreApi = true)]
    public IActionResult PasswordResetCheckValidRetired([FromRoute] Guid passwordResetId, [FromRoute] string secret)
        => Problem(GoneError.EndpointRetired("GET /1/account/password-reset"));

    /// <summary>
    /// The password reset this browser asked for, if any
    /// </summary>
    /// <remarks>
    /// The cookie that marks the browser is not readable by script, so this is how a frontend finds out
    /// whether to offer the code form, and whether a link from a reset mail was opened in the browser that
    /// asked for that reset (the link carries the id), so it can go straight on instead of asking first. A browser that asked for a reset of an address with
    /// no account gets an id too, which no mail will ever carry.
    /// </remarks>
    /// <response code="200">This browser asked for a password reset</response>
    /// <response code="404">This browser asked for no password reset, or from another country</response>
    [HttpGet("password-reset")]
    [ApiVersion(1)]
    [TrustedOrigin]
    [ProducesResponseType<PendingPasswordResetResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // PasswordResetNotFound
    public IActionResult GetPendingPasswordReset()
    {
        if (!FlowBrowserCookie.TryGetFlowId(HttpContext, BrowserFlow.PasswordReset, out var resetId))
            return Problem(PasswordResetError.PasswordResetNotFound);

        return Ok(new PendingPasswordResetResponse { Id = resetId.Value });
    }

    /// <summary>
    /// Check the mailed code of a password reset, without using it up
    /// </summary>
    /// <remarks>
    /// Lets a frontend check the code before asking for a new password. The reset is the one named by
    /// <c>id</c> (from the mail's link), or else the one this browser asked for. A wrong code counts as an attempt.
    /// </remarks>
    /// <response code="200">The code is right</response>
    /// <response code="400">The code is wrong, or the reset has expired or was guessed at too often</response>
    /// <response code="404">No id was given and this browser asked for no password reset</response>
    [HttpPost("password-reset/check")]
    [ApiVersion(1)]
    [TrustedOrigin]
    [EnableRateLimiting("auth")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)] // PasswordResetCodeInvalid
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // PasswordResetNotFound
    public async Task<IActionResult> PasswordResetCheckCode([FromBody] PasswordResetCodeRequest body, CancellationToken cancellationToken)
    {
        var resetId = body.Id ?? HeldPasswordResetId();
        if (resetId is null)
            return Problem(PasswordResetError.PasswordResetNotFound);

        var result = await _accountService.CheckPasswordResetCodeAsync(resetId.Value, body.Code, cancellationToken);

        // A reset that is gone answers like a wrong code: one that never existed must not stand out.
        return result switch
        {
            Results.Success => Ok(),
            MailCodeInvalid or Results.NotFound => Problem(PasswordResetError.PasswordResetCodeInvalid)
        };
    }

    public sealed class PendingPasswordResetResponse
    {
        /// <summary>The id the reset mail's link carries.</summary>
        public required Guid Id { get; init; }
    }

    /// <summary>The password reset this browser asked for, if any.</summary>
    private Guid? HeldPasswordResetId()
        => FlowBrowserCookie.TryGetFlowId(HttpContext, BrowserFlow.PasswordReset, out var resetId) ? resetId : null;

    public sealed class PasswordResetCodeRequest
    {
        /// <summary>The reset, as the mail's link names it. Left out, the one this browser asked for.</summary>
        public Guid? Id { get; init; }

        /// <summary>The code from the password reset email. Case and the dash do not matter.</summary>
        [MailCode]
        public required string Code { get; init; }
    }
}
