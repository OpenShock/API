using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Controller.Admin.DTOs;
using OpenShock.Common.ApiVersioning;

namespace OpenShock.API.Controller.Admin;

public sealed partial class AdminController
{
    /// <summary>
    /// Lists the accounts flagged for sending requests after being told they sent too many, the one that
    /// did so most recently first. An account stays listed until its flag is dismissed.
    /// </summary>
    [HttpGet("rateLimitFlags")]
    [ApiVersion(1)]
    public async IAsyncEnumerable<RateLimitFlagDto> ListRateLimitFlags([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        PedanticallyEnsureAdmin();

        var query = _db.UserRateLimitFlags
            .AsNoTracking()
            .OrderByDescending(flag => flag.LastViolationAt)
            .Select(flag => new RateLimitFlagDto
            {
                Id = flag.Id,
                UserId = flag.UserId,
                UserName = flag.User.Name,
                UserEmail = flag.User.Email,
                ViolationCount = flag.ViolationCount,
                Endpoints = flag.Endpoints,
                CreatedAt = flag.CreatedAt,
                LastViolationAt = flag.LastViolationAt
            });

        await foreach (var flag in query.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            yield return flag;
        }
    }
}
