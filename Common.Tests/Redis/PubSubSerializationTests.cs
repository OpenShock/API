using MessagePack;
using MessagePack.Resolvers;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Redis.PubSub;

namespace OpenShock.Common.Tests.Redis;

/// <summary>
/// The API publishes these messages and the gateway consumes them, so during a rolling deploy old and new builds
/// talk to each other. The pinned bytes guard the wire format, decoding them back guards the union dispatch.
/// </summary>
public sealed class PubSubSerializationTests
{
    // Same resolver chain as OpenShockApplication sets as the default
    private static readonly MessagePackSerializerOptions Options = MessagePackSerializerOptions.Standard.WithResolver(
        CompositeResolver.Create(NativeGuidResolver.Instance, StandardResolver.Instance));

    private static T FromHex<T>(string hex) => MessagePackSerializer.Deserialize<T>(Convert.FromHexString(hex), Options);

    private static string ToHex<T>(T value) => Convert.ToHexString(MessagePackSerializer.Serialize(value, Options));

    private static readonly Guid FixedId = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef");
    private static readonly string FixedIdHex = Convert.ToHexString(FixedId.ToByteArray());

    [Test]
    public async Task DeviceMessage_Trigger_WireFormat_IsUnchanged()
    {
        // [ [unionKey 0, [Type 2]] ]
        const string hex = "9192009102";

        await Assert.That(ToHex(DeviceMessage.Create(DeviceTriggerType.DeviceReboot))).IsEqualTo(hex);

        var payload = FromHex<DeviceMessage>(hex).Payload;
        await Assert.That(payload).IsTypeOf<DeviceTriggerPayload>();
        await Assert.That(((DeviceTriggerPayload)payload).Type).IsEqualTo(DeviceTriggerType.DeviceReboot);
    }

    [Test]
    public async Task DeviceMessage_Toggle_WireFormat_IsUnchanged()
    {
        // [ [unionKey 1, [Target 0, State true]] ]
        const string hex = "9192019200C3";

        await Assert.That(ToHex(DeviceMessage.Create(DeviceToggleTarget.CaptivePortal, true))).IsEqualTo(hex);

        var payload = FromHex<DeviceMessage>(hex).Payload;
        await Assert.That(payload).IsTypeOf<DeviceTogglePayload>();
        var toggle = (DeviceTogglePayload)payload;
        await Assert.That(toggle.Target).IsEqualTo(DeviceToggleTarget.CaptivePortal);
        await Assert.That(toggle.State).IsTrue();
    }

    [Test]
    public async Task DeviceMessage_Control_WireFormat_IsUnchanged()
    {
        var command = new ShockerControlCommand
        {
            ShockerId = FixedId,
            RfId = 1234,
            Intensity = 50,
            Duration = 1000,
            Type = ControlType.Vibrate,
            Model = ShockerModelType.Petrainer998DR,
            Exclusive = true
        };
        // [ [unionKey 2, [ [ [bin8(16) ShockerId, RfId 1234, Intensity 50, Duration 1000, Type 2, Model 2, Exclusive true] ] ]] ]
        var hex = $"919202919197C410{FixedIdHex}CD04D232CD03E80202C3";

        await Assert.That(ToHex(DeviceMessage.Create(new DeviceControlPayload { Controls = [command] }))).IsEqualTo(hex);

        var payload = FromHex<DeviceMessage>(hex).Payload;
        await Assert.That(payload).IsTypeOf<DeviceControlPayload>();
        var controls = ((DeviceControlPayload)payload).Controls;
        await Assert.That(controls).Count().IsEqualTo(1);
        await Assert.That(controls[0].ShockerId).IsEqualTo(command.ShockerId);
        await Assert.That(controls[0].RfId).IsEqualTo(command.RfId);
        await Assert.That(controls[0].Intensity).IsEqualTo(command.Intensity);
        await Assert.That(controls[0].Duration).IsEqualTo(command.Duration);
        await Assert.That(controls[0].Type).IsEqualTo(command.Type);
        await Assert.That(controls[0].Model).IsEqualTo(command.Model);
        await Assert.That(controls[0].Exclusive).IsTrue();
    }

    [Test]
    public async Task DeviceMessage_OtaInstall_WireFormat_IsUnchanged()
    {
        var version = SemVersion.Parse("1.4.2-beta.1");
        // [ [unionKey 3, [ [Major 1, Minor 4, Patch 2, Prerelease "beta.1", Build nil] ]] ]
        const string hex = "9192039195010402A6626574612E31C0";

        await Assert.That(ToHex(DeviceMessage.Create(new DeviceOtaInstallPayload { Version = version }))).IsEqualTo(hex);

        var payload = FromHex<DeviceMessage>(hex).Payload;
        await Assert.That(payload).IsTypeOf<DeviceOtaInstallPayload>();
        await Assert.That(((DeviceOtaInstallPayload)payload).Version).IsEqualTo(version);
    }

    [Test]
    public async Task DeviceStatus_WireFormat_IsUnchanged()
    {
        // [ bin8(16) deviceId, [unionKey 0, [Type 1, State true]] ]
        var hex = $"92C410{FixedIdHex}92009201C3";

        await Assert.That(ToHex(DeviceStatus.Create(FixedId, DeviceBoolStateType.EStopped, true))).IsEqualTo(hex);

        var status = FromHex<DeviceStatus>(hex);
        await Assert.That(status.DeviceId).IsEqualTo(FixedId);
        await Assert.That(status.Payload).IsTypeOf<DeviceBoolStatePayload>();
        var state = (DeviceBoolStatePayload)status.Payload;
        await Assert.That(state.Type).IsEqualTo(DeviceBoolStateType.EStopped);
        await Assert.That(state.State).IsTrue();
    }
}
