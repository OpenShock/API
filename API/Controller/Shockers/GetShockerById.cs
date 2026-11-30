using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Response;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Errors;
using OpenShock.Common.Models;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Shockers;

public sealed partial class ShockerController
{
    /// <summary>
    /// Get information about a shocker.
    /// </summary>
    /// <param name="shockerId"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">The shocker information was successfully retrieved.</response>
    /// <response code="404">The shocker does not exist or you do not have access to it.</response>
    [HttpGet("{shockerId}")]
    [ApiVersion(1)]
    [ProducesResponseType<LegacyDataResponse<ShockerWithDevice>>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // ShockerNotFound
    public async Task<IActionResult> GetShockerById([FromRoute] Guid shockerId, CancellationToken cancellationToken)
    {
        var shocker = await _db.Shockers.Where(x => x.Device.OwnerId == CurrentUser.Id && x.Id == shockerId).Select(x => new ShockerWithDevice
        {
            Id = x.Id,
            Name = x.Name,
            RfId = x.RfId,
            CreatedOn = x.CreatedAt,
            Device = x.DeviceId,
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
        }).FirstOrDefaultAsync(cancellationToken);

        if (shocker is null) return Problem(ShockerError.ShockerNotFound);
        return LegacyDataOk(shocker);
    }
}
