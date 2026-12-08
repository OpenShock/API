using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Models;
using OpenShock.Common.Redis.PubSub;

namespace OpenShock.Common.Services.RedisPubSub;

public interface IRedisPubService
{
    /// <summary>
    /// Tells the gateway that holds the hub to reload the hub's shockers. This does not affect who may use the hub;
    /// for that, call <see cref="SendAuthorityChanged"/>.
    /// </summary>
    /// <param name="deviceId"></param>
    /// <returns></returns>
    Task SendDeviceUpdate(Guid deviceId);

    /// <summary>
    /// Announces that something open connections depend on has changed, so every instance checks the affected
    /// connections and closes those that lost access. Call it when an account is deactivated or deleted, a session
    /// is deleted, an API token is edited, paused or deleted, a hub, its shockers or their shares change, or a
    /// public share is edited, deleted or given a new password.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Call it after the change is saved to the database, and for every such change. A change that is not
    /// announced is only noticed by the periodic check, see <see cref="ConnectionAuthorityOptions.Interval"/>.
    /// </para>
    /// <para>
    /// It never throws. If Redis cannot be reached, the change is kept in memory and announced later, see
    /// <see cref="AuthorityChangeAnnouncer"/>. Instances that are disconnected when it is announced read it from
    /// the <see cref="IAuthorityChangeLog"/> when they reconnect.
    /// </para>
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
