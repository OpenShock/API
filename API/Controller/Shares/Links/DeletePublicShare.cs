using OpenShock.API.Services.DeviceUpdate;
using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.Errors;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Models;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Shares.Links;

public sealed partial class ShareLinksController
{
    /// <summary>
    /// Deletes a public share
    /// </summary>
    /// <param name="publicShareId"></param>
    /// <param name="deviceUpdateService"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">Deleted public share</response>
    /// <response code="404">Public share not found or does not belong to you</response>
    [HttpDelete("{publicShareId}")]
    [ApiVersion(1)]
    [TokenPermission(PermissionType.Publicshares_Edit)]
    [ProducesResponseType<LegacyEmptyResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // PublicShareNotFound
    public async Task<IActionResult> DeletePublicShare([FromRoute] Guid publicShareId, [FromServices] IDeviceUpdateService deviceUpdateService, CancellationToken cancellationToken)
    {
        // The service announces the change before the push below. The push can fail, announcing cannot.
        var deleted = await _publicShares.DeleteAsync(publicShareId, CurrentUser, cancellationToken);
        if (!deleted) return Problem(PublicShareError.PublicShareNotFound);

        await deviceUpdateService.UpdatePublicShare(publicShareId);
        return LegacyEmptyOk("Deleted public share");
    }
}
