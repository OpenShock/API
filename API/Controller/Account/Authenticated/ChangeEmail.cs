using System.Diagnostics;
using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using OpenShock.API.Models.Requests;
using OpenShock.API.Services.Account;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication;
using OpenShock.Common.Errors;
using OpenShock.Common.Utils;
using OpenShock.Internal.Common.Problems;
using Results = OpenShock.Common.Results;

namespace OpenShock.API.Controller.Account.Authenticated;

public sealed partial class AuthenticatedAccountController
{
    /// <summary>
    /// Initiate an email change for the current user. A code is mailed to the new address; the change
    /// is not applied until it is confirmed with POST /1/account/email-change/verify.
    /// </summary>
    /// <remarks>
    /// This browser is marked by a cookie, so the mail's link can confirm the change right away when it
    /// is opened here, and show the code to enter here when it is opened anywhere else.
    /// </remarks>
    /// <param name="body"></param>
    /// <param name="cancellationToken"></param>
    [HttpPost("email-change")]
    [ApiVersion(1)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)] // EmailChangeUnchanged
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status401Unauthorized, MediaTypeNames.Application.ProblemJson)] // AccountOAuthOnly
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status403Forbidden, MediaTypeNames.Application.ProblemJson)] // PasswordChangeInvalidPassword
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)] // EmailChangeAlreadyInUse
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status429TooManyRequests, MediaTypeNames.Application.ProblemJson)] // EmailChangeTooMany
    // notActivated / deactivated / notFound are blocked by UserSessionAuthentication before reaching this controller.
    public async Task<IActionResult> ChangeEmail([FromBody] ChangeEmailRequest body, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(CurrentUser.PasswordHash))
        {
            return Problem(AccountError.AccountOAuthOnly);
        }

        if (!HashingUtils.VerifyPassword(body.CurrentPassword, CurrentUser.PasswordHash).Verified)
        {
            return Problem(AccountError.PasswordChangeInvalidPassword);
        }

        var result = await _accountService.CreateEmailChangeFlowAsync(CurrentUser.Id, body.Email, actorId: CurrentUser.Id, cancellationToken: cancellationToken);

        if (result is EmailChangeCreated created)
            FlowBrowserCookie.Set(HttpContext, BrowserFlow.EmailChange, created.EmailChangeId);

        return result switch
        {
            EmailChangeCreated => Ok(),
            EmailAlreadyInUse => Problem(AccountError.EmailChangeAlreadyInUse),
            EmailUnchanged => Problem(AccountError.EmailChangeUnchanged),
            TooManyEmailChanges => Problem(AccountError.EmailChangeTooMany),
            AccountNotActivated => throw new UnreachableException("Authenticated user is not activated"),
            AccountDeactivated => throw new UnreachableException("Authenticated user is deactivated"),
            Results.NotFound => throw new UnreachableException("Authenticated user not found in database")
        };
    }
}
