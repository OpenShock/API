using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.Common.ApiVersioning;

namespace OpenShock.API.Controller.Admin;

public sealed partial class AdminController
{
    /// <summary>
    /// Dismisses a flag once it has been looked at. Nothing happens to the account: it is flagged anew
    /// should it pass the threshold again.
    /// </summary>
    [HttpDelete("rateLimitFlags/{id}")]
    [ApiVersion(1)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DismissRateLimitFlag([FromRoute] Guid id, CancellationToken cancellationToken)
    {
        PedanticallyEnsureAdmin();

        var nDeleted = await _db.UserRateLimitFlags.Where(flag => flag.Id == id).ExecuteDeleteAsync(cancellationToken);

        return nDeleted == 0 ? NotFound() : Ok();
    }
}
