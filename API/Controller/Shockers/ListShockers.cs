using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Response;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Models;

namespace OpenShock.API.Controller.Shockers;

public sealed partial class ShockerController
{
    /// <summary>
    /// List all shockers belonging to the authenticated user.
    /// </summary>
    /// <response code="200">The shockers were successfully retrieved.</response>
    [HttpGet("own")]
    [ApiVersion(1)]
    [ProducesResponseType<LegacyDataResponse<DeviceWithShockersResponse[]>>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    public IActionResult ListShockers()
    {
        var shockers = _db.Devices
            .Where(x => x.OwnerId == CurrentUser.Id)
            .OrderBy(x => x.CreatedAt).Select(x => new DeviceWithShockersResponse
            {
                Id = x.Id,
                Name = x.Name,
                CreatedOn = x.CreatedAt,
                Shockers = x.Shockers
                    .OrderBy(y => y.CreatedAt)
                    .Select(y => new ShockerResponse
                    {
                        Id = y.Id,
                        Name = y.Name,
                        RfId = y.RfId,
                        CreatedOn = y.CreatedAt,
                        Model = y.Model,
                        IsPaused = y.IsPaused,
                        Permissions = new ShockerPermissions
                        {
                            Vibrate = y.AllowVibrate,
                            Sound = y.AllowSound,
                            Shock = y.AllowShock,
                            Live = y.AllowLiveControl
                        },
                        Limits = new ShockerLimits
                        {
                            Intensity = y.MaxIntensity,
                            Duration = y.MaxDuration
                        }
                    })
                    .ToArray()
            })
            .AsAsyncEnumerable();

        return LegacyDataOk(shockers);
    }
}
