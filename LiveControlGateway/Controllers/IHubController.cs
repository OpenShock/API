using OpenShock.Common.Models;
using OpenShock.Common.Services.Geo;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.LiveControlGateway.Controllers;

public readonly record struct HubCommand(ShockerModelType Model, ushort RfId, ControlType Type,
    byte Intensity, ushort Duration);

public interface IHubController : IAsyncDisposable
{
    /// <summary>
    /// The hub ID, unique across all hubs
    /// </summary>
    public Guid Id { get; }

    /// <summary>
    /// GeoIP data for the address this connection came from, resolved once when it connected.
    /// Null when no GeoIP database is configured.
    /// </summary>
    public IpEnrichmentData? IpInfo { get; }

    /// <summary>
    /// Control shockers
    /// </summary>
    /// <param name="controlCommands"></param>
    /// <returns></returns>
    public ValueTask Control(List<HubCommand> controlCommands);

    /// <summary>
    /// Control shockers and wait until the commands have been written to the hub's websocket
    /// </summary>
    /// <param name="controlCommands"></param>
    /// <returns>Whether the commands were written, false if the connection closed or failed first</returns>
    public Task<bool> SendControl(List<HubCommand> controlCommands);

    /// <summary>
    /// Turn the captive portal on or off
    /// </summary>
    /// <param name="enable"></param>
    /// <returns></returns>
    public ValueTask CaptivePortal(bool enable);
    
    /// <summary>
    /// Trigger EStop for device (cannot be undone remotely)
    /// </summary>
    /// <returns></returns>
    public ValueTask<bool> EmergencyStop();
    
    /// <summary>
    /// Start an OTA install
    /// </summary>
    /// <param name="version"></param>
    /// <returns></returns>
    public ValueTask OtaInstall(SemVersion version);
    
    /// <summary>
    /// Reboot the device
    /// </summary>
    /// <returns></returns>
    public ValueTask<bool> Reboot();

    /// <summary>
    /// Disconnect the old connection in favor of the new one
    /// </summary>
    /// <returns></returns>
    public Task DisconnectOld();
}
