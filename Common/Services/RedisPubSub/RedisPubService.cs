using MessagePack;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Models;
using OpenShock.Common.Redis.PubSub;
using StackExchange.Redis;

namespace OpenShock.Common.Services.RedisPubSub;

public sealed class RedisPubService : IRedisPubService
{
    private readonly ISubscriber _subscriber;
    private readonly ILogger<RedisPubService> _logger;

    public RedisPubService(IConnectionMultiplexer connectionMultiplexer, ILogger<RedisPubService> logger)
    {
        _subscriber = connectionMultiplexer.GetSubscriber();
        _logger = logger;
    }

    private Task<long> Publish<T>(RedisChannel channel, T msg) => _subscriber.PublishAsync(channel, (RedisValue)new ReadOnlyMemory<byte>(MessagePackSerializer.Serialize(msg)));
    private Task<long> PublishMessage(Guid deviceId, DeviceMessage msg) => Publish(RedisChannels.DeviceMessage(deviceId), msg);

    public Task SendDeviceUpdate(Guid deviceId)
    {
        return PublishMessage(deviceId, DeviceMessage.Create(DeviceTriggerType.DeviceInfoUpdated));
    }

    public async Task SendAuthorityChanged(AuthorityChange change)
    {
        try
        {
            await Publish(RedisChannels.AuthorityChanged, AuthorityChangedMessage.From(change));
        }
        catch (Exception e)
        {
            // The change itself is already saved and the caller can do nothing about this. The connections it
            // affects find out at their next periodic check.
            _logger.LogWarning(e, "Failed to announce a change in authority ({Kind} [{Id}]); open connections find out at their next check", change.Kind, change.Kind == AuthorityChangeKind.Session ? "session" : change.Id);
        }
    }

    public Task SendEmailOutboxPending()
    {
        // Payload-less wake-up nudge; the consumer reads the actual rows from the database.
        return _subscriber.PublishAsync(RedisChannels.EmailOutboxPending, RedisValue.EmptyString);
    }

    public Task SendDeviceOnlineStatus(Guid deviceId, bool isOnline)
    {
        return Publish(RedisChannels.DeviceStatus, DeviceStatus.Create(deviceId, DeviceBoolStateType.Online, isOnline));
    }

    public Task SendDeviceEstoppedStatus(Guid deviceId, bool isEstopped)
    {
        return Publish(RedisChannels.DeviceStatus, DeviceStatus.Create(deviceId, DeviceBoolStateType.EStopped, isEstopped));
    }

    public Task SendDeviceControl(Guid deviceId, List<ShockerControlCommand> controls)
    {
        return PublishMessage(deviceId, DeviceMessage.Create(new DeviceControlPayload { Controls = controls }));
    }

    public Task SendDeviceCaptivePortal(Guid deviceId, bool enabled)
    {
        return PublishMessage(deviceId, DeviceMessage.Create(DeviceToggleTarget.CaptivePortal, enabled));
    }

    public Task SendDeviceEmergencyStop(Guid deviceId)
    {
        return PublishMessage(deviceId, DeviceMessage.Create(DeviceTriggerType.DeviceEmergencyStop));
    }

    public Task SendDeviceOtaInstall(Guid deviceId, SemVersion version)
    {
        return PublishMessage(deviceId, DeviceMessage.Create(new DeviceOtaInstallPayload { Version = version }));
    }

    public Task SendDeviceReboot(Guid deviceId)
    {
        return PublishMessage(deviceId, DeviceMessage.Create(DeviceTriggerType.DeviceReboot));
    }
}
