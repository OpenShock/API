using System.ComponentModel.DataAnnotations;
using OpenShock.Internal.Common.Constants;

namespace OpenShock.API.Models.Response;

public sealed class ShockerLimits
{
    [Range(HardLimits.MinControlIntensity, HardLimits.MaxControlIntensity)]
    public required byte? Intensity { get; init; }

    /// <summary>
    /// Maximum duration in milliseconds. Does not apply to live control, which has no fixed duration.
    /// </summary>
    [Range(HardLimits.MinControlDuration, HardLimits.MaxControlDuration)]
    public required ushort? Duration { get; init; }
}
