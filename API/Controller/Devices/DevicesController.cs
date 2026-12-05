using System.Net.Mime;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Requests;
using OpenShock.API.Models.Response;
using OpenShock.API.Services.DeviceUpdate;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Errors;
using OpenShock.Common.Extensions;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Redis;
using OpenShock.Common.Results;
using OpenShock.Common.Services.RedisPubSub;
using OpenShock.Internal.Common.Constants;
using OpenShock.Internal.Common.Problems;
using OpenShock.Internal.Common.Utils;
using Redis.OM;

namespace OpenShock.API.Controller.Devices;

public sealed partial class DevicesController
{
    /// <summary>
    /// Get all devices for the current user
    /// </summary>
    /// <response code="200">All devices for the current user</response>
    [HttpGet]
    [ApiVersion(1)]
    [ProducesResponseType<LegacyDataResponse<DeviceResponse[]>>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    public IActionResult ListDevices()
    {
        var devices = _db.Devices
            .Where(x => x.OwnerId == CurrentUser.Id)
            .Select(x => new DeviceResponse
            {
                Id = x.Id,
                Name = x.Name,
                CreatedOn = x.CreatedAt
            })
            .AsAsyncEnumerable();

        return LegacyDataOk(devices);
    }

    /// <summary>
    /// Get a device by its id
    /// </summary>
    /// <param name="deviceId"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">The device</response>
    [HttpGet("{deviceId}")]
    [ApiVersion(1)]
    [ProducesResponseType<LegacyDataResponse<DeviceWithTokenResponse>>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // DeviceNotFound
    public async Task<IActionResult> GetDeviceById([FromRoute] Guid deviceId, CancellationToken cancellationToken)
    {
        var hasAuthPerms = IsAllowed(PermissionType.Devices_Auth);
        
        
        var device = await _db.Devices.Where(x => x.OwnerId == CurrentUser.Id && x.Id == deviceId)
            .Select(x => new DeviceWithTokenResponse
            {
                Id = x.Id,
                Name = x.Name,
                CreatedOn = x.CreatedAt,
                Token = hasAuthPerms ? x.Token : null
            }).FirstOrDefaultAsync(cancellationToken);
        if (device is null) return Problem(HubError.HubNotFound);

        return LegacyDataOk(device);
    }

    /// <summary>
    /// Edit a device
    /// </summary>
    /// <param name="deviceId"></param>
    /// <param name="body"></param>
    /// <param name="updateService"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">Successfully updated device</response>
    /// <response code="404">Device does not exist</response>
    [HttpPatch("{deviceId}")]
    [ApiVersion(1)]
    [TokenPermission(PermissionType.Devices_Edit)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // DeviceNotFound
    public async Task<IActionResult> EditDevice([FromRoute] Guid deviceId, [FromBody] HubEditRequest body, [FromServices] IDeviceUpdateService updateService, CancellationToken cancellationToken)
    {
        var device = await _db.Devices.FirstOrDefaultAsync(x => x.OwnerId == CurrentUser.Id && x.Id == deviceId, cancellationToken);
        if (device is null) return Problem(HubError.HubNotFound);

        device.Name = body.Name;
        await _db.SaveChangesAsync(cancellationToken);

        await updateService.UpdateDeviceForAllShared(CurrentUser.Id, device.Id, DeviceUpdateType.Updated);

        return Ok();
    }

    /// <summary>
    /// Regenerate a device token
    /// </summary>
    /// <param name="deviceId">The id of the device to regenerate the token for</param>
    /// <param name="redisPubService">Announces the new token, so a hub connected with the old one is closed.</param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">Successfully regenerated device token</response>
    /// <response code="404">Device does not exist</response>
    /// <response code="500">Failed to save regenerated token</response>
    [HttpPut("{deviceId}")]
    [ApiVersion(1)]
    [TokenPermission(PermissionType.Devices_Auth)]
    [ProducesResponseType<string>(StatusCodes.Status200OK, MediaTypeNames.Text.Plain)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // DeviceNotFound
    public async Task<IActionResult> RegenerateDeviceToken([FromRoute] Guid deviceId, [FromServices] IRedisPubService redisPubService, CancellationToken cancellationToken)
    {
        var device = await _db.Devices.FirstOrDefaultAsync(x => x.OwnerId == CurrentUser.Id && x.Id == deviceId, cancellationToken);
        if (device is null) return Problem(HubError.HubNotFound);

        device.Token = CryptoUtils.RandomString(256);

        var affected = await _db.SaveChangesAsync(cancellationToken);
        if (affected <= 0) throw new Exception("Failed to save regenerated token");

        // A hub still connected with the old token is closed by its gateway.
        await redisPubService.SendAuthorityChanged(AuthorityChange.Device(device.Id));

        return Ok(device.Token);
    }

    /// <summary>
    /// Remove a device from current user's account
    /// </summary>
    /// <param name="deviceId">The id of the device to delete</param>
    /// <param name="updateService"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">Successfully deleted device</response>
    /// <response code="404">Device does not exist</response>
    [HttpDelete("{deviceId}")]
    [ApiVersion(1)]
    [TokenPermission(PermissionType.Devices_Edit)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // DeviceNotFound
    public async Task<IActionResult> RemoveDevice([FromRoute] Guid deviceId, [FromServices] IDeviceUpdateService updateService, CancellationToken cancellationToken)
    {
        var affected = await _db.Devices.Where(x => x.Id == deviceId).WhereIsUserOrPrivileged(x => x.Owner, CurrentUser).ExecuteDeleteAsync(cancellationToken);
        if (affected <= 0) return Problem(HubError.HubNotFound);
        
        await updateService.UpdateDeviceForAllShared(CurrentUser.Id, deviceId, DeviceUpdateType.Deleted);
        
        return Ok();
    }

    /// <summary>
    /// Create a new device for the current user
    /// </summary>
    /// <response code="201">Successfully created device</response>
    [HttpPost]
    [ApiVersion(1)]
    [TokenPermission(PermissionType.Devices_Edit)]
    [ProducesResponseType<Guid>(StatusCodes.Status201Created, MediaTypeNames.Text.Plain)]
    public Task<IActionResult> CreateDevice([FromServices] IDeviceUpdateService updateService, CancellationToken cancellationToken)
    => CreateDeviceV2(new HubCreateRequest
        {
            Name = $"New Hub {DateTimeOffset.UtcNow:d}"
        }, updateService, cancellationToken);
    
    
    /// <summary>
    /// Create a new device for the current user
    /// </summary>
    /// <response code="201">Successfully created device</response>
    [HttpPost]
    [ApiVersion(2)]
    [TokenPermission(PermissionType.Devices_Edit)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<Guid>(StatusCodes.Status201Created, MediaTypeNames.Text.Plain)]
    public async Task<IActionResult> CreateDeviceV2([FromBody] HubCreateRequest body, [FromServices] IDeviceUpdateService updateService, CancellationToken cancellationToken)
    {
        int nDevices = await _db.Devices.CountAsync(d => d.OwnerId == CurrentUser.Id, cancellationToken);
        if (nDevices >= HardLimits.MaxHubsPerUser)
        {
            return Problem(HubError.TooManyHubs);
        }

        var device = new Common.OpenShockDb.Device
        {
            OwnerId = CurrentUser.Id,
            Name = body.Name,
            Token = CryptoUtils.RandomString(256)
        };
        _db.Devices.Add(device);
        await _db.SaveChangesAsync(cancellationToken);
        
        await updateService.UpdateDevice(CurrentUser.Id, device.Id, DeviceUpdateType.Created);

        return Created($"/1/devices/{device.Id}", device.Id);
    }

    /// <summary>
    /// Get a pair code for a device
    /// </summary>
    /// <param name="deviceId"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">The pair code</response>
    /// <response code="404">Device does not exist or does not belong to you</response>
    [HttpGet("{deviceId}/pair")]
    [ApiVersion(1)]
    [TokenPermission(PermissionType.Devices_Edit)]
    [ProducesResponseType<LegacyDataResponse<string>>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // DeviceNotFound
    public async Task<IActionResult> GetPairCode([FromRoute] Guid deviceId, CancellationToken cancellationToken)
    {
        var devicePairs = _redis.RedisCollection<DevicePair>();

        var deviceExists = await _db.Devices.AnyAsync(x => x.Id == deviceId && x.OwnerId == CurrentUser.Id, cancellationToken);
        if (!deviceExists) return Problem(HubError.HubNotFound);
        await _redis.Connection.UnlinkAsync($"{typeof(DevicePair).FullName}:{deviceId}");

        string pairCode = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();

        var devicePairDto = new DevicePair
        {
            Id = deviceId,
            PairCode = pairCode
        };
        await devicePairs.InsertAsync(devicePairDto, TimeSpan.FromMinutes(15));

        return LegacyDataOk(pairCode);
    }

    /// <summary>
    /// Get LCG info for a device if it is online and connected to a LCG node
    /// </summary>
    /// <param name="deviceId"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">LCG node was found and device is online</response>
    /// <response code="404">Device does not exist or does not belong to you</response>
    /// <response code="404">Device is not online</response>
    [HttpGet("{deviceId}/lcg")]
    [ApiVersion(1)]
    [ProducesResponseType<LegacyDataResponse<LcgResponse>>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // DeviceNotFound, DeviceIsNotOnline
    public async Task<IActionResult> GetLiveControlGatewayInfo([FromRoute] Guid deviceId, CancellationToken cancellationToken)
    {
        var result = await ResolveDeviceGatewayAsync(deviceId, cancellationToken);
        if (result is not LcgNode gateway) return Problem((OpenShockProblem)result.Value!);

        return LegacyDataOk(new LcgResponse
        {
            Gateway = gateway.Host,
            Country = gateway.Country
        });
    }

    /// <summary>
    /// Gets the live control gateway a hub is connected to, including its public port and the full
    /// live-control WebSocket path (honoring the gateway's configured path prefix).
    /// </summary>
    /// <response code="200">Successfully retrieved live control gateway info</response>
    /// <response code="404">Device does not exist or is not online</response>
    [HttpGet("{deviceId}/lcg")]
    [ApiVersion(2)]
    [ProducesResponseType<LcgResponseV2>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // DeviceNotFound, DeviceIsNotOnline
    public async Task<IActionResult> GetLiveControlGatewayInfoV2([FromRoute] Guid deviceId, CancellationToken cancellationToken)
    {
        var result = await ResolveDeviceGatewayAsync(deviceId, cancellationToken);
        if (result is not LcgNode gateway) return Problem((OpenShockProblem)result.Value!);

        return Ok(new LcgResponseV2
        {
            Host = gateway.Host,
            Port = gateway.Port,
            PathPrefix = gateway.PathPrefix,
            Country = gateway.Country
        });
    }

    /// <summary>
    /// Shared lookup for the LCG node a hub is currently connected to. Returns the node, or an
    /// <see cref="OpenShockProblem"/> when the caller lacks access, the hub is offline, or it has
    /// no gateway.
    /// </summary>
    private async Task<ValueOrProblem<LcgNode>> ResolveDeviceGatewayAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        // Check if user owns device or has a share
        var deviceExistsAndYouHaveAccess = await _db.Devices.AnyAsync(x =>
            x.Id == deviceId && (x.OwnerId == CurrentUser.Id || x.Shockers.Any(y => y.UserShares.Any(
                z => z.SharedWithUserId == CurrentUser.Id))),
                cancellationToken);
        if (!deviceExistsAndYouHaveAccess) return HubError.HubNotFound;

        // Check if device is online
        var devicesOnline = _redis.RedisCollection<DeviceOnline>();
        var online = await devicesOnline.FindByIdAsync(deviceId.ToString());
        if (online is null) return HubError.HubIsNotOnline;

        // Get LCG node info
        var lcgNodes = _redis.RedisCollection<LcgNode>();
        var gateway = await lcgNodes.FindByIdAsync(online.Gateway);
        if (gateway is null) throw new Exception("Internal server error, lcg node could not be found");

        return gateway;
    }
}
