using System.ComponentModel.DataAnnotations;
using OpenShock.Common.OpenShockDb;
using OpenShock.Internal.Common.Constants;

namespace OpenShock.Common.Models.WebSocket.User;

/// <summary>
/// A shocker that is being live controlled right now.
/// </summary>
public sealed class LiveControlActivity
{
    public required BasicShockerInfo Shocker { get; init; }

    public required ControlType Type { get; init; }

    [Range(HardLimits.MinControlIntensity, HardLimits.MaxControlIntensity)]
    public required byte Intensity { get; init; }

    /// <summary>
    /// When the burst started. Equals <see cref="ControlLog.ExecutedAt"/> of the log sent once it ends.
    /// </summary>
    public required DateTime StartedAt { get; init; }
}
