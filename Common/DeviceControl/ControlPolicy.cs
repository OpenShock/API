using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Utils;

namespace OpenShock.Common.DeviceControl;

public enum ControlOutcome { NotFound, Paused, NoPermission, Allowed }

public readonly record struct ControlDecision(ControlOutcome Outcome, byte Intensity = 0, ushort Duration = 0);

public static class ControlPolicy
{
    public static ShockerGrant GrantFor(ControlShockerObj target) => new(target.Paused,
        SharePermsAndLimits.Intersect(target.ShockerPermsAndLimits, target.PermsAndLimits));

    // Live frames have no requested duration. The gateway controls their lifetime.
    public static ControlDecision Evaluate(ShockerGrant? grant, ApiTokenControlLimits? token,
        ControlType type, byte intensity, ushort? duration)
    {
        if (grant is null) return new(ControlOutcome.NotFound);
        if (grant.Paused) return new(ControlOutcome.Paused);
        var limits = grant.PermsAndLimits;
        if (!PermissionUtils.IsAllowed(type, duration is null, limits)) return new(ControlOutcome.NoPermission);

        // Remap the input first so even the token's minimum cannot exceed a share cap.
        return new(ControlOutcome.Allowed,
            ControlLimitUtils.ClampIntensity(token?.ApplyIntensity(intensity) ?? intensity, limits.Intensity),
            duration is ushort ms ? ControlLimitUtils.ClampDuration(token?.ApplyDuration(ms) ?? ms, limits.Duration) : (ushort)0);
    }
}
