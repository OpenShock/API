using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.Common.Tests.ConnectionAuthority;

public sealed class TokenGrantTests
{
    private static ApiTokenControlLimits Limits(byte intensityMax = 100, ushort durationMax = 30_000, ControlLimitMode mode = ControlLimitMode.Clamp) => new()
    {
        IntensityMin = 0,
        IntensityMax = intensityMax,
        IntensityMode = mode,
        DurationMin = 300,
        DurationMax = durationMax,
        DurationMode = mode
    };

    private static TokenGrant Token(bool paused = false, PermissionType[]? permissions = null, ApiTokenControlLimits? limits = null) => new()
    {
        Paused = paused,
        Permissions = permissions ?? [PermissionType.Shockers_Use],
        Limits = limits ?? Limits()
    };

    [Test]
    public async Task GrantsTheSameAs_SameValuesInSeparateInstances_IsTrue()
    {
        await Assert.That(Token().GrantsTheSameAs(Token())).IsTrue();
    }

    [Test]
    public async Task GrantsTheSameAs_DifferentPauseState_IsFalse()
    {
        await Assert.That(Token().GrantsTheSameAs(Token(paused: true))).IsFalse();
    }

    [Test]
    public async Task GrantsTheSameAs_DifferentPermissions_IsFalse()
    {
        await Assert.That(Token().GrantsTheSameAs(Token(permissions: [PermissionType.Shockers_Use, PermissionType.Shockers_Edit]))).IsFalse();
    }

    [Test]
    public async Task GrantsTheSameAs_DifferentLimits_IsFalse()
    {
        await Assert.That(Token().GrantsTheSameAs(Token(limits: Limits(intensityMax: 50)))).IsFalse();
        await Assert.That(Token().GrantsTheSameAs(Token(limits: Limits(durationMax: 1_000)))).IsFalse();
        await Assert.That(Token().GrantsTheSameAs(Token(limits: Limits(mode: ControlLimitMode.Lerp)))).IsFalse();
    }

    [Test]
    public async Task ControlLimits_Equality_ComparesEveryField()
    {
        await Assert.That(Limits() == Limits()).IsTrue();
        await Assert.That(Limits().Equals((object)Limits())).IsTrue();
        await Assert.That(Limits().GetHashCode()).IsEqualTo(Limits().GetHashCode());
        await Assert.That(Limits() != Limits(intensityMax: 50)).IsTrue();
    }
}
