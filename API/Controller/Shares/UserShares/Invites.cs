using System.Linq.Expressions;
using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Requests;
using OpenShock.API.Models.Response;
using OpenShock.API.Services.DeviceUpdate;
using OpenShock.API.Utils;
using OpenShock.Common.Constants;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.Errors;
using OpenShock.Common.Extensions;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Shares.UserShares;

file static class QueryHelper
{
    public static readonly Expression<Func<UserShareInvite, ShareInviteBaseDetails>> SelectShareInvite = x =>
        new ShareInviteBaseDetails
        {
            Id = x.Id,
            CreatedAt = x.CreatedAt,
            Owner = new BasicUserInfo
            {
                Id = x.Owner.Id,
                Name = x.Owner.Name,
                Image = x.Owner.GetImageUrl()
            },
            SharedWith = x.RecipientUser == null
                ? null
                : new BasicUserInfo
                {
                    Id = x.RecipientUser.Id,
                    Name = x.RecipientUser.Name,
                    Image = x.RecipientUser.GetImageUrl()
                },
            Shockers = x.ShockerMappings.Select(y => new ShockerPermLimitPairWithIdAndName
            {
                Id = y.ShockerId,
                Name = y.Shocker.Name,
                Limits = new ShockerLimits
                {
                    Intensity = y.MaxIntensity,
                    Duration = y.MaxDuration
                },
                Permissions = new ShockerPermissions
                {
                    Vibrate = y.AllowVibrate,
                    Sound = y.AllowSound,
                    Shock = y.AllowShock,
                    Live = y.AllowLiveControl
                }
            })
        };
}

public sealed partial class UserSharesController
{
    [HttpGet("invites/outgoing")]
    [ApiVersion(2)]
    [TokenPermission(PermissionType.Usershares_Edit)]
    public IAsyncEnumerable<ShareInviteBaseDetails> GetOutgoingInvitesList()
    {
        return _db.UserShareInvites
            .Where(x => x.OwnerId == CurrentUser.Id)
            .Select(QueryHelper.SelectShareInvite)
            .AsAsyncEnumerable();
    }
    
    [HttpGet("invites/incoming")]
    [ApiVersion(2)]
    [TokenPermission(PermissionType.Usershares_Edit)]
    public IAsyncEnumerable<ShareInviteBaseDetails> GetIncomingInvitesList()
    {
        return _db.UserShareInvites
            .Where(x => x.RecipientUserId == CurrentUser.Id)
            .Select(QueryHelper.SelectShareInvite)
            .AsAsyncEnumerable();
    }
    
