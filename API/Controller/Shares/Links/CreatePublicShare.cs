using System.Diagnostics;
using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Requests;
using OpenShock.API.Services.PublicShares;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.Constants;
using OpenShock.Common.Errors;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Utils;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Shares.Links;

public sealed partial class ShareLinksController
{
    /// <summary>
    /// Create a new public share
    /// </summary>
    /// <response code="200">The created public share</response>
    /// <response code="409">You have reached the maximum number of public shares</response>
    [HttpPost(Name = "CreatePublicShare")]
    [ApiVersion(1)]
    [TokenPermission(PermissionType.Publicshares_Edit)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<LegacyDataResponse<Guid>>(StatusCodes.Status200OK,  MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)] // PublicShareExpiryDateInPast, SlugInvalid
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)] // TooManyPublicShares, SlugTaken
    public async Task<IActionResult> CreatePublicShare([FromBody] PublicShareCreate body, CancellationToken cancellationToken)
    {
        // Expiry date in the past is not allowed, but null (no expiry) is allowed
        if (body.ExpiresOn <= DateTime.UtcNow)
        {
            return Problem(PublicShareError.PublicShareExpiryDateInPast);
        }

        // Lock the owner row so concurrent creates can't both pass the limit
        await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);
        await _db.Database.ExecuteSqlAsync($"SELECT 1 FROM users WHERE id = {CurrentUser.Id} FOR UPDATE", cancellationToken);

        var activeShares = await _db.PublicShares.CountAsync(x => x.OwnerId == CurrentUser.Id && (x.ExpiresAt == null || x.ExpiresAt > DateTime.UtcNow), cancellationToken);
        if (activeShares >= ApiHardLimits.MaxPublicSharesPerUser) return Problem(PublicShareError.TooManyPublicShares);

        var slugResult = await _publicShares.PrepareSlugAsync(CurrentUser.Id, body.Slug, null, cancellationToken);
        if (slugResult is not PreparedSlug slug)
        {
            return Problem(slugResult switch
            {
                SlugInvalid => PublicShareError.SlugInvalid,
                SlugTaken => PublicShareError.SlugTaken,
                PreparedSlug => throw new UnreachableException()
            });
        }

        var entity = new PublicShare
        {
            OwnerId = CurrentUser.Id,
            Name = body.Name,
            Slug = slug.Value,
            PasswordHash = body.Password is null ? null : HashingUtils.HashPassword(body.Password),
            PasswordStamp = body.Password is null ? null : Guid.CreateVersion7(),
            ExpiresAt = body.ExpiresOn is null ? null : DateTime.SpecifyKind(body.ExpiresOn.Value, DateTimeKind.Utc)
        };
        _db.PublicShares.Add(entity);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException e) when (e.IsUniqueViolation())
        {
            return Problem(PublicShareError.SlugTaken);
        }
        await tx.CommitAsync(cancellationToken);

        return LegacyDataOk(entity.Id);
    }
}
