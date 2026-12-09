using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Services.DeviceUpdate;
using OpenShock.Common.Constants;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Errors;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Shares;

public sealed partial class SharesController
{
    /// <summary>
    /// Link a share code to your account
    /// </summary>
    /// <param name="shareCodeId"></param>
    /// <param name="deviceUpdateService"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">Linked share code</response>
    /// <response code="404">Share code not found or does not belong to you</response>
    /// <response code="400">You cannot link your own shocker code / You already have this shocker linked to your account</response>
    /// <response code="500">Error while linking share code to your account</response>
    [HttpPost("code/{shareCodeId}")]
    [ApiVersion(1)]
    [ProducesResponseType<LegacyEmptyResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // ShareCodeNotFound
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)] // CantLinkOwnShareCode, ShockerAlreadyLinked
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)] // ShockerShareLimitReached
    public async Task<IActionResult> LinkShareCode(
        [FromRoute] Guid shareCodeId,
        [FromServices] IDeviceUpdateService deviceUpdateService,
        CancellationToken cancellationToken
    )
    {
        var shareCode = await _db.ShockerShareCodes.Where(x => x.Id == shareCodeId && x.Shocker.Device.Owner.UserDeactivation == null).Select(x => new
        {
            Share = x, x.Shocker.Device.OwnerId, x.Shocker.DeviceId
        }).FirstOrDefaultAsync(cancellationToken);
        if (shareCode is null) return Problem(ShareCodeError.ShareCodeNotFound);
        if (shareCode.OwnerId == CurrentUser.Id) return Problem(ShareCodeError.CantLinkOwnShareCode);
        var alreadyLinked = await _db.UserShares.AnyAsync(x => x.ShockerId == shareCode.Share.ShockerId && x.SharedWithUserId == CurrentUser.Id, cancellationToken);
        if (alreadyLinked)
            return Problem(ShareCodeError.ShockerAlreadyLinked);
        // Lock the shocker row so concurrent links can't both pass the limit
        await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);
        await _db.Database.ExecuteSqlAsync($"SELECT 1 FROM shockers WHERE id = {shareCode.Share.ShockerId} FOR UPDATE", cancellationToken);
        var shareCount = await _db.UserShares.CountAsync(x => x.ShockerId == shareCode.Share.ShockerId, cancellationToken);
        if (shareCount >= ApiHardLimits.MaxUserSharesPerShocker)
            return Problem(ShareError.ShockerShareLimitReached);
        
        _db.UserShares.Add(new UserShare
        {
            SharedWithUserId = CurrentUser.Id,
            ShockerId = shareCode.Share.ShockerId,
            AllowShock = shareCode.Share.AllowShock,
            AllowVibrate = shareCode.Share.AllowVibrate,
            AllowSound = shareCode.Share.AllowSound,
            AllowLiveControl = shareCode.Share.AllowLiveControl,
            MaxIntensity = shareCode.Share.MaxIntensity,
            MaxDuration = shareCode.Share.MaxDuration,
            IsPaused = shareCode.Share.IsPaused
        });
        _db.ShockerShareCodes.Remove(shareCode.Share);

        var savedRows = await _db.SaveChangesAsync(cancellationToken);
        if (savedRows <= 1) throw new Exception("Error while linking share code to your account");
        await tx.CommitAsync(cancellationToken);

        await deviceUpdateService.UpdateDevice(shareCode.OwnerId, shareCode.DeviceId, DeviceUpdateType.ShockerUpdated, CurrentUser.Id);

        return LegacyEmptyOk("Successfully linked share code");
    }
}
