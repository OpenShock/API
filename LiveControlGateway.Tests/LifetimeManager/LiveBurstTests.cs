using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.LiveControlGateway.LifetimeManager;

namespace OpenShock.LiveControlGateway.Tests.LifetimeManager;

public class LiveBurstTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ControlLogSender Alex = Sender("Alex");
    private static readonly ControlLogSender Sam = Sender("Sam");

    private static ControlLogSender Sender(string name) => new()
    {
        Id = Guid.CreateVersion7(),
        Name = name,
        Image = new Uri("https://example.com/avatar.png"),
        CustomName = null,
        ConnectionId = "connection",
        AdditionalItems = []
    };

    private static ShockerState Shocker(ControlLogSender? controller, ControlType type = ControlType.Vibrate, DateTime? startedAt = null)
    {
        var state = new ShockerState(
            new ShockerConfiguration(Guid.CreateVersion7(), Guid.CreateVersion7(), "Shocker", 1, ShockerModelType.CaiXianlin),
            new ShockerRuntimeState());
        if (controller is not null)
        {
            state.Runtime.Burst = new LiveBurst(type, controller, startedAt ?? Start);
            state.Runtime.Burst.AddTick(20, 100);
        }
        return state;
    }

    private static DateTime At(int ms) => Start.AddMilliseconds(ms);

    [Test]
    public async Task ShortBurst_IsNotAnnounced()
    {
        await Assert.That(LiveBurst.TakeDueAnnouncements([Shocker(Alex), Shocker(null)], At(200))).IsEmpty();
    }

    [Test]
    public async Task StopBurst_IsNotAnnounced()
    {
        await Assert.That(LiveBurst.TakeDueAnnouncements([Shocker(Alex, ControlType.Stop)], At(5000))).IsEmpty();
    }

    [Test]
    public async Task RunningBurst_IsAnnouncedOncePerSecond_WithLatestIntensity()
    {
        var shocker = Shocker(Alex);

        await Assert.That(LiveBurst.TakeDueAnnouncements([shocker], At(300))).Count().IsEqualTo(1);
        await Assert.That(LiveBurst.TakeDueAnnouncements([shocker], At(1200))).IsEmpty();

        shocker.Runtime.Burst!.AddTick(70, 100);
        var due = LiveBurst.TakeDueAnnouncements([shocker], At(1300));

        await Assert.That(due).Count().IsEqualTo(1);
        await Assert.That(due[0].Shockers[0].Intensity).IsEqualTo((byte)70);
        // Clients match the end of a burst by this
        await Assert.That(due[0].Shockers[0].StartedAt).IsEqualTo(shocker.Runtime.Burst.ToLog(shocker.Configuration).CreatedAt);
    }

    [Test]
    public async Task ShockersOfOneController_ShareAMessage()
    {
        var first = Shocker(Alex);
        var second = Shocker(Alex, startedAt: At(500));

        LiveBurst.TakeDueAnnouncements([first, second], At(300));
        await Assert.That(LiveBurst.TakeDueAnnouncements([first, second], At(800))[0].Shockers).Count().IsEqualTo(2);
        await Assert.That(LiveBurst.TakeDueAnnouncements([first, second], At(1700))).IsEmpty();
        await Assert.That(LiveBurst.TakeDueAnnouncements([first, second], At(1800))).Count().IsEqualTo(1);
    }

    [Test]
    public async Task Controllers_GetSeparateMessages()
    {
        var due = LiveBurst.TakeDueAnnouncements([Shocker(Alex), Shocker(Sam)], At(300));

        await Assert.That(due.Select(x => x.Controller.Name)).IsEquivalentTo(["Alex", "Sam"]);
    }
}
