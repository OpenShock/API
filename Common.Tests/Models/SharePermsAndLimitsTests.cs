using OpenShock.Common.Models;

namespace OpenShock.Common.Tests.Models;

public sealed class SharePermsAndLimitsTests
{
    private static SharePermsAndLimits Perms(bool shock, bool vibrate, bool sound, bool live, byte? intensity, ushort? duration) => new()
    {
        Shock = shock,
        Vibrate = vibrate,
        Sound = sound,
        Live = live,
        Intensity = intensity,
        Duration = duration
    };

    [Test]
    public async Task Intersect_NullShare_ReturnsShocker()
    {
        var shocker = Perms(true, false, true, false, 40, null);
        await Assert.That(SharePermsAndLimits.Intersect(shocker, null)).IsSameReferenceAs(shocker);
    }

    [Test]
    public async Task Intersect_RequiresBothAndTakesTighterCap()
    {
        var result = SharePermsAndLimits.Intersect(
            Perms(true, false, true, true, 40, null),
            Perms(false, true, true, true, 60, 1000));

        await Assert.That(result.Shock).IsFalse();
        await Assert.That(result.Vibrate).IsFalse();
        await Assert.That(result.Sound).IsTrue();
        await Assert.That(result.Live).IsTrue();
        await Assert.That(result.Intensity).IsEqualTo((byte?)40);
        await Assert.That(result.Duration).IsEqualTo((ushort?)1000);
    }
}
