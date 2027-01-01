using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using OpenShock.API.Services;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.Errors;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.API.Controller.Shares.UserShares;

public sealed partial class UserSharesController
{
    [HttpDelete("{userId:guid}/shockers")]
    [ApiVersion(2)]
    [TokenPermission(PermissionType.Usershares_Edit)]
    [ProducesResponseType<RemoveUserSharesResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> BulkRemoveUserShareShockers([FromRoute] Guid userId , [FromBody] [MinLength(1)] Guid[] shockerIds, [FromServices] UserShareService shares, CancellationToken cancellationToken)
    {
        var count = await shares.Revoke(CurrentUser.Id, userId, shockerIds, cancellationToken);
        if (count == 0) return Problem(ShareError.UserShareNotFound);
        return Ok(new RemoveUserSharesResponse { AffectedRecords = count });
    }
}

public sealed class RemoveUserSharesResponse
{
    public required int AffectedRecords { get; init; }
}
