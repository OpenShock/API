using OpenShock.Common.Utils;

namespace OpenShock.Common.Models;

public sealed record SharePermsAndLimits
{
    public required bool Sound { get; init; }
    public required bool Vibrate { get; init; }
    public required bool Shock { get; init; }
    public required ushort? Duration { get; init; }
    public required byte? Intensity { get; init; }
    public required bool Live { get; init; }

    /// <summary>
    /// What is allowed under both: each permission must be granted by both, and the tighter cap wins.
    /// </summary>
    public static SharePermsAndLimits Intersect(SharePermsAndLimits a, SharePermsAndLimits? b) => b is null ? a : new()
    {
        Sound = a.Sound && b.Sound,
        Vibrate = a.Vibrate && b.Vibrate,
        Shock = a.Shock && b.Shock,
        Duration = ControlLimitUtils.MinCap(a.Duration, b.Duration),
        Intensity = ControlLimitUtils.MinCap(a.Intensity, b.Intensity),
        Live = a.Live && b.Live
    };
}
