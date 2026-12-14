using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Response;
using OpenShock.Common.ApiVersioning;

namespace OpenShock.API.Controller.Dashboards;

public sealed partial class DashboardsController
{
    /// <summary>
    /// List the current user's dashboards, oldest first
    /// </summary>
    /// <response code="200">The current user's dashboards</response>
    [HttpGet]
    [ApiVersion(1)]
    [ProducesResponseType<DashboardResponse[]>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var dashboards = await _db.Dashboards
            .AsNoTracking()
            .Where(x => x.UserId == CurrentUser.Id)
            .OrderBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .ToArrayAsync(cancellationToken);

        return Ok(dashboards.Select(DashboardResponse.GetFromEf));
    }
}
