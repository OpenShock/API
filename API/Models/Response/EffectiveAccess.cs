using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.API.Models.Response;

// Owner-facing editors show the original settings. Recipient views show the intersection.
internal sealed record EffectiveAccess(ShockerPermissions Permissions, ShockerLimits Limits)
{
    public static EffectiveAccess From(Shocker shocker, SafetySettings share)
    {
        var effective = SharePermsAndLimits.Intersect(new SharePermsAndLimits
        {
            Shock = shocker.AllowShock, Vibrate = shocker.AllowVibrate, Sound = shocker.AllowSound,
            Live = shocker.AllowLiveControl, Duration = shocker.MaxDuration, Intensity = shocker.MaxIntensity
        }, new SharePermsAndLimits
        {
            Shock = share.AllowShock, Vibrate = share.AllowVibrate, Sound = share.AllowSound,
            Live = share.AllowLiveControl, Duration = share.MaxDuration, Intensity = share.MaxIntensity
        });
        return new(new ShockerPermissions
        {
            Shock = effective.Shock, Sound = effective.Sound, Vibrate = effective.Vibrate, Live = effective.Live
        }, new ShockerLimits { Duration = effective.Duration, Intensity = effective.Intensity });
    }
}
