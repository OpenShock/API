using System.Net.Mime;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.API.Services.Signup;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using OpenShock.API.Models.Requests;
using OpenShock.API.Services.Account;
using OpenShock.API.Services.Turnstile;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication;
using OpenShock.Common.Errors;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Options;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Account;

public sealed partial class AccountController
{
    /// <summary>
    /// Signs up a new user
    /// </summary>
    /// <remarks>
    /// Mails an activation code to the address. The account is created once that code is entered in this
    /// browser, see POST /1/account/activate.
    /// </remarks>
    /// <param name="body"></param>
    /// <param name="turnstileService"></param>
    /// <param name="accountOptions"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">Signup started, activation code mailed</response>
    /// <response code="400">Username or email already exists</response>
    /// <response code="429">The address was mailed too many activation codes already</response>
    [HttpPost("signup")]
    [ApiVersion(2)]
    [TrustedOrigin]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status429TooManyRequests, MediaTypeNames.Application.ProblemJson)] // AccountActivationResendTooMany
    [EnableRateLimiting("auth")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)] // EmailOrUsernameAlreadyExists
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status403Forbidden, MediaTypeNames.Application.ProblemJson)] // RegistrationDisabled or InvalidTurnstileResponse
    public async Task<IActionResult> SignUpV2(
        [FromBody] SignUpV2 body,
        [FromServices] ICloudflareTurnstileService turnstileService,
        [FromServices] AccountOptions accountOptions,
        CancellationToken cancellationToken)
    {
        if (!accountOptions.RegistrationEnabled)
            return Problem(SignupError.RegistrationDisabled);

        var turnstileError = await VerifyTurnstileAsync(turnstileService, body.TurnstileResponse, cancellationToken);
        if (turnstileError is not null) return turnstileError;

        var signup = await _signups.SignUpAsync(body.Email, body.Username, body.Password, cancellationToken);
        return signup switch
        {
            // Mail is disabled, so the account exists already.
            User _ => Ok(),
            PendingSignup pending => CompleteSignup(pending),
            AccountWithEmailOrUsernameExists => Problem(SignupError.UsernameOrEmailExists),
            // Told apart from a taken address: this one is not taken, and trying again later works.
            TooManyActivationEmails => Problem(AccountError.AccountActivationResendTooMany)
        };

        IActionResult CompleteSignup(PendingSignup pending)
        {
            // Lets this browser enter the code mailed to the address, and ask for it again.
            SignupBrowserCookie.Set(HttpContext, pending.Id);

            return Ok();
        }
    }
}
