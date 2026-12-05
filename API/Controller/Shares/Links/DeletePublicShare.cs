using OpenShock.API.Services.DeviceUpdate;
using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Errors;
using OpenShock.Common.Extensions;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Services.RedisPubSub;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Shares.Links;

public sealed partial class ShareLinksController
{
    /// <summary>
    /// Deletes a public share
    /// </summary>
    /// <param name="publicShareId"></param>
    /// <param name="deviceUpdateService"></param>
    /// <param name="redisPubService"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">Deleted public share</response>
    /// <response code="404">Public share not found or does not belong to you</response>
    [HttpDelete("{publicShareId}")]
    [ApiVersion(1)]
    [TokenPermission(PermissionType.Publicshares_Edit)]
    [ProducesResponseType<LegacyEmptyResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // PublicShareNotFound
    public async Task<IActionResult> DeletePublicShare([FromRoute] Guid publicShareId, [FromServices] IDeviceUpdateService deviceUpdateService, [FromServices] IRedisPubService redisPubService, CancellationToken cancellationToken)
    {
        var result = await _db.PublicShares
            .Where(x => x.Id == publicShareId && (x.ExpiresAt == null || x.ExpiresAt > DateTime.UtcNow))
            .WhereIsUserOrPrivileged(x => x.Owner, CurrentUser)
            .ExecuteDeleteAsync(cancellationToken);

        if (result <= 0) return Problem(PublicShareError.PublicShareNotFound);

        // Before the push to the connections on it, which can fail: announcing cannot.
        await redisPubService.SendAuthorityChanged(AuthorityChange.PublicShare(publicShareId));
        await deviceUpdateService.UpdatePublicShare(publicShareId);
        return LegacyEmptyOk("Deleted public share");
    }
}
