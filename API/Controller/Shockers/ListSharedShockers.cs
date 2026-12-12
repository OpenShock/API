using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Response;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Models;
using OpenShock.Common.Utils;

namespace OpenShock.API.Controller.Shockers;

file sealed record OwnerGroupKey(Guid OwnerId, string OwnerName, string OwnerEmail, Guid? OwnerAvatarId, bool OwnerUseGravatar)
{
    public override int GetHashCode() => OwnerId.GetHashCode();
}

file sealed record DeviceGroupKey(Guid DeviceId, string DeviceName)
{
    public override int GetHashCode() => DeviceId.GetHashCode();
}

public sealed partial class ShockerController
{
    /// <summary>
    /// List all shockers shared with the authenticated user.
    /// </summary>
    /// <response code="200">The shockers were successfully retrieved.</response>
    [HttpGet("shared")]
    [ApiVersion(1)]
    [ProducesResponseType<LegacyDataResponse<OwnerShockerResponse[]>>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    public async Task<IActionResult> ListSharedShockers(CancellationToken cancellationToken)
    {
        var sharedShockersData = await _db.UserShares
            .AsNoTracking()
            .Where(x => x.SharedWithUserId == CurrentUser.Id)
            .Select(x => new
            {
                OwnerId = x.Shocker.Device.Owner.Id,
                OwnerName = x.Shocker.Device.Owner.Name,
                OwnerEmail = x.Shocker.Device.Owner.Email,
                OwnerAvatarId = x.Shocker.Device.Owner.AvatarId,
                OwnerUseGravatar = x.Shocker.Device.Owner.UseGravatar,
                DeviceId = x.Shocker.Device.Id,
                DeviceName = x.Shocker.Device.Name,
                Shocker = new OwnerShockerResponse.SharedDevice.SharedShocker
                {
                    Id = x.Shocker.Id,
                    Name = x.Shocker.Name,
                    IsPaused = x.Shocker.IsPaused || x.IsPaused,
                    Permissions = new ShockerPermissions
                    {
                        Vibrate = x.AllowVibrate && x.Shocker.AllowVibrate,
                        Sound = x.AllowSound && x.Shocker.AllowSound,
                        Shock = x.AllowShock && x.Shocker.AllowShock,
                        Live = x.AllowLiveControl && x.Shocker.AllowLiveControl
                    },
                    Limits = new ShockerLimits
                    {
                        Intensity = ControlLimitUtils.MinCap(x.MaxIntensity, x.Shocker.MaxIntensity),
                        Duration = ControlLimitUtils.MinCap(x.MaxDuration, x.Shocker.MaxDuration)
                    }
                }
            })
            .ToArrayAsync(cancellationToken);

        var sharesResponse = sharedShockersData
            .GroupBy(x => new OwnerGroupKey(x.OwnerId, x.OwnerName, x.OwnerEmail, x.OwnerAvatarId, x.OwnerUseGravatar))
            .Select(ownerGroup => new OwnerShockerResponse
            {
                Id = ownerGroup.Key.OwnerId,
                Name = ownerGroup.Key.OwnerName,
                Image = UserImageUrls.GetUserImageUrl(ownerGroup.Key.OwnerId, ownerGroup.Key.OwnerEmail, ownerGroup.Key.OwnerAvatarId, ownerGroup.Key.OwnerUseGravatar),
                Devices = ownerGroup
                    .GroupBy(x => new DeviceGroupKey(x.DeviceId, x.DeviceName))
                    .Select(deviceGroup => new OwnerShockerResponse.SharedDevice
                    {
                        Id = deviceGroup.Key.DeviceId,
                        Name = deviceGroup.Key.DeviceName,
                        Shockers = deviceGroup
                            .Select(x => x.Shocker)
                            .ToArray(),
                    })
                    .ToArray()
            });

        return LegacyDataOk(sharesResponse);
    }
}
