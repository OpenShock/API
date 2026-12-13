using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Controller.Admin.DTOs;
using OpenShock.Common.ApiVersioning;

namespace OpenShock.API.Controller.Admin;

public sealed partial class AdminController
{
    /// <summary>
    /// Works out what an id is (user, hub, shocker, API token, public share, share invite or share code) and resolves it to the account and the hub and shocker ids it leads to
    /// </summary>
    /// <response code="200">What the id is and what it leads to</response>
    /// <response code="404">Not an id of any of these kinds</response>
    /// <response code="401">Unauthorized</response>
    [HttpGet("resolve/{id}")]
    [ApiVersion(1)]
    [ProducesResponseType<AdminResolvedIdDto>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ResolveId([FromRoute] Guid id, CancellationToken cancellationToken)
    {
        PedanticallyEnsureAdmin();

        // One statement: a UNION ALL of a primary key lookup per kind, joined to the owner. The shocker branch
        // comes first because it fills every column, which gives the NULLs of the other branches their type.
        var matches = _db.Shockers
            .Where(x => x.Id == id)
            .Select(x => new { Type = AdminResolvedIdType.Shocker, DisplayName = (string?)x.Name, UserId = x.Device.OwnerId, HubId = (Guid?)x.DeviceId, ShockerId = (Guid?)x.Id })
            .Concat(_db.Users
                .Where(x => x.Id == id)
                .Select(x => new { Type = AdminResolvedIdType.User, DisplayName = (string?)x.Name, UserId = x.Id, HubId = (Guid?)null, ShockerId = (Guid?)null }))
            .Concat(_db.Devices
                .Where(x => x.Id == id)
                .Select(x => new { Type = AdminResolvedIdType.Hub, DisplayName = (string?)x.Name, UserId = x.OwnerId, HubId = (Guid?)x.Id, ShockerId = (Guid?)null }))
            .Concat(_db.ApiTokens
                .Where(x => x.Id == id)
                .Select(x => new { Type = AdminResolvedIdType.ApiToken, DisplayName = (string?)x.Name, UserId = x.UserId, HubId = (Guid?)null, ShockerId = (Guid?)null }))
            .Concat(_db.PublicShares
                .Where(x => x.Id == id)
                .Select(x => new { Type = AdminResolvedIdType.PublicShare, DisplayName = (string?)x.Name, UserId = x.OwnerId, HubId = (Guid?)null, ShockerId = (Guid?)null }))
            // Share invites and share codes have no name of their own.
            .Concat(_db.UserShareInvites
                .Where(x => x.Id == id)
                .Select(x => new { Type = AdminResolvedIdType.UserShareInvite, DisplayName = (string?)null, UserId = x.OwnerId, HubId = (Guid?)null, ShockerId = (Guid?)null }))
            .Concat(_db.ShockerShareCodes
                .Where(x => x.Id == id)
                .Select(x => new { Type = AdminResolvedIdType.ShockerShareCode, DisplayName = (string?)null, UserId = x.Shocker.Device.OwnerId, HubId = (Guid?)x.Shocker.DeviceId, ShockerId = (Guid?)x.ShockerId }));

        var resolved = await matches
            .Join(_db.Users, match => match.UserId, user => user.Id, (match, user) => new AdminResolvedIdDto
            {
                Id = id,
                Type = match.Type,
                DisplayName = match.DisplayName,
                UserId = user.Id,
                UserName = user.Name,
                UserEmail = user.Email,
                HubId = match.HubId,
                ShockerId = match.ShockerId,
            })
            .FirstOrDefaultAsync(cancellationToken);

        return resolved is null ? NotFound() : Ok(resolved);
    }
}
