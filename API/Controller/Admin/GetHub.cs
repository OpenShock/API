using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Controller.Admin.DTOs;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Redis;
using OpenShock.Common.Utils;

namespace OpenShock.API.Controller.Admin;

public sealed partial class AdminController
{
    [NonAction]
    private AdminHubOnlineDto MapHubOnline(DeviceOnline online) => new()
    {
        Gateway = online.Gateway,
        FirmwareVersion = online.FirmwareVersion,
        ConnectedAt = online.ConnectedAt,
        BootedAt = online.BootedAt,
        UserAgent = online.UserAgent,
        LatencyMs = online.LatencyMs,
        Rssi = online.Rssi,
        Country = online.Country,
        Ip = IpAddressUtils.ParseStoredOrNull(online.Ip, _logger),
        Asn = online.Asn,
        AsnOrg = online.AsnOrg,
    };

    [NonAction]
    private async Task<AdminHubDto?> GetHubAsync(Guid hubId, CancellationToken cancellationToken)
    {
        var hub = await _db.Devices
            .Where(hub => hub.Id == hubId)
            .Select(hub => new
            {
                hub.Id,
                hub.Name,
                hub.CreatedAt,
                Owner = new AdminUserRefDto
                {
                    Id = hub.Owner.Id,
                    Name = hub.Owner.Name,
                    Email = hub.Owner.Email,
                },
                Shockers = hub.Shockers
                    .OrderBy(shocker => shocker.CreatedAt)
                    .Select(shocker => new AdminShockerRefDto
                    {
                        Id = shocker.Id,
                        Name = shocker.Name,
                        Model = shocker.Model,
                        RfId = shocker.RfId,
                        IsPaused = shocker.IsPaused,
                        CreatedAt = shocker.CreatedAt,
                    })
                    .ToArray(),
            })
            .FirstOrDefaultAsync(cancellationToken);
        if (hub is null) return null;

        var online = await _redis.RedisCollection<DeviceOnline>(false).FindByIdAsync(hub.Id.ToString());

        return new AdminHubDto
        {
            Id = hub.Id,
            Name = hub.Name,
            CreatedAt = hub.CreatedAt,
            Owner = hub.Owner,
            Shockers = hub.Shockers,
            Online = online is null ? null : MapHubOnline(online),
        };
    }

    /// <summary>
    /// Gets a hub by id, with its owner, its shockers and its live connection state
    /// </summary>
    /// <response code="200">Hub info</response>
    /// <response code="404">Not found</response>
    /// <response code="401">Unauthorized</response>
    [HttpGet("hubs/{hubId}")]
    [ApiVersion(1)]
    [ProducesResponseType<AdminHubDto>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetHubById([FromRoute] Guid hubId, CancellationToken cancellationToken)
    {
        PedanticallyEnsureAdmin();

        var hub = await GetHubAsync(hubId, cancellationToken);
        return hub is null ? NotFound() : Ok(hub);
    }
}
