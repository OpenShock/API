using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.Common.DeviceControl;

public static class ShockerAccessQueries
{
    /// <summary>
    /// The shockers among <paramref name="shockers"/> that <paramref name="userId"/> may control, as their owner
    /// or through a share, with the shocker's own settings and the share's side by side. Shockers of a deactivated
    /// owner are left out.
    /// </summary>
    /// <remarks>
    /// The single definition of who may control what, shared by one-off control commands and live control so the
    /// two cannot drift apart. Combine the two sets of limits with <see cref="SharePermsAndLimits.Intersect"/>.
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
