using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Requests;
using OpenShock.API.Services.DeviceUpdate;
using OpenShock.API.Utils;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.API.Services;

public sealed class UserShareService(OpenShockContext db, IDeviceUpdateService updates)
{
    private sealed record Target(UserShare Share, Guid DeviceId, Guid OwnerId, bool ShockerPaused);

    // Resolve every requested share before mutating any of them.
    private async Task<Target[]?> Resolve(Guid actor, Guid recipient, IReadOnlyCollection<Guid> ids,
        bool allowSelfRemoval, CancellationToken ct)
    {
        var requested = ids.Distinct().ToArray();
        if (requested.Length == 0) return null;
        var targets = await db.UserShares
            .Where(x => requested.Contains(x.ShockerId) && x.SharedWithUserId == recipient &&
                        (x.Shocker.Device.OwnerId == actor || (allowSelfRemoval && recipient == actor)))
            .Select(x => new Target(x, x.Shocker.DeviceId, x.Shocker.Device.OwnerId, x.Shocker.IsPaused))
            .ToArrayAsync(ct);
        return targets.Length == requested.Length ? targets : null;
    }

    private async Task Save(Target[] targets, Guid recipient, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        await Task.WhenAll(targets.DistinctBy(x => x.DeviceId)
            .Select(x => updates.UserShareChanged(x.OwnerId, x.DeviceId, recipient)));
    }

    public async Task<bool> Update(Guid owner, Guid recipient, IReadOnlyCollection<Guid> ids,
        ShockerPermLimitPair settings, CancellationToken ct)
    {
        var targets = await Resolve(owner, recipient, ids, false, ct);
        if (targets is null) return false;
        foreach (var target in targets)
        {
            var share = target.Share;
            share.AllowShock = settings.Permissions.Shock;
            share.AllowVibrate = settings.Permissions.Vibrate;
            share.AllowSound = settings.Permissions.Sound;
            share.AllowLiveControl = settings.Permissions.Live;
            share.MaxIntensity = settings.Limits.Intensity;
            share.MaxDuration = settings.Limits.Duration;
        }
        await Save(targets, recipient, ct);
        return true;
    }

    public async Task<IReadOnlyDictionary<Guid, PauseReason>?> SetPaused(Guid owner, Guid recipient,
        IReadOnlyCollection<Guid> ids, bool paused, CancellationToken ct)
    {
        var targets = await Resolve(owner, recipient, ids, false, ct);
        if (targets is null) return null;
        foreach (var target in targets) target.Share.IsPaused = paused;
        await Save(targets, recipient, ct);
        return targets.ToDictionary(x => x.Share.ShockerId,
            x => UserShareUtils.GetPausedReason(paused, x.ShockerPaused));
    }

    public async Task<int> Revoke(Guid actor, Guid recipient, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var targets = await Resolve(actor, recipient, ids, true, ct);
        if (targets is null) return 0;
        db.UserShares.RemoveRange(targets.Select(x => x.Share));
        await Save(targets, recipient, ct);
        return targets.Length;
    }
}
