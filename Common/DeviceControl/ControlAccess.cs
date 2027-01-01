using Microsoft.EntityFrameworkCore;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Services;

namespace OpenShock.Common.DeviceControl;

internal static class ControlAccess
{
    public static Task<Dictionary<Guid, ControlShockerObj>> ResolveAsync(OpenShockContext db, ControlActor actor,
        Guid[] ids, CancellationToken ct)
    {
        var query = actor.PublicShareId is Guid shareId
            ? PublicShare(db, ids, shareId)
            : db.Shockers.AsNoTracking().Where(x => ids.Contains(x.Id)).ControllableBy(actor.UserId!.Value);
        return query.ToDictionaryAsync(x => x.ShockerId, ct);
    }

    private static IQueryable<ControlShockerObj> PublicShare(OpenShockContext db, Guid[] ids, Guid publicShareId) =>
        db.PublicShareShockerMappings
            .AsNoTracking()
            .Where(x => ids.Contains(x.ShockerId) && x.PublicShareId == publicShareId &&
                        (x.PublicShare.ExpiresAt > DateTime.UtcNow || x.PublicShare.ExpiresAt == null) &&
                        x.PublicShare.Owner.UserDeactivation == null)
            .Select(x => new ControlShockerObj
            {
                ShockerId = x.Shocker.Id,
                ShockerName = x.Shocker.Name,
                ShockerRfId = x.Shocker.RfId,
                DeviceId = x.Shocker.DeviceId,
                ShockerModel = x.Shocker.Model,
                OwnerId = x.Shocker.Device.OwnerId,
                Paused = x.Shocker.IsPaused || x.IsPaused,
                ShockerPermsAndLimits = new SharePermsAndLimits
                {
                    Sound = x.Shocker.AllowSound,
                    Vibrate = x.Shocker.AllowVibrate,
                    Shock = x.Shocker.AllowShock,
                    Duration = x.Shocker.MaxDuration,
                    Intensity = x.Shocker.MaxIntensity,
                    Live = x.Shocker.AllowLiveControl
                },
                PermsAndLimits = new SharePermsAndLimits
                {
                    Sound = x.AllowSound,
                    Vibrate = x.AllowVibrate,
                    Shock = x.AllowShock,
                    Duration = x.MaxDuration,
                    Intensity = x.MaxIntensity,
                    Live = x.AllowLiveControl
                }
            });
}
