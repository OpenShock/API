using OpenShock.API.Services.DeviceUpdate;
using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.Errors;
using OpenShock.Common.Extensions;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Shares.Links;

public sealed partial class ShareLinksController
{
    /// <summary>
    /// Remove a shocker from a public share
    /// </summary>
    /// <param name="publicShareId"></param>
    /// <param name="shockerId"></param>
    /// <param name="deviceUpdateService"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">Successfully removed shocker</response>
    /// <response code="404">Public share or shocker does not exist</response>
    /// <response code="400">Shocker does not exist in public share</response>
    [HttpDelete("{publicShareId}/{shockerId}")]
    [ApiVersion(1)]
    [TokenPermission(PermissionType.Publicshares_Edit)]
    [ProducesResponseType<LegacyEmptyResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // PublicShareNotFound, ShockerNotInPublicShare
    public async Task<IActionResult> RemoveShocker([FromRoute] Guid publicShareId, [FromRoute] Guid shockerId, [FromServices] IDeviceUpdateService deviceUpdateService, CancellationToken cancellationToken)
    {
        var exists = await _db.PublicShares
            .Where(x => x.Id == publicShareId && (x.ExpiresAt == null || x.ExpiresAt > DateTime.UtcNow))
            .WhereIsUserOrPrivileged(x => x.Owner, CurrentUser)
            .AnyAsync(cancellationToken);
        if (!exists)
        {
            return Problem(PublicShareError.PublicShareNotFound);
        }

        var affected = await _db.PublicShareShockerMappings
            .Where(x => x.PublicShareId == publicShareId && x.ShockerId == shockerId)
            .ExecuteDeleteAsync(cancellationToken);
        if (affected <= 0)
        {
            return Problem(PublicShareError.ShockerNotInPublicShare);
        }

        await deviceUpdateService.UpdatePublicShare(publicShareId);

        return LegacyEmptyOk($"Successfully removed {affected} {(affected == 1 ? "shocker" : "shockers")}");
    }
}
