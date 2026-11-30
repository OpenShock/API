using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Response;
using OpenShock.API.Utils;
using OpenShock.Common.Utils;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Errors;
using OpenShock.Common.Extensions;
using OpenShock.Common.Models;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Public;

public sealed partial class PublicController
{
    /// <summary>
    /// Gets information about a public share.
    /// </summary>
    /// <param name="publicShareId"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">The public share information was successfully retrieved.</response>
    /// <response code="404">The public share does not exist.</response>
    [Tags("Public Shocker Shares")]
    [HttpGet("shares/links/{publicShareId}")]
    [ApiVersion(1)]
    [ProducesResponseType<LegacyDataResponse<PublicShareResponse>>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // PublicShareNotFound
    public async Task<IActionResult> GetPublicShare([FromRoute] Guid publicShareId, CancellationToken cancellationToken)
    {
        var publicShare = await _db.PublicShares
            .Where(x => x.Id == publicShareId && x.Owner.UserDeactivation == null)
            .Select(x => new
        {
            Author = new BasicUserInfo
            {
                Id = x.Owner.Id,
                Name = x.Owner.Name,
                Image = x.Owner.GetImageUrl()
            },
            x.Id,
            x.Name,
            x.ExpiresAt,
            x.CreatedAt,
            Shockers = x.ShockerMappings.Select(y => new
            {
                DeviceId = y.Shocker.Device.Id,
                DeviceName = y.Shocker.Device.Name,
                Shocker = new PublicShareShocker
                {
                    Id = y.Shocker.Id,
                    Name = y.Shocker.Name,
                    Limits = new ShockerLimits
                    {
                        Intensity = ControlLimitUtils.MinCap(y.MaxIntensity, y.Shocker.MaxIntensity),
                        Duration = ControlLimitUtils.MinCap(y.MaxDuration, y.Shocker.MaxDuration)
                    },
                    Permissions = new ShockerPermissions
                    {
                        Vibrate = y.AllowVibrate && y.Shocker.AllowVibrate,
                        Sound = y.AllowSound && y.Shocker.AllowSound,
                        Shock = y.AllowShock && y.Shocker.AllowShock,
                        Live = y.AllowLiveControl && y.Shocker.AllowLiveControl
                    },
                    Paused = PublicShareUtils.GetPausedReason(y.IsPaused, y.Shocker.IsPaused),
                }
            })
        }).FirstOrDefaultAsync(cancellationToken);

        if (publicShare is null) return Problem(PublicShareError.PublicShareNotFound);
        
        
        var final = new PublicShareResponse
        {
            Id = publicShare.Id,
            Name = publicShare.Name,
            Author = publicShare.Author,
            CreatedOn = publicShare.CreatedAt,
            ExpiresOn = publicShare.ExpiresAt
        };
        foreach (var shocker in publicShare.Shockers)
        {
            if (final.Devices.All(x => x.Id != shocker.DeviceId))
                final.Devices.Add(new PublicShareDevice
                {
                    Id = shocker.DeviceId,
                    Name = shocker.DeviceName,
                    Shockers = []
                });

            final.Devices.Single(x => x.Id == shocker.DeviceId).Shockers.Add(shocker.Shocker);
        }

        return LegacyDataOk(final);
    }
}
