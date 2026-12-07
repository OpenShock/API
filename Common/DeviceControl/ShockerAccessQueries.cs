using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.Common.DeviceControl;

public static class ShockerAccessQueries
{
    /// <summary>
    /// Filters <paramref name="shockers"/> to those <paramref name="userId"/> may control, as owner or through a
    /// share. Each result has the shocker's own permissions and limits and the share's, as two separate values.
    /// Shockers whose owner is deactivated are excluded.
    /// </summary>
    /// <remarks>
    /// This is the only definition of who may control which shocker. One-off control commands and live control both
    /// use it, so they cannot disagree. Combine the two sets of limits with
    /// <see cref="SharePermsAndLimits.Intersect"/>.
    /// </remarks>
    public static IQueryable<ControlShockerObj> ControllableBy(this IQueryable<Shocker> shockers, Guid userId) =>
        shockers
            .Where(shocker => shocker.Device.Owner.UserDeactivation == null)
            .Select(shocker => new
            {
                shocker,
                shocker.Device.OwnerId,
                Share = shocker.UserShares.FirstOrDefault(us => us.SharedWithUserId == userId)
            })
            .Where(x => x.OwnerId == userId || x.Share != null)
            .Select(x => new ControlShockerObj
            {
                ShockerId    = x.shocker.Id,
                ShockerName  = x.shocker.Name,
                ShockerRfId  = x.shocker.RfId,
                DeviceId     = x.shocker.DeviceId,
                ShockerModel = x.shocker.Model,
                OwnerId      = x.OwnerId,
                Paused       = x.shocker.IsPaused || (x.Share != null && x.Share.IsPaused),
                ShockerPermsAndLimits = new SharePermsAndLimits
                {
                    Sound = x.shocker.AllowSound,
                    Vibrate = x.shocker.AllowVibrate,
                    Shock = x.shocker.AllowShock,
                    Duration = x.shocker.MaxDuration,
                    Intensity = x.shocker.MaxIntensity,
                    Live = x.shocker.AllowLiveControl
                },
                PermsAndLimits = x.Share == null ? null : new SharePermsAndLimits
                {
                    Sound     = x.Share.AllowSound,
                    Vibrate   = x.Share.AllowVibrate,
                    Shock     = x.Share.AllowShock,
                    Duration  = x.Share.MaxDuration,
                    Intensity = x.Share.MaxIntensity,
                    Live      = x.Share.AllowLiveControl
                }
            });
}
