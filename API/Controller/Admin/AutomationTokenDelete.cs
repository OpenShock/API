using Microsoft.AspNetCore.Mvc;
using OpenShock.API.Services.Account;
using OpenShock.Common.ApiVersioning;
using Results = OpenShock.Common.Results;

namespace OpenShock.API.Controller.Admin;

public sealed partial class AdminController
{
    /// <summary>
    /// Deletes an automation token together with every account it created. Refused while any of those
    /// accounts holds a privileged role
    /// </summary>
    [HttpDelete("automationTokens/{id}")]
    [ApiVersion(1)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteAutomationToken(
        [FromRoute] Guid id,
        [FromServices] IAccountService accountService,
        CancellationToken ct)
    {
        PedanticallyEnsureAdmin();

        var result = await accountService.DeleteAutomationTokenWithAccountsAsync(CurrentUser.Id, id, ct);
        return result switch
        {
            Results.Success => Ok(),
            CannotDeletePrivilegedAccount => Problem(
                "This automation token created a privileged account; remove its privileged roles before deleting the token.",
                statusCode: StatusCodes.Status409Conflict),
            Results.NotFound => NotFound()
        };
    }
}
