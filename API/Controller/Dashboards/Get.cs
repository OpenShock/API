using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Response;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Errors;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Dashboards;

public sealed partial class DashboardsController
{
    /// <summary>
    /// Get one of the current user's dashboards
    /// </summary>
    /// <response code="200">The dashboard</response>
    /// <response code="404">Dashboard not found or does not belong to you</response>
    [HttpGet("{dashboardId}")]
    [ApiVersion(1)]
    [ProducesResponseType<DashboardResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // DashboardNotFound
    public async Task<IActionResult> Get([FromRoute] Guid dashboardId, CancellationToken cancellationToken)
    {
        var dashboard = await _db.Dashboards
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == dashboardId && x.UserId == CurrentUser.Id, cancellationToken);
        if (dashboard is null) return Problem(DashboardError.DashboardNotFound);

        return Ok(DashboardResponse.GetFromEf(dashboard));
    }
}
