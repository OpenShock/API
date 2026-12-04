using Microsoft.AspNetCore.Mvc;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Errors;
using AccountSvc = OpenShock.API.Services.Account;
using Results = OpenShock.Common.Results;

namespace OpenShock.API.Controller.Admin;

public sealed partial class AdminController
{
    /// <summary>
    /// Activates a user that was left unactivated
    /// </summary>
    /// <remarks>
    /// Accounts are created activated. This is for the few from before that were kept unactivated for an
    /// admin to look at: nothing else can activate them, and until then they cannot sign in.
    /// </remarks>
    /// <response code="200">OK</response>
    /// <response code="401">Unauthorized</response>
    [HttpPut("users/{userId}/activate")]
    [ApiVersion(1)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> ActivateUser(
        [FromRoute] Guid userId,
        [FromServices] AccountSvc.IAccountService accountService,
        CancellationToken cancellationToken)
    {
        PedanticallyEnsureAdmin();

        var result = await accountService.ActivateAccountAsync(CurrentUser.Id, userId, cancellationToken);
        return result switch
        {
            Results.Success => Ok("Account activated"),
            AccountSvc.Unauthorized => Problem(AccountActivationError.Unauthorized),
            Results.NotFound => NotFound("User not found")
        };
    }
}
