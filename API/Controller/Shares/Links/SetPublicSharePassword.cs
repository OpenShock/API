using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Requests;
using OpenShock.API.Models.Response;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Errors;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Services.RedisPubSub;
using OpenShock.Common.Utils;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Shares.Links;

public sealed partial class ShareLinksController
{
    /// <summary>
    /// Set, change or remove the password of a public share
    /// </summary>
    /// <remarks>
    /// Setting or changing the password disconnects everyone currently using the share; they have to enter the
    /// new one. Removing it keeps them connected.
    /// </remarks>
    /// <response code="200">The updated public share</response>
    /// <response code="404">Public share not found or does not belong to you</response>
    [HttpPut("{publicShareId}/password")]
    [ApiVersion(1)]
    [TokenPermission(PermissionType.Publicshares_Edit)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<OwnPublicShareResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // PublicShareNotFound
    public async Task<IActionResult> SetPublicSharePassword([FromRoute] Guid publicShareId, [FromBody] PublicSharePasswordSet body,
        [FromServices] IRedisPubService redisPubService, CancellationToken cancellationToken)
    {
        var share = await _db.PublicShares.FirstOrDefaultAsync(x => x.OwnerId == CurrentUser.Id && x.Id == publicShareId && (x.ExpiresAt == null || x.ExpiresAt > DateTime.UtcNow), cancellationToken);
        if (share is null) return Problem(PublicShareError.PublicShareNotFound);

        if (body.Password is null)
        {
            // The stamp stays, so connections that got in with the old password are not closed.
            share.PasswordHash = null;
            await _db.SaveChangesAsync(cancellationToken);
            return Ok(OwnPublicShareResponse.GetFromEf(share));
        }

        share.PasswordHash = HashingUtils.HashPassword(body.Password);
        share.PasswordStamp = Guid.CreateVersion7();
        await _db.SaveChangesAsync(cancellationToken);

        await redisPubService.SendAuthorityChanged(AuthorityChange.PublicShare(publicShareId));
        return Ok(OwnPublicShareResponse.GetFromEf(share));
    }
}
