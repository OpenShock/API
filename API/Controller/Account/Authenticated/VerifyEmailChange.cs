using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using OpenShock.API.Services.Account;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication;
using OpenShock.Common.DataAnnotations;
using OpenShock.Common.Errors;
using OpenShock.Internal.Common.Problems;
using Results = OpenShock.Common.Results;

namespace OpenShock.API.Controller.Account.Authenticated;

public sealed partial class AuthenticatedAccountController
{
    /// <summary>
    /// The current user's newest email change that can still be confirmed
    /// </summary>
    /// <remarks>
    /// Tells a frontend whether to offer the code form, and whether a link from the verification mail was
    /// opened in the browser that asked for the change (the link carries the id).
    /// </remarks>
    /// <response code="200">There is a pending email change</response>
    /// <response code="400">There is no pending email change</response>
    [HttpGet("email-change")]
    [ApiVersion(1)]
    [ProducesResponseType<PendingEmailChangeResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)] // EmailChangeNotFound
    public async Task<IActionResult> GetPendingEmailChange(CancellationToken cancellationToken)
    {
        var pending = await _accountService.GetPendingEmailChangeAsync(CurrentUser.Id, cancellationToken);
        if (pending is null) return Problem(AccountError.EmailChangeNotFound);

        var heldHere = FlowBrowserCookie.TryGetFlowId(HttpContext, BrowserFlow.EmailChange, out var heldId) && heldId == pending.Id;

        return Ok(new PendingEmailChangeResponse
        {
            Id = pending.Id,
            NewEmail = pending.NewEmail,
            RequestedInThisBrowser = heldHere
        });
    }

    /// <summary>
    /// Confirm a pending email change of the current user with the code mailed to the new address
    /// </summary>
    /// <remarks>
    /// Requires a session of the account that requested the change. The code is mailed to an address the
    /// account does not own yet, so it proves nothing about the account: accepted anonymously, a stranger
    /// entering it would put their address on someone else's account. A wrong code counts as an attempt.
    /// </remarks>
    /// <response code="200">Email change verified and applied</response>
    /// <response code="400">The code is wrong, or the change is gone, expired or belongs to another account</response>
    /// <response code="409">The new email address was claimed by another account before verification completed</response>
    [HttpPost("email-change/verify")]
    [ApiVersion(1)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)] // EmailChangeNotFound, EmailChangeCodeInvalid
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)] // EmailChangeAlreadyInUse
    public async Task<IActionResult> EmailVerify([FromBody] VerifyEmailChangeRequest body, CancellationToken cancellationToken)
    {
        var result = await _accountService.TryVerifyEmailAsync(CurrentUser.Id, body.Id, body.Code, cancellationToken);

        // Applied or gone: the cookie has nothing left to do.
        if (result is VerifyEmailSuccess or Results.NotFound)
            FlowBrowserCookie.Remove(HttpContext, BrowserFlow.EmailChange);

        return result switch
        {
            VerifyEmailSuccess => Ok(),
            MailCodeInvalid => Problem(AccountError.EmailChangeCodeInvalid),
            Results.NotFound => Problem(AccountError.EmailChangeNotFound),
            EmailAlreadyInUse => Problem(AccountError.EmailChangeAlreadyInUse)
        };
    }

    /// <summary>
    /// Verify a pending email change of the current user. Retired: use POST /1/account/email-change/verify instead.
    /// </summary>
    [Obsolete("Retired. Use POST /1/account/email-change/verify instead.")]
    [HttpPost("verify-email")]
    [ApiVersion(1)]
    [ApiExplorerSettings(IgnoreApi = true)]
    public IActionResult EmailVerifyLegacy() => Problem(GoneError.EndpointRetired("POST /1/account/email-change/verify"));

    public sealed class PendingEmailChangeResponse
    {
        /// <summary>The id the verification mail's link carries.</summary>
        public required Guid Id { get; init; }

        /// <summary>The address the code went to.</summary>
        public required string NewEmail { get; init; }

        /// <summary>Whether this browser asked for the change.</summary>
        public required bool RequestedInThisBrowser { get; init; }
    }

    public sealed class VerifyEmailChangeRequest
    {
        /// <summary>The email change to confirm, as <c>GET /1/account/email-change</c> or the mail's link gives it.</summary>
        public required Guid Id { get; init; }

        /// <summary>The code from the verification email. Case and the dash do not matter.</summary>
        [MailCode]
        public required string Code { get; init; }
    }
}
