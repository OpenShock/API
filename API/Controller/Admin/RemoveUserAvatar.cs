using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using OpenShock.API.Services.Avatars;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.Constants;
using Results = OpenShock.Common.Results;

namespace OpenShock.API.Controller.Admin;

public sealed partial class AdminController
{
    /// <summary>
    /// Removes the avatar a user uploaded, which shows their Gravatar again, or the OpenShock icon if they turned Gravatar off
    /// </summary>
    /// <response code="200">The user has no avatar, whether or not they had one before</response>
    /// <response code="404">Not found</response>
    /// <response code="401">Unauthorized</response>
    [HttpDelete("users/{userId}/avatar")]
    [TrustedOrigin]
    [ApiVersion(1)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RemoveUserAvatar(
        [FromRoute] Guid userId,
        [FromQuery][MaxLength(ApiHardLimits.AuditReasonMaxLength)] string? reason,
        [FromServices] IAvatarService avatarService,
        CancellationToken cancellationToken)
    {
        PedanticallyEnsureAdmin();

        var result = await avatarService.RemoveAvatarAsync(userId, actorId: CurrentUser.Id, reason, cancellationToken);

        return result switch
        {
            Results.Success => Ok(),
            Results.NotFound => NotFound()
        };
    }
}
