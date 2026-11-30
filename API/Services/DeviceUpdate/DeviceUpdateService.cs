using Microsoft.AspNetCore.SignalR;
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
    
    /// <inheritdoc />
    public async Task UpdateDevice(Guid ownerId, Guid deviceId, DeviceUpdateType type, Guid affectedUser)
    {
        var task1 = _redisPubService.SendDeviceUpdate(deviceId);
        var task2 = _hubContext.Clients.Users(ownerId.ToString(), affectedUser.ToString())
            .DeviceUpdate(deviceId, type);
        await Task.WhenAll(task1, task2);
    }

    /// <inheritdoc />
    public async Task UpdateDevice(Guid ownerId, Guid deviceId, DeviceUpdateType type)
    {
        var task1 = _redisPubService.SendDeviceUpdate(deviceId);
        var task2 = _hubContext.Clients.Users(ownerId.ToString())
            .DeviceUpdate(deviceId, type);
        await Task.WhenAll(task1, task2);
    }

    /// <inheritdoc />
    public async Task UpdateDeviceForAllShared(Guid ownerId, Guid deviceId, DeviceUpdateType type)
    {
        var task1 = _redisPubService.SendDeviceUpdate(deviceId);
        
        var sharedWith = await _deviceService.GetSharedUserIdsAsync(deviceId);
        sharedWith.Add(ownerId); // Add the owner to the list of users to send to
        var task2 = _hubContext.Clients.Users(sharedWith.Select(x => x.ToString()))
            .DeviceUpdate(deviceId, type);

        var publicShares = await _deviceService.GetPublicShareIdsAsync(deviceId);
        var task3 = publicShares.Count == 0
            ? Task.CompletedTask
            : _publicShareHubContext.Clients.Groups(publicShares.Select(PublicShareHub.GroupName)).Updated();

        await Task.WhenAll(task1, task2, task3);
    }

    /// <inheritdoc />
    public Task UpdatePublicShare(Guid publicShareId) =>
        _publicShareHubContext.Clients.Group(PublicShareHub.GroupName(publicShareId)).Updated();
}
