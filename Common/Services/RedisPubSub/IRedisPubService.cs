using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Models;
using OpenShock.Common.Redis.PubSub;

namespace OpenShock.Common.Services.RedisPubSub;

public interface IRedisPubService
{
    /// <summary>
    /// The hub's shockers changed. Tells the gateway holding the hub to load them again. Says nothing about who may
    /// use the hub: that is <see cref="SendAuthorityChanged"/>.
    /// </summary>
    /// <param name="deviceId"></param>
    /// <returns></returns>
    Task SendDeviceUpdate(Guid deviceId);

    /// <summary>
    /// Something an open connection's authority can depend on changed: an account was deactivated or deleted, a
    /// session deleted, an API token edited, paused or deleted, a hub, its shockers or the shares on them changed,
    /// or access to a public share changed. Notifies every instance so the affected connections look up what they
    /// may do now, and are closed if that is nothing.
    /// </summary>
    /// <remarks>
    /// Call it after the change is saved, for every change: the periodic check that would otherwise find it is
    /// rare. Never throws and needs no handling by the caller: a change that cannot be announced now is announced
    /// as soon as it can be, see <see cref="AuthorityChangeAnnouncer"/>. Once announced, it waits in the
    /// <see cref="IAuthorityChangeLog"/> for an instance that was not listening.
    /// </remarks>
    Task SendAuthorityChanged(AuthorityChange change);

    /// <summary>
    /// Notifies the email outbox consumer that one or more messages were just enqueued, so it drains
    /// them without waiting for its next safety-net poll. Best-effort: a lost notification only delays
    /// delivery until the next poll, it cannot lose the email (the row is already durably committed).
    /// </summary>
    /// <returns></returns>
    Task SendEmailOutboxPending();

    /// <summary>
    /// Used when a device comes online or changes its connection details like, gateway, firmware version, etc.
    /// </summary>
    /// <param name="deviceId"></param>
    /// <param name="isOnline"></param>
    /// <returns></returns>
    public Task SendDeviceOnlineStatus(Guid deviceId, bool isOnline);

    /// <summary>
    /// General shocker control
    /// </summary>
    /// <param name="deviceId"></param>
    /// <param name="controls"></param>
    /// <returns></returns>
    Task SendDeviceControl(Guid deviceId, List<ShockerControlCommand> controls);

    /// <summary>
    /// Toggle captive portal
    /// </summary>
    /// <param name="deviceId"></param>
    /// <param name="enabled"></param>
    /// <returns></returns>
    Task SendDeviceCaptivePortal(Guid deviceId, bool enabled);

    /// <summary>
    /// Trigger the emergency stop on the device if it's supported
    /// </summary>
    /// <param name="deviceId"></param>
    /// <returns></returns>
    Task SendDeviceEmergencyStop(Guid deviceId);

    /// <summary>
    /// Start an OTA update on the device
    /// </summary>
    /// <param name="deviceId"></param>
    /// <param name="version"></param>
    /// <returns></returns>
    Task SendDeviceOtaInstall(Guid deviceId, SemVersion version);

    /// <summary>
    /// Reboot the device if it's supported
    /// </summary>
    /// <param name="deviceId"></param>
    /// <returns></returns>
    Task SendDeviceReboot(Guid deviceId);
}
