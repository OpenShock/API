using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Requests;
using OpenShock.API.Services.DeviceUpdate;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.Errors;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Shockers;

public sealed partial class ShockerController
{
    /// <summary>
    /// Set the global permissions and limits of a shocker. They apply to every control of the shocker, including
    /// the owner's own, on top of any share or token restrictions. A null limit means uncapped. The duration limit
    /// does not apply to live control; disallow live control to bound it.
    /// </summary>
    /// <param name="shockerId"></param>
    /// <param name="body"></param>
    /// <param name="deviceUpdateService"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">Successfully set the permissions and limits</response>
    /// <response code="404">Shocker not found or does not belong to you</response>
    [HttpPut("{shockerId}/permissions")]
    [ApiVersion(1)]
    [TokenPermission(PermissionType.Shockers_Edit)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<LegacyDataResponse<ShockerPermLimitPair>>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // ShockerNotFound
    public async Task<IActionResult> SetShockerPermissions([FromRoute] Guid shockerId, [FromBody] ShockerPermLimitPair body,
        [FromServices] IDeviceUpdateService deviceUpdateService,
        CancellationToken cancellationToken)
    {
        var shocker = await _db.Shockers.FirstOrDefaultAsync(x => x.Id == shockerId && x.Device.OwnerId == CurrentUser.Id, cancellationToken);
        if (shocker is null) return Problem(ShockerError.ShockerNotFound);
        shocker.AllowShock = body.Permissions.Shock;
        shocker.AllowVibrate = body.Permissions.Vibrate;
        shocker.AllowSound = body.Permissions.Sound;
        shocker.AllowLiveControl = body.Permissions.Live;
        shocker.MaxIntensity = body.Limits.Intensity;
        shocker.MaxDuration = body.Limits.Duration;
        await _db.SaveChangesAsync(cancellationToken);

        await deviceUpdateService.UpdateDeviceForAllShared(CurrentUser.Id, shocker.DeviceId, DeviceUpdateType.ShockerUpdated);

        return LegacyDataOk(body);
    }
}
