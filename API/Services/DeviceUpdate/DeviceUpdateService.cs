using Microsoft.AspNetCore.SignalR;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Hubs;
using OpenShock.Common.Models;
using OpenShock.Common.Services.Device;
using OpenShock.Common.Services.RedisPubSub;

namespace OpenShock.API.Services.DeviceUpdate;

public sealed class DeviceUpdateService : IDeviceUpdateService
{
    private readonly IRedisPubService _redisPubService;
    private readonly IHubContext<UserHub, IUserHub> _hubContext;
    private readonly IHubContext<PublicShareHub, IPublicShareHub> _publicShareHubContext;
    private readonly IDeviceService _deviceService;

    /// <summary>
    /// DI Constructor
    /// </summary>
    /// <param name="redisPubService"></param>
    /// <param name="hubContext"></param>
    /// <param name="publicShareHubContext"></param>
    /// <param name="deviceService"></param>
    public DeviceUpdateService(
        IRedisPubService redisPubService,
        IHubContext<UserHub, IUserHub> hubContext,
        IHubContext<PublicShareHub, IPublicShareHub> publicShareHubContext,
        IDeviceService deviceService)
    {
        _redisPubService = redisPubService;
        _hubContext = hubContext;
        _publicShareHubContext = publicShareHubContext;
        _deviceService = deviceService;
    }
    
    public Task UserShareChanged(Guid ownerId, Guid deviceId, Guid affectedUser) => Task.WhenAll(
        _redisPubService.SendAuthorityChanged(AuthorityChange.UserShare(deviceId, affectedUser)),
        _hubContext.Clients.Users(ownerId.ToString(), affectedUser.ToString())
            .DeviceUpdate(deviceId, DeviceUpdateType.ShockerUpdated));

    public Task NotifyOwner(Guid ownerId, Guid deviceId, DeviceUpdateType type) =>
        _hubContext.Clients.User(ownerId.ToString()).DeviceUpdate(deviceId, type);

    public async Task UpdateDeviceForAllShared(Guid ownerId, Guid deviceId, DeviceChange change)
    {
        var type = change switch
        {
            DeviceChange.Metadata => DeviceUpdateType.Updated,
            DeviceChange.Deleted => DeviceUpdateType.Deleted,
            DeviceChange.Restrictions or DeviceChange.ShockerMapping => DeviceUpdateType.ShockerUpdated,
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };

        if (change == DeviceChange.ShockerMapping)
            await Task.WhenAll(_redisPubService.SendDeviceUpdate(deviceId),
                _redisPubService.SendAuthorityChanged(AuthorityChange.Device(deviceId)));
        else if (change != DeviceChange.Metadata)
            await _redisPubService.SendAuthorityChanged(AuthorityChange.Device(deviceId));

        var sharedWith = await _deviceService.GetSharedUserIdsAsync(deviceId);
        sharedWith.Add(ownerId); // Add the owner to the list of users to send to
        var users = _hubContext.Clients.Users(sharedWith.Select(x => x.ToString()))
            .DeviceUpdate(deviceId, type);

        var publicShares = await _deviceService.GetPublicShareIdsAsync(deviceId);
        var guests = publicShares.Count == 0
            ? Task.CompletedTask
            : _publicShareHubContext.Clients.Groups(publicShares.Select(PublicShareHub.GroupName)).Updated();

        await Task.WhenAll(users, guests);
    }

    /// <inheritdoc />
    public Task UpdatePublicShare(Guid publicShareId) =>
        _publicShareHubContext.Clients.Group(PublicShareHub.GroupName(publicShareId)).Updated();
}
