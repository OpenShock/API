using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenShock.API.Models.Requests;
using OpenShock.API.Models.Response;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Errors;
using OpenShock.Common.OpenShockDb;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Dashboards;

public sealed partial class DashboardsController
{
    /// <summary>
    /// Replace the name and layout of one of the current user's dashboards
    /// </summary>
    /// <response code="200">The updated dashboard</response>
    /// <response code="400">The layout is not a JSON object, or contains values that can't be stored</response>
    /// <response code="404">Dashboard not found or does not belong to you</response>
    [HttpPut("{dashboardId}")]
    [ApiVersion(1)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<DashboardResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)] // LayoutInvalid
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // DashboardNotFound
    public async Task<IActionResult> Update([FromRoute] Guid dashboardId, [FromBody] DashboardRequest body, CancellationToken cancellationToken)
    {
        if (!IsJsonObject(body.Layout)) return Problem(DashboardError.LayoutInvalid);

        int updated;
        try
        {
            updated = await _db.Dashboards
                .Where(x => x.Id == dashboardId && x.UserId == CurrentUser.Id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Name, body.Name.Trim())
                    .SetProperty(x => x.Layout, body.Layout)
                    .SetProperty(x => x.UpdatedAt, DateTime.UtcNow), cancellationToken);
        }
        catch (PostgresException e) when (e.IsInvalidJsonb())
        {
            return Problem(DashboardError.LayoutInvalid);
        }
        if (updated == 0) return Problem(DashboardError.DashboardNotFound);

        // Read back so the response carries the stored (jsonb-normalized) layout
        var stored = await _db.Dashboards.AsNoTracking().FirstOrDefaultAsync(x => x.Id == dashboardId && x.UserId == CurrentUser.Id, cancellationToken);
        if (stored is null) return Problem(DashboardError.DashboardNotFound); // Deleted in between

        return Ok(DashboardResponse.GetFromEf(stored));
    }
}
