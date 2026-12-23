using System.ComponentModel.DataAnnotations;
using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Errors;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Internal.DynamicLinq.Extensions;
using OpenShock.Internal.DynamicLinq.Query;

namespace OpenShock.API.Controller.Admin;

public sealed partial class AdminController
{
    /// <summary>
    /// Gets all users, paginated
    /// </summary>
    /// <response code="200">Paginated users</response>
    /// <response code="401">Unauthorized</response>
    [HttpGet("users")]
    [ApiVersion(1)]
    [ProducesResponseType<Paginated<AdminUsersView>>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    public async Task<IActionResult> GetUsers(
        [FromQuery(Name = "$filter")] string filterQuery = "",
        [FromQuery(Name = "$orderby")] string orderbyQuery = "",
        [FromQuery(Name = "$offset")][Range(0, int.MaxValue)] int offset = 0,
        [FromQuery(Name = "$limit")][Range(1, 1000)] int limit = 100,
        [FromServices] OpenShockReadContext readDb = null!,
        CancellationToken cancellationToken = default
        )
    {
        PedanticallyEnsureAdmin();

        // Listing only, a replica a moment behind is fine. GetUser, which admin actions act on, stays on the primary.
        var query = readDb.AdminUsersViews.AsQueryable();

        try
        {
            if (!string.IsNullOrEmpty(filterQuery))
            {
                query = query.ApplyFilter(filterQuery);
            }

            if (!string.IsNullOrEmpty(orderbyQuery))
            {
                query = IQueryableExtensions.ApplyOrderBy(query, orderbyQuery);
            }
            else
            {
                query = query.OrderBy(u => u.CreatedAt);
            }
        }
        catch (QueryStringTokenizerException e)
        {
            return Problem(ExpressionError.QueryStringInvalidError(e.Message));
        }
        catch (DBExpressionBuilderException e)
        {
            return Problem(ExpressionError.ExpressionExceptionError(e.Message));
        }
        catch (FormatException e)
        {
            return Problem(ExpressionError.ExpressionExceptionError(e.Message));
        }

        // Not batched with Z.EntityFramework.Plus .Future(): its data reader can't materialize Roles, see EmailOutboxList.
        var total = await query.LongCountAsync(cancellationToken);

        if (offset != 0)
        {
            query = query.Skip(offset);
        }

        var users = await query.Take(limit).ToArrayAsync(cancellationToken);

        return Ok(new Paginated<AdminUsersView>
        {
            Data = users,
            Offset = offset,
            Limit = limit,
            Total = total,
        });
    }
}
