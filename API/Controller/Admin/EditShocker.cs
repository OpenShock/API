using System.ComponentModel.DataAnnotations;
using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Services.DeviceUpdate;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Models;
using OpenShock.Internal.Common.Constants;

namespace OpenShock.API.Controller.Admin;

public sealed partial class AdminController
{
    /// <summary>
    /// Renames any user's shocker
    /// </summary>
    /// <response code="200">OK</response>
    /// <response code="404">Not found</response>
    /// <response code="401">Unauthorized</response>
    [HttpPatch("shockers/{shockerId}")]
    [ApiVersion(1)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RenameShocker([FromRoute] Guid shockerId, [FromBody] RenameShockerRequestBody body, [FromServices] IDeviceUpdateService updateService, CancellationToken cancellationToken)
    {
        PedanticallyEnsureAdmin();

        var shocker = await _db.Shockers.Include(x => x.Device).FirstOrDefaultAsync(x => x.Id == shockerId, cancellationToken);
        if (shocker is null) return NotFound();

        var oldName = shocker.Name;
        shocker.Name = body.Name;
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Admin {AdminId} renamed shocker {ShockerId} of user {OwnerId} from {OldName} to {NewName}", CurrentUser.Id, shocker.Id, shocker.Device.OwnerId, oldName, shocker.Name);

        // Announced on behalf of the owner, not the admin, so the owner's and shared users' clients refresh.
        await updateService.UpdateDeviceForAllShared(shocker.Device.OwnerId, shocker.DeviceId, DeviceUpdateType.ShockerUpdated);

        return Ok();
    }

    /// <summary>
    /// Deletes any user's shocker, together with its shares
    /// </summary>
    /// <response code="200">OK</response>
    /// <response code="404">Not found</response>
    /// <response code="401">Unauthorized</response>
    [HttpDelete("shockers/{shockerId}")]
    [ApiVersion(1)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteShocker([FromRoute] Guid shockerId, [FromServices] IDeviceUpdateService updateService, CancellationToken cancellationToken)
    {
        PedanticallyEnsureAdmin();

        var shocker = await _db.Shockers.Include(x => x.Device).FirstOrDefaultAsync(x => x.Id == shockerId, cancellationToken);
        if (shocker is null) return NotFound();

        var ownerId = shocker.Device.OwnerId;

        _db.Shockers.Remove(shocker);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Admin {AdminId} deleted shocker {ShockerId} ({ShockerName}) of user {OwnerId}", CurrentUser.Id, shocker.Id, shocker.Name, ownerId);

        await updateService.UpdateDeviceForAllShared(ownerId, shocker.DeviceId, DeviceUpdateType.ShockerUpdated);

        return Ok();
    }

    public sealed class RenameShockerRequestBody
    {
        [Required(AllowEmptyStrings = false)]
        [StringLength(HardLimits.ShockerNameMaxLength, MinimumLength = HardLimits.ShockerNameMinLength)]
        public required string Name { get; init; }
    }
}
