using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using OpenShock.API.Models.Requests;
using OpenShock.API.Services;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.Errors;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Shares.UserShares;

public sealed partial class UserSharesController
{
    /// <summary>
    /// Update user shares for a shocker
    /// </summary>
    /// <param name="userId"></param>
    /// <param name="body"></param>
    /// <param name="shares"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">Successfully updated share code</response>
    /// <response code="404">The share code does not exist or you do not have access to it.</response>
    [HttpPatch("{userId:guid}/shockers")]
    [ApiVersion(2)]
    [TokenPermission(PermissionType.Usershares_Edit)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound,
        MediaTypeNames.Application.ProblemJson)] // ShockerNotFound
    public async Task<IActionResult> BulkUserShareShockersUpdate(
        [FromRoute] Guid userId,
        [FromBody] BulkUserShareShockersUpdateRequest body,
        [FromServices] UserShareService shares,
        CancellationToken cancellationToken)
    {
        if (!await shares.Update(CurrentUser.Id, userId, body.Shockers, body, cancellationToken))
            return Problem(ShockerError.ShockerNotFound);
        return Ok();
    }
}

public sealed class BulkUserShareShockersUpdateRequest : ShockerPermLimitPair
{
    public required IReadOnlyList<Guid> Shockers { get; init; }
}
