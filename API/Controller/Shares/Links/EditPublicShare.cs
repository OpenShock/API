using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Requests;
using OpenShock.API.Models.Response;
using OpenShock.API.Services.DeviceUpdate;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Errors;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Services.RedisPubSub;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Shares.Links;

public sealed partial class ShareLinksController
{
    /// <summary>
    /// Edit the name, expiry and slug of a public share
    /// </summary>
    /// <response code="200">The updated public share</response>
    /// <response code="400">Expiry date in the past or invalid slug</response>
    /// <response code="404">Public share not found or does not belong to you</response>
    /// <response code="409">Slug is already used by another of your public shares</response>
    [HttpPut("{publicShareId}")]
    [ApiVersion(1)]
    [TokenPermission(PermissionType.Publicshares_Edit)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<OwnPublicShareResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)] // PublicShareExpiryDateInPast, SlugInvalid
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // PublicShareNotFound
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)] // SlugTaken
    public async Task<IActionResult> EditPublicShare([FromRoute] Guid publicShareId, [FromBody] PublicShareEdit body, [FromServices] IDeviceUpdateService deviceUpdateService, [FromServices] IRedisPubService redisPubService, CancellationToken cancellationToken)
    {
        if (body.ExpiresOn <= DateTime.UtcNow) return Problem(PublicShareError.PublicShareExpiryDateInPast);

        var share = await _db.PublicShares.FirstOrDefaultAsync(x => x.OwnerId == CurrentUser.Id && x.Id == publicShareId && (x.ExpiresAt == null || x.ExpiresAt > DateTime.UtcNow), cancellationToken);
        if (share is null) return Problem(PublicShareError.PublicShareNotFound);

        var (slug, slugProblem) = await PrepareSlug(body.Slug, publicShareId, cancellationToken);
        if (slugProblem is not null) return Problem(slugProblem);

        share.Name = body.Name;
        share.Slug = slug;
        share.ExpiresAt = body.ExpiresOn is null ? null : DateTime.SpecifyKind(body.ExpiresOn.Value, DateTimeKind.Utc);

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException e) when (e.IsUniqueViolation())
        {
            return Problem(PublicShareError.SlugTaken);
        }

        // When the share ends may have moved, and open connections to it hold the old time. Before the push to
        // them, which can fail: announcing cannot.
        await redisPubService.SendAuthorityChanged(AuthorityChange.PublicShare(publicShareId));

        await deviceUpdateService.UpdatePublicShare(publicShareId);
        return Ok(OwnPublicShareResponse.GetFromEf(share));
    }
}
