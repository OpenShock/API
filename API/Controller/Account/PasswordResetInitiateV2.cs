using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using OpenShock.API.Models.Requests;
using OpenShock.API.Services.Account;
using OpenShock.API.Services.Turnstile;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.Errors;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Services.AutomationTokens;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Account;

public sealed partial class AccountController
{
    /// <summary>
    /// Initiate a password reset. Retired: use POST /2/account/password-reset instead.
    /// </summary>
    [Obsolete("Retired. Use POST /2/account/password-reset instead.")]
    [HttpPost("reset-password")]
    [ApiVersion(2)]
    [ApiExplorerSettings(IgnoreApi = true)]
    public IActionResult PasswordResetInitiateV2Legacy() => Problem(GoneError.EndpointRetired("POST /2/account/password-reset"));
    
    /// <summary>
    /// Initiate a password reset
    /// </summary>
    /// <remarks>
    /// Mails a code and a link to the address if it has an account. This browser is marked by a cookie, so
    /// the code can be entered here, and the link can tell whether it was opened here. The cookie is set
    /// whether or not the address has an account, so the response says nothing about that.
    /// </remarks>
    /// <response code="200">Password reset email sent if the email is associated to an registered account</response>
    [HttpPost("password-reset")]
    [ApiVersion(2)]
    [TrustedOrigin]
    [EnableRateLimiting("auth")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status403Forbidden, MediaTypeNames.Application.ProblemJson)]
    public async Task<IActionResult> PasswordResetInitiateV2([FromBody] PasswordResetRequestV2 body, [FromServices] ICloudflareTurnstileService turnstileService, [FromServices] IAutomationTokenService automationTokens, CancellationToken cancellationToken)
    {
        var turnstileError = await VerifyTurnstileAsync(turnstileService, body.TurnstileResponse, cancellationToken);
        if (turnstileError is not null) return turnstileError;

        // Privileged accounts must never be reached through a bypassed flow. The lookup runs only on the
        // bypass path, so the normal path keeps its timing profile, and the response stays the generic
        // 200 so this does not become an admin-account oracle.
        var useRecorded = await automationTokens.TryRecordUseByEmailAsync(body.Email, AutomationTokenFlow.PasswordReset, cancellationToken);
        if (!useRecorded)
        {
            _logger.LogWarning("Refused a bypassed password reset for a privileged account");
            FlowBrowserCookie.Set(HttpContext, BrowserFlow.PasswordReset, Guid.CreateVersion7());
            return Ok();
        }

        var result = await _accountService.CreatePasswordResetFlowAsync(body.Email, cancellationToken);

        // A reset that does not exist is held just like a real one, and no code ever matches it.
        var resetId = result is PasswordResetCreated created ? created.PasswordResetId : Guid.CreateVersion7();
        FlowBrowserCookie.Set(HttpContext, BrowserFlow.PasswordReset, resetId);

        return Ok();
    }
}
