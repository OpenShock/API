using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Requests;
using OpenShock.API.Models.Response;
using OpenShock.API.Services;
using OpenShock.API.Services.DeviceUpdate;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.Errors;
using OpenShock.Common.Extensions;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Shockers;

public sealed partial class ShockerController
{
    /// <summary>
    /// Get all user shares for a shocker
    /// </summary>
    /// <param name="shockerId">Id of the shocker</param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">OK</response>
    /// <response code="404">The shocker does not exist or you do not have access to it.</response>
    [HttpGet("{shockerId}/shares")]
    [ApiVersion(1)]
    [ProducesResponseType<LegacyDataResponse<ShareInfo[]>>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // ShockerNotFound    
    public async Task<IActionResult> GetUserShares([FromRoute] Guid shockerId, CancellationToken cancellationToken)
    {
        var owns = await _db.Shockers.AnyAsync(x => x.Device.OwnerId == CurrentUser.Id && x.Id == shockerId, cancellationToken);
        if (!owns) return Problem(ShockerError.ShockerNotFound);

        var shares = _db.UserShares
            .Where(x => x.ShockerId == shockerId && x.Shocker.Device.OwnerId == CurrentUser.Id)
            .Select(x =>
                new ShareInfo
                {
                    Paused = x.IsPaused,
                    SharedWith = new BasicUserInfo
                    {
                        Name = x.SharedWithUser.Name,
                        Id = x.SharedWithUserId,
                        Image = x.SharedWithUser.GetImageUrl()
                    },
                    CreatedOn = x.CreatedAt,
                    Permissions = new ShockerPermissions
                    {
                        Vibrate = x.AllowVibrate,
                        Sound = x.AllowSound,
                        Shock = x.AllowShock,
                        Live = x.AllowLiveControl
                    },
                    Limits = new ShockerLimits
                    {
                        Intensity = x.MaxIntensity,
                        Duration = x.MaxDuration
                    }
                }
            )
            .AsAsyncEnumerable();

        return LegacyDataOk(shares);
    }

    /// <summary>
    /// List all share codes for a shocker
    /// </summary>
    /// <param name="shockerId"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">OK</response>
    [HttpGet("{shockerId}/shareCodes")]
    [ApiVersion(1)]
    [TokenPermission(PermissionType.Usershares_Edit)]
    [ProducesResponseType<LegacyDataResponse<ShareCodeInfo[]>>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // ShockerNotFound    
    public async Task<IActionResult> ShockerShareCodeList([FromRoute] Guid shockerId, CancellationToken cancellationToken)
    {
        var owns = await _db.Shockers.AnyAsync(x => x.Device.OwnerId == CurrentUser.Id && x.Id == shockerId, cancellationToken);
        if (!owns) return Problem(ShockerError.ShockerNotFound);

        var shares = _db.ShockerShareCodes
            .Where(x => x.ShockerId == shockerId && x.Shocker.Device.OwnerId == CurrentUser.Id)
            .Select(x => new ShareCodeInfo
            {
                CreatedOn = x.CreatedAt,
                Id = x.Id
            })
            .AsAsyncEnumerable();

        return LegacyDataOk(shares);
    }

    public sealed class ShareCodeInfo
    {
        public required Guid Id { get; init; }
        public required DateTime CreatedOn { get; init; }
    }

    /// <summary>
    /// Create a share code for a shocker
    /// </summary>
    /// <param name="shockerId"></param>
    /// <param name="body"></param>
    /// <param name="deviceUpdateService"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">The share code was successfully created.</response>
    /// <response code="404">Shocker does not exists or you do not have access to it.</response>
    [HttpPost("{shockerId}/shares")]
    [ApiVersion(1)]
    [TokenPermission(PermissionType.Usershares_Edit)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<LegacyDataResponse<Guid>>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // ShockerNotFound    
    public async Task<IActionResult> ShockerShareCodeCreate(
        [FromRoute] Guid shockerId,
        [FromBody] ShockerPermLimitPair body,
        [FromServices] IDeviceUpdateService deviceUpdateService,
        CancellationToken cancellationToken
    )
    {
        var device = await _db.Shockers.Where(x => x.Device.OwnerId == CurrentUser.Id && x.Id == shockerId)
            .Select(x => x.DeviceId).FirstOrDefaultAsync(cancellationToken);
        if (device == Guid.Empty) return Problem(ShockerError.ShockerNotFound);

        var newCode = new ShockerShareCode
        {
            ShockerId = shockerId,
            AllowShock = body.Permissions.Shock,
            AllowVibrate = body.Permissions.Vibrate,
            AllowSound = body.Permissions.Sound,
            AllowLiveControl = body.Permissions.Live,
            MaxIntensity = body.Limits.Intensity,
            MaxDuration = body.Limits.Duration,
            IsPaused = false
        };
        _db.ShockerShareCodes.Add(newCode);
        await _db.SaveChangesAsync(cancellationToken);

        await deviceUpdateService.NotifyOwner(CurrentUser.Id, device, DeviceUpdateType.ShockerUpdated);

        return LegacyDataOk(newCode.Id);
    }

    /// <summary>
    /// Remove a share for a shocker
    /// </summary>
    /// <param name="shockerId"></param>
    /// <param name="sharedWithUserId"></param>
    /// <param name="shares"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">Successfully removed share code</response>
    /// <response code="404">Share does not exists or device/shocker does not belong to you nor is shared with you</response>
    [HttpDelete("{shockerId}/shares/{sharedWithUserId}")]
    [ApiVersion(1)]
    [TokenPermission(PermissionType.Usershares_Edit)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // ShockerNotFound    
    public async Task<IActionResult> ShockerShareRemove(
        [FromRoute] Guid shockerId,
        [FromRoute] Guid sharedWithUserId,
        [FromServices] UserShareService shares,
        CancellationToken cancellationToken)
    {
        if (await shares.Revoke(CurrentUser.Id, sharedWithUserId, [shockerId], cancellationToken) == 0)
            return Problem(ShockerError.ShockerNotFound);

        return Ok();
    }

    /// <summary>
    /// Update a share for a shocker
    /// </summary>
    /// <param name="shockerId"></param>
    /// <param name="sharedWithUserId"></param>
    /// <param name="body"></param>
    /// <param name="shares"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">Successfully updated share code</response>
    /// <response code="404">The share code does not exist or you do not have access to it.</response>
    [HttpPatch("{shockerId}/shares/{sharedWithUserId}")]
    [ApiVersion(1)]
    [TokenPermission(PermissionType.Usershares_Edit)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // ShockerNotFound
    public async Task<IActionResult> ShockerShareCodeUpdate(
        [FromRoute] Guid shockerId,
        [FromRoute] Guid sharedWithUserId,
        [FromBody] ShockerPermLimitPair body,
        [FromServices] UserShareService shares,
        CancellationToken cancellationToken)
    {
        if (!await shares.Update(CurrentUser.Id, sharedWithUserId, [shockerId], body, cancellationToken))
            return Problem(ShockerError.ShockerNotFound);

        return Ok();
    }

    /// <summary>
    /// Pause/Unpause a share code for a shocker
    /// </summary>
    /// <param name="shockerId"></param>
    /// <param name="sharedWithUserId"></param>
    /// <param name="body"></param>
    /// <param name="shares"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">Successfully updated pause status share</response>
    /// <response code="404">The share code does not exist or you do not have access to it.</response>
    [HttpPost("{shockerId}/shares/{sharedWithUserId}/pause")]
    [ApiVersion(1)]
    [TokenPermission(PermissionType.Usershares_Pause)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<LegacyDataResponse<bool>>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // ShockerNotFound    
    public async Task<IActionResult> ShockerShareCodePause(
        [FromRoute] Guid shockerId,
        [FromRoute] Guid sharedWithUserId,
        [FromBody] PauseRequest body,
        [FromServices] UserShareService shares,
        CancellationToken cancellationToken)
    {
        if (await shares.SetPaused(CurrentUser.Id, sharedWithUserId, [shockerId], body.Pause, cancellationToken) is null)
            return Problem(ShockerError.ShockerNotFound);

        return LegacyDataOk(body.Pause);
    }
}
