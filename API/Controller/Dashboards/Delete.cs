using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Errors;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Dashboards;

public sealed partial class DashboardsController
{
    /// <summary>
    /// Delete one of the current user's dashboards
    /// </summary>
    /// <response code="204">Dashboard deleted</response>
    /// <response code="404">Dashboard not found or does not belong to you</response>
    [HttpDelete("{dashboardId}")]
    [ApiVersion(1)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // DashboardNotFound
    public async Task<IActionResult> Delete([FromRoute] Guid dashboardId, CancellationToken cancellationToken)
    {
        var deleted = await _db.Dashboards
            .Where(x => x.Id == dashboardId && x.UserId == CurrentUser.Id)
            .ExecuteDeleteAsync(cancellationToken);
        if (deleted == 0) return Problem(DashboardError.DashboardNotFound);

        return NoContent();
    }
}
