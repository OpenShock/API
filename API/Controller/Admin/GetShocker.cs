using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Controller.Admin.DTOs;
using OpenShock.Common.ApiVersioning;

namespace OpenShock.API.Controller.Admin;

public sealed partial class AdminController
{
    /// <summary>
    /// Gets a shocker by id, with the hub it belongs to and the owner of that hub
    /// </summary>
    /// <response code="200">Shocker info</response>
    /// <response code="404">Not found</response>
    /// <response code="401">Unauthorized</response>
    [HttpGet("shockers/{shockerId}")]
    [ApiVersion(1)]
    [ProducesResponseType<AdminShockerDto>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetShockerById([FromRoute] Guid shockerId, CancellationToken cancellationToken)
    {
        PedanticallyEnsureAdmin();

        var shocker = await _db.Shockers
            .Where(shocker => shocker.Id == shockerId)
            .Select(shocker => new AdminShockerDto
            {
                Id = shocker.Id,
                Name = shocker.Name,
                Model = shocker.Model,
                RfId = shocker.RfId,
                IsPaused = shocker.IsPaused,
                CreatedAt = shocker.CreatedAt,
                Hub = new AdminHubRefDto
                {
                    Id = shocker.Device.Id,
                    Name = shocker.Device.Name,
                    CreatedAt = shocker.Device.CreatedAt,
                },
                Owner = new AdminUserRefDto
                {
                    Id = shocker.Device.Owner.Id,
                    Name = shocker.Device.Owner.Name,
                    Email = shocker.Device.Owner.Email,
                },
            })
            .FirstOrDefaultAsync(cancellationToken);

        return shocker is null ? NotFound() : Ok(shocker);
    }
}
