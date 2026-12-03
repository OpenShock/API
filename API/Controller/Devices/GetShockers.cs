using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Response;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Errors;
using OpenShock.Common.Models;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Devices;

public sealed partial class DevicesController
{
    /// <summary>
    /// Get all shockers for a device
    /// </summary>
    /// <param name="deviceId">The device id</param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">All shockers for the device</response>
    /// <response code="404">Device does not exists or you do not have access to it.</response>
    [HttpGet("{deviceId}/shockers")]
    [ApiVersion(1)]
    [ProducesResponseType<LegacyDataResponse<ShockerResponse[]>>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // DeviceNotFound
    public async Task<IActionResult> GetShockers([FromRoute] Guid deviceId, CancellationToken cancellationToken)
    {
        var deviceExists = await _db.Devices.AnyAsync(x => x.OwnerId == CurrentUser.Id && x.Id == deviceId, cancellationToken);
        if (!deviceExists) return Problem(HubError.HubNotFound);
        
        var shockers = _db.Shockers
            .Where(x => x.DeviceId == deviceId)
            .Select(x => new ShockerResponse
            {
                Id = x.Id,
                Name = x.Name,
                RfId = x.RfId,
                CreatedOn = x.CreatedAt,
                Model = x.Model,
                IsPaused = x.IsPaused,
                Permissions = new ShockerPermissions
                {
                    Vibrate = x.AllowVibrate,
                    Sound = x.AllowSound,
                    Shock = x.AllowShock,
                    Live = x.AllowLiveControl
                },
                Limits = new ShockerLimits
                {
                    Intensity = x.MaxIntensity,
                    Duration = x.MaxDuration
                }
            })
            .AsAsyncEnumerable();

        return LegacyDataOk(shockers);
    }
}
