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
    [HttpPost("{userId:guid}/shockers/pause")]
    [ApiVersion(2)]
    [TokenPermission(PermissionType.Usershares_Pause)]
    [ProducesResponseType<PauseUserShareShockersResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> BulkPauseUserShareShockers(
        [FromRoute] Guid userId,
        [FromBody] PauseUserShareShockersRequest pauseRequest,
        [FromServices] UserShareService shares,
        CancellationToken cancellationToken)
    {
        var states = await shares.SetPaused(CurrentUser.Id, userId, pauseRequest.Shockers, pauseRequest.Pause, cancellationToken);
        if (states is null) return Problem(ShareError.UserShareNotFound);
        return Ok(new PauseUserShareShockersResponse { AffectedRecords = states.Count, PauseStates = states });
    }
}

public sealed class PauseUserShareShockersRequest
{
    [Required, MinLength(1)] public required Guid[] Shockers { get; init; }

    [Required] public required bool Pause { get; init; }
}

public sealed class PauseUserShareShockersResponse
{
    public required int AffectedRecords { get; init; }
    public required IReadOnlyDictionary<Guid, PauseReason> PauseStates { get; init; }
}
