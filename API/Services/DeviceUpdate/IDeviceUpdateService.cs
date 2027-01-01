using OpenShock.Common.Models;

namespace OpenShock.API.Services.DeviceUpdate;

public enum DeviceChange { Metadata, Restrictions, ShockerMapping, Deleted }

public interface IDeviceUpdateService
{
    Task UserShareChanged(Guid ownerId, Guid deviceId, Guid affectedUser);
    Task NotifyOwner(Guid ownerId, Guid deviceId, DeviceUpdateType type);
    Task UpdateDeviceForAllShared(Guid ownerId, Guid deviceId, DeviceChange change);
    Task UpdatePublicShare(Guid publicShareId);
}
