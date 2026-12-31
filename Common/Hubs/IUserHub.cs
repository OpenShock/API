using OpenShock.Common.Models;
using OpenShock.Common.Models.WebSocket;
using OpenShock.Common.Models.WebSocket.User;
using OpenShock.Serialization.Types;

namespace OpenShock.Common.Hubs;

public interface IUserHub
{
    Task Welcome(string connectionId);
    Task DeviceStatus(IList<DeviceOnlineState> deviceOnlineStates);
    Task Log(ControlLogSender sender, IEnumerable<ControlLog> logs);

    /// <summary>
    /// Sent to the owner about once a second while somebody live controls their shockers. There is no end message,
    /// a burst is over once its <see cref="Log"/> arrives or no update came for a few seconds.
    /// </summary>
    Task LiveControlActive(ControlLogSender sender, IEnumerable<LiveControlActivity> shockers);

    Task DeviceUpdate(Guid deviceId, DeviceUpdateType type);
    
    // OTA
    Task OtaInstallStarted(Guid deviceId, int updateId, SemVersion version);
    Task OtaInstallProgress(Guid deviceId, int updateId, OtaUpdateProgressTask task, float progress);
    Task OtaInstallFailed(Guid deviceId, int updateId, bool fatal, string message);
    Task OtaRollback(Guid deviceId, int updateId);
    Task OtaInstallSucceeded(Guid deviceId, int updateId);
}
