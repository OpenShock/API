using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using OpenShock.API.Models.Requests;
using OpenShock.API.Models.Response;
using OpenShock.API.Services.DeviceUpdate;
using OpenShock.API.Services.PublicShares;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.Errors;
using OpenShock.Common.OpenShockDb;
using OpenShock.Internal.Common.Problems;
using Results = OpenShock.Common.Results;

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
    public async Task<IActionResult> EditPublicShare([FromRoute] Guid publicShareId, [FromBody] PublicShareEdit body, [FromServices] IDeviceUpdateService deviceUpdateService, CancellationToken cancellationToken)
    {
        if (body.ExpiresOn <= DateTime.UtcNow) return Problem(PublicShareError.PublicShareExpiryDateInPast);

        // The service announces the change before the push below. The push can fail, announcing cannot.
        var result = await _publicShares.EditAsync(CurrentUser.Id, publicShareId, body.Name, body.Slug, body.ExpiresOn, cancellationToken);
        return result switch
        {
            PublicShare share => await Updated(share),
            Results.NotFound => Problem(PublicShareError.PublicShareNotFound),
            SlugInvalid => Problem(PublicShareError.SlugInvalid),
            SlugTaken => Problem(PublicShareError.SlugTaken)
        };

        async Task<IActionResult> Updated(PublicShare share)
        {
            await deviceUpdateService.UpdatePublicShare(publicShareId);
            return Ok(OwnPublicShareResponse.GetFromEf(share));
        }
    }
}
