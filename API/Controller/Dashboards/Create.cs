using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Requests;
using OpenShock.API.Models.Response;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Constants;
using OpenShock.Common.Errors;
using OpenShock.Common.OpenShockDb;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Dashboards;

public sealed partial class DashboardsController
{
    /// <summary>
    /// Create a dashboard
    /// </summary>
    /// <response code="201">The created dashboard</response>
    /// <response code="400">The layout is not a JSON object, or contains values that can't be stored</response>
    /// <response code="409">You have reached the maximum number of dashboards</response>
    [HttpPost]
    [ApiVersion(1)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<DashboardResponse>(StatusCodes.Status201Created, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)] // LayoutInvalid
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)] // LimitReached
    public async Task<IActionResult> Create([FromBody] DashboardRequest body, CancellationToken cancellationToken)
    {
        if (!IsJsonObject(body.Layout)) return Problem(DashboardError.LayoutInvalid);

        // Lock the owner row so concurrent creates can't both pass the limit
        await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);
        await _db.Database.ExecuteSqlAsync($"SELECT 1 FROM users WHERE id = {CurrentUser.Id} FOR UPDATE", cancellationToken);

        var count = await _db.Dashboards.CountAsync(x => x.UserId == CurrentUser.Id, cancellationToken);
        if (count >= ApiHardLimits.MaxDashboardsPerUser) return Problem(DashboardError.LimitReached);

        var now = DateTime.UtcNow;
        var dashboard = new Dashboard
        {
            UserId = CurrentUser.Id,
            CreatedAt = now,
            UpdatedAt = now,
            Name = body.Name.Trim(),
            Layout = body.Layout
        };
        _db.Dashboards.Add(dashboard);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException e) when (e.IsInvalidJsonb())
        {
            return Problem(DashboardError.LayoutInvalid);
        }
        await tx.CommitAsync(cancellationToken);

        // Read back so the response carries the stored (jsonb-normalized) layout and the database timestamps
        var stored = await _db.Dashboards.AsNoTracking().FirstAsync(x => x.Id == dashboard.Id, cancellationToken);
        return Created($"/1/dashboards/{stored.Id}", DashboardResponse.GetFromEf(stored));
    }
}
