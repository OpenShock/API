using OpenShock.Common.Models;
using OpenShock.Common.Models.WebSocket.User;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.LiveControlGateway.LifetimeManager;

/// <summary>
/// A continuous run of live control with the same type and controller, logged as one <see cref="ShockerControlLog"/>.
/// </summary>
public sealed class LiveBurst
{
    /// <summary>
    /// Bursts shorter than this are only logged, so quick taps don't cause extra messages
    /// </summary>
    private static readonly TimeSpan AnnounceAfter = TimeSpan.FromMilliseconds(250);

    private static readonly TimeSpan AnnounceInterval = TimeSpan.FromSeconds(1);

    private readonly Guid _id = Guid.CreateVersion7();
    private readonly DateTime _startedAt;
    private long _durationMs;
    private long _intensityMs;
    private byte _maxIntensity;
    private byte _lastIntensity;
    private DateTime? _announcedAt;

    public LiveBurst(ControlType type, ControlLogSender controller, DateTime startedAt)
    {
        Type = type;
        Controller = controller;
        _startedAt = startedAt;
    }

    public ControlType Type { get; }

    public ControlLogSender Controller { get; }

    public void AddTick(byte intensity, long tickMs)
    {
        _durationMs += tickMs;
        _intensityMs += intensity * tickMs;
        _maxIntensity = Math.Max(_maxIntensity, intensity);
        _lastIntensity = intensity;
    }

    private bool IsAnnounceable(DateTime now) => Type != ControlType.Stop && now - _startedAt >= AnnounceAfter;

    private bool IsAnnounceDue(DateTime now) => _announcedAt is null || now - _announcedAt >= AnnounceInterval;

    /// <summary>
    /// Takes the running bursts the owner should be told about now, grouped by who controls them. As soon as one
    /// burst of a controller is due all of theirs are included, which keeps it at one message per interval.
    /// </summary>
    public static List<(ControlLogSender Controller, List<LiveControlActivity> Shockers)> TakeDueAnnouncements(
        IEnumerable<ShockerState> shockers, DateTime now)
    {
        List<(ControlLogSender, List<LiveControlActivity>)> announcements = [];

        // Each burst is read once, removing a shocker can end it while this runs
        var byController = shockers
            .Select(x => (Shocker: x.Configuration, x.Runtime.Burst))
            .Where(x => x.Burst?.IsAnnounceable(now) == true)
            .Select(x => (x.Shocker, Burst: x.Burst!))
            .GroupBy(x => x.Burst.Controller.Id);

        foreach (var group in byController)
        {
            if (!group.Any(x => x.Burst.IsAnnounceDue(now))) continue;

            List<LiveControlActivity> activities = [];
            foreach (var (shocker, burst) in group)
            {
                burst._announcedAt = now;
                activities.Add(new LiveControlActivity
                {
                    Shocker = new BasicShockerInfo { Id = shocker.Id, Name = shocker.Name },
                    Type = burst.Type,
                    Intensity = burst._lastIntensity,
                    StartedAt = burst._startedAt
                });
            }

            announcements.Add((group.First().Burst.Controller, activities));
        }

        return announcements;
    }

    public ShockerControlLog ToLog(ShockerConfiguration shocker) => new()
    {
        Id = _id,
        OwnerUserId = shocker.OwnerId,
        ShockerId = shocker.Id,
        ControlledByUserId = Controller.Id,
        Intensity = (byte)Math.Round((double)_intensityMs / _durationMs),
        MaxIntensity = _maxIntensity,
        Duration = (uint)_durationMs,
        Type = Type,
        CustomName = null,
        LiveControl = true,
        CreatedAt = _startedAt
    };

    public static ControlLog ToHubLog(ShockerConfiguration shocker, ShockerControlLog log) => new()
    {
        Shocker = new BasicShockerInfo { Id = shocker.Id, Name = shocker.Name },
        Type = log.Type,
        Intensity = log.Intensity,
        Duration = log.Duration,
        ExecutedAt = log.CreatedAt,
        LiveControl = true
    };
}
