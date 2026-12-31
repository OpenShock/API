using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.LiveControlGateway.LifetimeManager;

/// <summary>
/// Represents the state of a single shocker within a device lifetime
/// </summary>
public sealed record ShockerConfiguration(Guid Id, Guid OwnerId, string Name, ushort RfId, ShockerModelType Model)
{
    public bool HasSameRoute(ShockerConfiguration other) =>
        Id == other.Id && OwnerId == other.OwnerId && RfId == other.RfId && Model == other.Model;
}

public sealed record ShockerState(ShockerConfiguration Configuration, ShockerRuntimeState Runtime)
{
    public static ShockerState Reconcile(ShockerConfiguration config, ShockerState? previous) =>
        new(config, previous is not null && config.HasSameRoute(previous.Configuration)
            ? previous.Runtime : new ShockerRuntimeState());
}

public sealed class ShockerRuntimeState
{
    private LiveFrame? _lastFrame;
    private long _exclusiveUntilTicks;
    public DateTimeOffset ExclusiveUntil => new(Volatile.Read(ref _exclusiveUntilTicks), TimeSpan.Zero);
    public LiveBurst? Burst { get; set; }

    public void SetFrame(LiveFrame? frame) => Volatile.Write(ref _lastFrame, frame);

    public void ApplyCommand(ControlType type, bool exclusive, ushort duration, DateTimeOffset now)
    {
        var until = exclusive && type != ControlType.Stop ? now.AddMilliseconds(duration).UtcTicks : 0;
        Volatile.Write(ref _exclusiveUntilTicks, until);
        if (type == ControlType.Stop || exclusive) SetFrame(null);
    }

    public LiveFrame? ReadFrame(Guid id, DateTimeOffset now)
    {
        var frame = Volatile.Read(ref _lastFrame);
        if (frame is null) return null;
        if (frame.ActiveUntil >= now && frame.StillAllowed(id, now)) return frame;
        // A new frame may have arrived during the check.
        Interlocked.CompareExchange(ref _lastFrame, null, frame);
        return null;
    }
}

// A tick can repeat only while the original effective access is still valid.
// A routine refresh with the same values leaves the frame intact.
public sealed record LiveFrame(ControlType Type, byte Intensity, ControlLogSender Controller,
    DateTimeOffset ActiveUntil, ConnectionHandle Authority, ShockerGrant Access, ApiTokenControlLimits? TokenLimits)
{
    public bool StillAllowed(Guid id, DateTimeOffset now)
    {
        var current = Authority.Grant;
        return current is not null && !current.IsExpired(now.UtcDateTime) &&
               current.Token is not { Paused: true } && current.Token?.Limits == TokenLimits &&
               current.Shockers.GetValueOrDefault(id) == Access;
    }
}