    [HttpDelete("invites/outgoing/{inviteId}")]
    [ApiVersion(2)]
    [TokenPermission(PermissionType.Usershares_Edit)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // ShareRequestNotFound
    public async Task<IActionResult> DeleteOutgoingInvite([FromRoute] Guid inviteId, CancellationToken cancellationToken)
    {
        var deletedShareRequest = await _db.UserShareInvites
            .Where(x => x.Id == inviteId && x.OwnerId == CurrentUser.Id).ExecuteDeleteAsync(cancellationToken);
        
        if (deletedShareRequest <= 0) return Problem(ShareError.ShareRequestNotFound);
        
        return Ok();
    }
    
    [HttpDelete("invites/incoming/{inviteId}")]
    [ApiVersion(2)]
    [TokenPermission(PermissionType.Usershares_Edit)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // ShareRequestNotFound
    public async Task<IActionResult> DenyIncomingInvite([FromRoute] Guid inviteId, CancellationToken cancellationToken)
    {
        var deletedShareRequest = await _db.UserShareInvites
            .Where(x => x.Id == inviteId && x.RecipientUserId == CurrentUser.Id).ExecuteDeleteAsync(cancellationToken);
        
        if (deletedShareRequest <= 0) return Problem(ShareError.ShareRequestNotFound);
        
        return Ok();
    }

    /// <summary>
    /// Accept a share request and share the shockers with the current user.
    /// </summary>
    /// <param name="inviteId"></param>
    /// <param name="deviceUpdateService"></param>
    /// <param name="cancellationToken"></param>
    [HttpPost("invites/incoming/{inviteId}")]
    [ApiVersion(2)]
    [TokenPermission(PermissionType.Usershares_Edit)]
    [ProducesResponseType<V2UserSharesListItem>(StatusCodes.Status200OK)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // ShareRequestNotFound
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)] // ShockerShareLimitReached
    public async Task<IActionResult> RedeemInvite([FromRoute] Guid inviteId, [FromServices] IDeviceUpdateService deviceUpdateService, CancellationToken cancellationToken)
    {
        var shareRequest = await _db.UserShareInvites
            .Include(x => x.ShockerMappings).ThenInclude(x => x.Shocker).Include(x => x.Owner)
            .FirstOrDefaultAsync(x => x.Id == inviteId && (x.RecipientUserId == null || x.RecipientUserId == CurrentUser.Id), cancellationToken);
        
        if (shareRequest is null) return Problem(ShareError.ShareRequestNotFound);

        var isShareOwner = shareRequest.OwnerId == CurrentUser.Id;
        if (isShareOwner)
        {
            return Problem(ShareError.ShareRequestCreateCannotShareWithSelf);
        }

        var alreadySharedShockers = await _db.UserShares.Where(x => x.Shocker.Device.Owner.Id == shareRequest.OwnerId && x.SharedWithUserId == CurrentUser.Id).ToListAsync(cancellationToken);

        var newShockerIds = shareRequest.ShockerMappings.Select(x => x.ShockerId)
            .Where(id => alreadySharedShockers.All(x => x.ShockerId != id)).Order().ToArray();

        // Lock the shocker rows (in id order, to avoid deadlocks) so concurrent redeems can't both pass the limit
        await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);
        await _db.Database.ExecuteSqlAsync($"SELECT 1 FROM shockers WHERE id = ANY({newShockerIds}) ORDER BY id FOR UPDATE", cancellationToken);
        var atShareLimit = await _db.UserShares.Where(x => newShockerIds.Contains(x.ShockerId))
            .GroupBy(x => x.ShockerId)
            .AnyAsync(g => g.Count() >= ApiHardLimits.MaxUserSharesPerShocker, cancellationToken);
        if (atShareLimit) return Problem(ShareError.ShockerShareLimitReached);
        
        foreach (var shareInvitationShocker in shareRequest.ShockerMappings)
        {
            var existingShare = alreadySharedShockers.FirstOrDefault(x => x.ShockerId == shareInvitationShocker.ShockerId);
            if (existingShare is not null)
            {
                existingShare.AllowShock = shareInvitationShocker.AllowShock;
                existingShare.AllowVibrate = shareInvitationShocker.AllowVibrate;
                existingShare.AllowSound = shareInvitationShocker.AllowSound;
                existingShare.AllowLiveControl = shareInvitationShocker.AllowLiveControl;
                existingShare.MaxIntensity = shareInvitationShocker.MaxIntensity;
                existingShare.MaxDuration = shareInvitationShocker.MaxDuration;
                // Keep existingShare.IsPaused: redeeming an invite must not lift a pause the owner set on the share
                _db.UserShares.Update(existingShare);

            }
            else
            {
                var newShare = new UserShare
                {
                    SharedWithUserId = CurrentUser.Id,
                    ShockerId = shareInvitationShocker.ShockerId,
                    AllowShock = shareInvitationShocker.AllowShock,
                    AllowVibrate = shareInvitationShocker.AllowVibrate,
                    AllowSound = shareInvitationShocker.AllowSound,
                    AllowLiveControl = shareInvitationShocker.AllowLiveControl,
                    MaxIntensity = shareInvitationShocker.MaxIntensity,
                    MaxDuration = shareInvitationShocker.MaxDuration,
                    IsPaused = shareInvitationShocker.IsPaused
                };
                
                _db.UserShares.Add(newShare);
            }
        }
        
        _db.UserShareInvites.Remove(shareRequest);
        
        var savedRows = await _db.SaveChangesAsync(cancellationToken);
        if (savedRows < 1) throw new Exception("Error while linking share code to your account");
        await tx.CommitAsync(cancellationToken);

        var affectedHubs = shareRequest.ShockerMappings.Select(x => x.Shocker.DeviceId).Distinct();
        foreach (var affectedHub in affectedHubs)
        {
            await deviceUpdateService.UpdateDevice(shareRequest.OwnerId, affectedHub, DeviceUpdateType.ShockerUpdated, CurrentUser.Id);    
        }
        
        var returnObject = new V2UserSharesListItemDto
        {
            Id = shareRequest.OwnerId,
            Email = shareRequest.Owner.Email,
            AvatarId = shareRequest.Owner.AvatarId,
            UseGravatar = shareRequest.Owner.UseGravatar,
            Name = shareRequest.Owner.Name,
            Shares = shareRequest.ShockerMappings.Select(y => new UserShareInfo
            {
                Id = y.Shocker.Id,
                Name = y.Shocker.Name,
                CreatedOn = DateTime.UtcNow,
                Permissions = new ShockerPermissions
                {
                    Sound = y.AllowSound,
                    Vibrate = y.AllowVibrate,
                    Shock = y.AllowShock,
                    Live = y.AllowLiveControl
                },
                Limits = new ShockerLimits
                {
                    Duration = y.MaxDuration,
                    Intensity = y.MaxIntensity
                },
                Paused = UserShareUtils.GetPausedReason(y.IsPaused, y.Shocker.IsPaused)
            })
        };

        
        
        return Ok(returnObject.ToV2UserSharesListItem());
    }
}

public closed class ShareRequestBase
{
    public required Guid Id { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required BasicUserInfo Owner { get; init; }
    public required BasicUserInfo? SharedWith { get; init; }
}

public sealed class ShareInviteBaseItem : ShareRequestBase
{
    public required ShareRequestCounts Counts { get; init; }
    
    public sealed class ShareRequestCounts
    {
        public required int Shockers { get; init; }
    }
}

public sealed class ShareInviteBaseDetails : ShareRequestBase
{
    public required IEnumerable<ShockerPermLimitPairWithIdAndName> Shockers { get; init; }
}
