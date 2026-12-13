using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Requests;
using OpenShock.API.Services.DeviceUpdate;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Models;
using OpenShock.Common.Services.Device;

namespace OpenShock.API.Controller.Admin;

public sealed partial class AdminController
{
    /// <summary>
    /// Renames any user's hub
    /// </summary>
    /// <response code="200">OK</response>
    /// <response code="404">Not found</response>
    /// <response code="401">Unauthorized</response>
    [HttpPatch("hubs/{hubId}")]
    [ApiVersion(1)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RenameHub([FromRoute] Guid hubId, [FromBody] HubEditRequest body, [FromServices] IDeviceUpdateService updateService, CancellationToken cancellationToken)
    {
        PedanticallyEnsureAdmin();

        var hub = await _db.Devices.FirstOrDefaultAsync(x => x.Id == hubId, cancellationToken);
        if (hub is null) return NotFound();

        var oldName = hub.Name;
        hub.Name = body.Name;
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Admin {AdminId} renamed hub {HubId} of user {OwnerId} from {OldName} to {NewName}", CurrentUser.Id, hub.Id, hub.OwnerId, oldName, hub.Name);

        // Announced on behalf of the owner, not the admin, so the owner's and shared users' clients refresh.
        await updateService.UpdateDeviceForAllShared(hub.OwnerId, hub.Id, DeviceUpdateType.Updated);

        return Ok();
    }

    /// <summary>
    /// Deletes any user's hub, together with its shockers and their shares
    /// </summary>
    /// <response code="200">OK</response>
    /// <response code="404">Not found</response>
    /// <response code="401">Unauthorized</response>
    [HttpDelete("hubs/{hubId}")]
    [ApiVersion(1)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteHub([FromRoute] Guid hubId, [FromServices] IDeviceUpdateService updateService, CancellationToken cancellationToken)
    {
        PedanticallyEnsureAdmin();

        var hub = await _db.Devices.FirstOrDefaultAsync(x => x.Id == hubId, cancellationToken);
        if (hub is null) return NotFound();

        _db.Devices.Remove(hub);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Admin {AdminId} deleted hub {HubId} ({HubName}) of user {OwnerId}", CurrentUser.Id, hub.Id, hub.Name, hub.OwnerId);

        // Also what makes the gateway drop the hub's connection if it is online.
        await updateService.UpdateDeviceForAllShared(hub.OwnerId, hub.Id, DeviceUpdateType.Deleted);

        return Ok();
    }

    /// <summary>
    /// Rotates the token of any user's hub. A hub still connected with the old token is disconnected
    /// </summary>
    /// <remarks>
    /// The new token is not returned: the owner sees it on their hub and has to set the hub up with it again.
    /// </remarks>
    /// <response code="200">OK</response>
    /// <response code="404">Not found</response>
    /// <response code="401">Unauthorized</response>
    [HttpPut("hubs/{hubId}/token")]
    [ApiVersion(1)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RotateHubToken([FromRoute] Guid hubId, [FromServices] IDeviceService deviceService, CancellationToken cancellationToken)
    {
        PedanticallyEnsureAdmin();

        // The service only rotates a hub for its owner, so the owner is looked up first.
        var owner = await _db.Devices.Where(x => x.Id == hubId).Select(x => new { x.OwnerId }).FirstOrDefaultAsync(cancellationToken);
        if (owner is null) return NotFound();

        var token = await deviceService.RegenerateTokenAsync(owner.OwnerId, hubId, cancellationToken);
        if (token is null) return NotFound();

        _logger.LogInformation("Admin {AdminId} rotated the token of hub {HubId}", CurrentUser.Id, hubId);

        return Ok();
    }
}
