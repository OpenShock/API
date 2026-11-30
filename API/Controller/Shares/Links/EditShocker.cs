using OpenShock.API.Services.DeviceUpdate;
using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Requests;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.Errors;
using OpenShock.Common.OpenShockDb;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Shares.Links;

public sealed partial class ShareLinksController
{
    /// <summary>
    /// Edit a shocker in a public share
    /// </summary>
    /// <param name="publicShareId"></param>
    /// <param name="shockerId"></param>
    /// <param name="body"></param>
    /// <param name="deviceUpdateService"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">Successfully updated shocker</response>
    /// <response code="404">Public share or shocker does not exist</response>
    /// <response code="400">Shocker does not exist in public share</response>
    [HttpPatch("{publicShareId}/{shockerId}")]
    [ApiVersion(1)]
    [TokenPermission(PermissionType.Publicshares_Edit)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<string>(StatusCodes.Status200OK, MediaTypeNames.Text.Plain)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // PublicShareNotFound, ShockerNotInPublicShare
    public async Task<IActionResult> EditShocker([FromRoute] Guid publicShareId, [FromRoute] Guid shockerId, [FromBody] PublicShareEditShocker body, [FromServices] IDeviceUpdateService deviceUpdateService, CancellationToken cancellationToken)
    {
        var exists = await _db.PublicShares.AnyAsync(x => x.OwnerId == CurrentUser.Id && x.Id == publicShareId && (x.ExpiresAt == null || x.ExpiresAt > DateTime.UtcNow), cancellationToken);
        if (!exists) return Problem(PublicShareError.PublicShareNotFound);

        var shocker =
            await _db.PublicShareShockerMappings.FirstOrDefaultAsync(x =>
                x.PublicShareId == publicShareId && x.ShockerId == shockerId, cancellationToken);
        if (shocker is null) return Problem(PublicShareError.ShockerNotInPublicShare);

        shocker.AllowShock = body.Permissions.Shock;
        shocker.AllowVibrate = body.Permissions.Vibrate;
        shocker.AllowSound = body.Permissions.Sound;
        shocker.AllowLiveControl = body.Permissions.Live;
        shocker.MaxIntensity = body.Limits.Intensity;
        shocker.MaxDuration = body.Limits.Duration;
        shocker.Cooldown = body.Cooldown;

        await _db.SaveChangesAsync(cancellationToken);
        await deviceUpdateService.UpdatePublicShare(publicShareId);
        return LegacyEmptyOk("Successfully updated shocker");
    }
}
