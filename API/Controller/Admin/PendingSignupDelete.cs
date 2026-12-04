using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.Common.ApiVersioning;

namespace OpenShock.API.Controller.Admin;

public sealed partial class AdminController
{
    /// <summary>
    /// Deletes a signup whose address is not verified yet
    /// </summary>
    /// <remarks>
    /// Frees its username for others right away. Whoever started it can sign up again.
    /// </remarks>
    /// <response code="204">Deleted</response>
    /// <response code="404">No such pending signup</response>
    [HttpDelete("pendingSignups/{pendingSignupId}")]
    [ApiVersion(1)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeletePendingSignup([FromRoute] Guid pendingSignupId, CancellationToken cancellationToken)
    {
        PedanticallyEnsureAdmin();

        var deleted = await _db.PendingSignups.Where(p => p.Id == pendingSignupId).ExecuteDeleteAsync(cancellationToken);
        if (deleted == 0) return NotFound();

        _logger.LogInformation("Pending signup [{PendingSignupId}] deleted by [{ActorId}]", pendingSignupId, CurrentUser.Id);

        return NoContent();
    }
}
