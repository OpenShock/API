using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Utils;

namespace OpenShock.Common.Tests.Utils;

public sealed class PermissionUtilsTests
{
    private static SharePermsAndLimits Perms(bool shock, bool vibrate, bool sound, bool live) => new()
    {
        Shock = shock, Vibrate = vibrate, Sound = sound, Live = live,
        Duration = null, Intensity = null
    };

    [Test]
    public async Task NullPerms_AlwaysAllowed()
    {
        await Assert.That(PermissionUtils.IsAllowed(ControlType.Shock, false, null)).IsTrue();
        await Assert.That(PermissionUtils.IsAllowed(ControlType.Vibrate, false, null)).IsTrue();
        await Assert.That(PermissionUtils.IsAllowed(ControlType.Sound, false, null)).IsTrue();
        await Assert.That(PermissionUtils.IsAllowed(ControlType.Stop, false, null)).IsTrue();
        await Assert.That(PermissionUtils.IsAllowed(ControlType.Shock, true, null)).IsTrue();
    }

    // A denied case grants every other permission, so reading the wrong flag would let it through.
    [Test]
    [Arguments(ControlType.Shock, true, false, false, true)]
    [Arguments(ControlType.Shock, false, true, true, false)]
    [Arguments(ControlType.Vibrate, false, true, false, true)]
    [Arguments(ControlType.Vibrate, true, false, true, false)]
    [Arguments(ControlType.Sound, false, false, true, true)]
    [Arguments(ControlType.Sound, true, true, false, false)]
    [Arguments(ControlType.Stop, true, false, false, true)]     // stop needs any one of the three
    [Arguments(ControlType.Stop, false, true, false, true)]
    [Arguments(ControlType.Stop, false, false, true, true)]
    [Arguments(ControlType.Stop, false, false, false, false)]
    public async Task IsAllowed_ChecksTheMatchingPermission(ControlType type, bool shock, bool vibrate, bool sound, bool expected)
    {
        await Assert.That(PermissionUtils.IsAllowed(type, false, Perms(shock, vibrate, sound, live: true))).IsEqualTo(expected);
    }

    [Test]
    public async Task Live_Denied_WhenLivePermFalse()
    {
        var perms = Perms(true, true, true, live: false);
        await Assert.That(PermissionUtils.IsAllowed(ControlType.Shock, true, perms)).IsFalse();
        await Assert.That(PermissionUtils.IsAllowed(ControlType.Vibrate, true, perms)).IsFalse();
        await Assert.That(PermissionUtils.IsAllowed(ControlType.Sound, true, perms)).IsFalse();
    }

    [Test]
    public async Task Live_Allowed_WhenLivePermTrue()
    {
        var perms = Perms(true, true, true, live: true);
        await Assert.That(PermissionUtils.IsAllowed(ControlType.Shock, true, perms)).IsTrue();
        await Assert.That(PermissionUtils.IsAllowed(ControlType.Vibrate, true, perms)).IsTrue();
        await Assert.That(PermissionUtils.IsAllowed(ControlType.Sound, true, perms)).IsTrue();
    }

    [Test]
    public async Task UnknownControlType_ReturnsFalse()
    {
        await Assert.That(PermissionUtils.IsAllowed((ControlType)999, false, Perms(true, true, true, live: true))).IsFalse();
    }
}
