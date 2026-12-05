using MessagePack;

namespace OpenShock.Common.Redis.PubSub;

[MessagePackObject]
public sealed class DeviceStatus
{
    [Key(0), MessagePackFormatter(typeof(DotNetOptimizedFormatterFactory))] public required Guid DeviceId { get; init; }
    [Key(1)] public required DeviceStatusPayload Payload { get; init; }

    public static DeviceStatus Create(Guid deviceId, DeviceBoolStateType stateType, bool state) => new()
    {
        DeviceId = deviceId,
        Payload = new DeviceBoolStatePayload
        {
            Type = stateType,
            State = state
        }
    };
}

[MessagePackObject]
[UnionTag<DeviceBoolStatePayload>(0)]
public closed class DeviceStatusPayload;

public enum DeviceBoolStateType : byte
{
    Online = 0,
    EStopped = 1
}

[MessagePackObject]
public sealed class DeviceBoolStatePayload : DeviceStatusPayload
{
    [Key(0)] public required DeviceBoolStateType Type { get; init; }
    [Key(1)] public required bool State { get; init; }
}
