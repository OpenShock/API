using OpenShock.Internal.Common.Constants;

namespace OpenShock.Common.Utils;

/// <summary>
/// Clamps control values to a share's caps and the hard limits. A cap outside the hard limits is itself
/// brought into range first, so a bad cap narrows to the nearest valid one instead of making the clamp throw.
/// </summary>
public static class ControlLimitUtils
{
    public static byte ClampIntensity(byte intensity, byte? cap)
    {
        var max = Math.Min(cap ?? HardLimits.MaxControlIntensity, HardLimits.MaxControlIntensity);
        return Math.Clamp(intensity, HardLimits.MinControlIntensity, max);
    }

    /// <summary>
    /// The tighter of two optional caps, where null means uncapped.
    /// </summary>
    public static byte? MinCap(byte? a, byte? b) => a is null ? b : b is null ? a : Math.Min(a.Value, b.Value);

    /// <inheritdoc cref="MinCap(byte?, byte?)"/>
    public static ushort? MinCap(ushort? a, ushort? b) => a is null ? b : b is null ? a : Math.Min(a.Value, b.Value);

    public static ushort ClampDuration(ushort duration, ushort? cap)
    {
        var max = Math.Max(cap ?? HardLimits.MaxControlDuration, HardLimits.MinControlDuration);
        return Math.Clamp(duration, HardLimits.MinControlDuration, max);
    }
}
