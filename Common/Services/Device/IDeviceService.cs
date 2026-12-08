namespace OpenShock.Common.Services.Device;

public interface IDeviceService
{
    /// <summary>
    /// Get all users that have a share (for a shocker) within the device
    /// </summary>
    /// <param name="deviceId"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public Task<IList<Guid>> GetSharedUserIdsAsync(Guid deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get all public shares that contain a shocker of the device
    /// </summary>
    public Task<IList<Guid>> GetPublicShareIdsAsync(Guid deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives a hub that belongs to <paramref name="ownerId"/> a new token. If the hub is still connected with the old
    /// token, its gateway closes that connection.
    /// </summary>
    /// <returns>The new token. Null when the owner has no hub with that id.</returns>
    public Task<string?> RegenerateTokenAsync(Guid ownerId, Guid deviceId, CancellationToken cancellationToken = default);
}
