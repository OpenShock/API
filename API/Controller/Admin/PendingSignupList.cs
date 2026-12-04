using System.ComponentModel.DataAnnotations;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Controller.Admin.DTOs;
using OpenShock.Common.ApiVersioning;

namespace OpenShock.API.Controller.Admin;

public sealed partial class AdminController
{
    /// <summary>
    /// Lists signups whose address is not verified yet, newest first. With <paramref name="match"/>, only
    /// the ones with that email address or username.
    /// </summary>
    /// <remarks>
    /// There is no account for these yet, so they show up nowhere else. Expired ones are included until
    /// the cleanup job removes them.
    /// </remarks>
    [HttpGet("pendingSignups")]
    [ApiVersion(1)]
    public async IAsyncEnumerable<PendingSignupDto> ListPendingSignups(
        [FromQuery(Name = "match")] string? match,
        [FromQuery][Range(1, 500)] int limit = 100,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        PedanticallyEnsureAdmin();

        var query = _db.PendingSignups.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(match))
        {
            match = match.Trim();
            query = query.Where(p => p.Email == match || p.Username == match);
        }

        var signups = query
            .OrderByDescending(p => p.CreatedAt)
            .Take(limit)
            .Select(p => new PendingSignupDto
            {
                Id = p.Id,
                Email = p.Email,
                Username = p.Username,
                OAuthProvider = p.OAuthProviderKey,
                CodeSentAt = p.CodeSentAt,
                FailedAttempts = p.FailedAttempts,
                CreatedByAutomationTokenId = p.CreatedByAutomationTokenId,
                CreatedAt = p.CreatedAt
            })
            .AsAsyncEnumerable();

        await foreach (var signup in signups.WithCancellation(cancellationToken))
        {
            yield return signup;
        }
    }
}
