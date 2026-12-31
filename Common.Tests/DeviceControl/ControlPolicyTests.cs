using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.DeviceControl;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.Common.Tests.DeviceControl;

public sealed class ControlPolicyTests
{
    private static readonly ShockerGrant Grant = new(false, new SharePermsAndLimits
    {
        Live = true, Shock = false, Sound = true, Vibrate = true, Duration = 600, Intensity = 40
    });

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task BothTransportsRequireAccessAndRespectPause(bool live)
    {
        ControlOutcome Check(ShockerGrant? grant, ControlType type) =>
            ControlPolicy.Evaluate(grant, null, type, 10, live ? null : (ushort)500).Outcome;

        await Assert.That(Check(null, ControlType.Stop)).IsEqualTo(ControlOutcome.NotFound);
        await Assert.That(Check(Grant with { Paused = true }, ControlType.Sound)).IsEqualTo(ControlOutcome.Paused);
        await Assert.That(Check(Grant, ControlType.Shock)).IsEqualTo(ControlOutcome.NoPermission);
        await Assert.That(Check(Grant, ControlType.Stop)).IsEqualTo(ControlOutcome.Allowed);
        var timedOnly = Grant with { PermsAndLimits = Grant.PermsAndLimits with { Live = false } };
        await Assert.That(Check(timedOnly, ControlType.Sound)).IsEqualTo(live ? ControlOutcome.NoPermission : ControlOutcome.Allowed);
    }

    [Test]
    public async Task RemapBeforeCappingForBothTransports()
    {
        var token = new ApiTokenControlLimits
        {
            IntensityMin = 20, IntensityMax = 80, IntensityMode = ControlLimitMode.Lerp,
            DurationMin = 800, DurationMax = 1000, DurationMode = ControlLimitMode.Clamp
        };
        var timed = ControlPolicy.Evaluate(Grant, token, ControlType.Sound, 60, 400);
        var live = ControlPolicy.Evaluate(Grant, token, ControlType.Sound, 60, null);
        await Assert.That(timed.Intensity).IsEqualTo((byte)40);
        await Assert.That(timed.Duration).IsEqualTo((ushort)600);
        await Assert.That(live.Intensity).IsEqualTo(timed.Intensity);
        await Assert.That(live.Duration).IsEqualTo((ushort)0);
        var scaled = ControlPolicy.Evaluate(Grant, token, ControlType.Sound, 10, null);
        await Assert.That(scaled.Intensity).IsEqualTo((byte)26);
    }
}
