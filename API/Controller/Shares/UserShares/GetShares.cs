using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Response;
using OpenShock.API.Utils;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Utils;
using Z.EntityFramework.Plus;

namespace OpenShock.API.Controller.Shares.UserShares;

internal sealed class V2UserSharesListItemDto
{

    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string Email { get; init; }
    public required Guid? AvatarId { get; init; }
    public required bool UseGravatar { get; init; }
    public required IEnumerable<UserShareInfo> Shares { get; init; }
    
    public V2UserSharesListItem ToV2UserSharesListItem() => new()
    {
        Id = Id,
        Name = Name,
        Image = UserImageUrls.GetUserImageUrl(Id, Email, AvatarId, UseGravatar),
        Shares = Shares
    };
}

public sealed partial class UserSharesController
{
    [HttpGet]
    [ApiVersion(2)]
    [TokenPermission(PermissionType.Usershares_Edit)]
    public async Task<V2UserShares> GetSharesByUsers(CancellationToken cancellationToken)
    {
        var outgoingSharesFuture = _db.UserShares
            .AsNoTracking()
            .Where(x => x.Shocker.Device.OwnerId == CurrentUser.Id)
            .GroupBy(x => x.SharedWithUserId)
            .Select(g => new V2UserSharesListItemDto
            {
                Id = g.Key,
                Email = g.First().SharedWithUser.Email,
                AvatarId = g.First().SharedWithUser.AvatarId,
                UseGravatar = g.First().SharedWithUser.UseGravatar,
                Name = g.First().SharedWithUser.Name,
                Shares = g.Select(y => new UserShareInfo
                    {
                        Id = y.Shocker.Id,
                        Name = y.Shocker.Name,
                        CreatedOn = y.CreatedAt,
                        Permissions = new ShockerPermissions
                        {
                            Vibrate = y.AllowVibrate,
                            Sound = y.AllowSound,
                            Shock = y.AllowShock,
                            Live = y.AllowLiveControl
                        },
                        Limits = new ShockerLimits
                        {
                            Intensity = y.MaxIntensity,
                            Duration = y.MaxDuration
                        },
                        Paused = UserShareUtils.GetPausedReason(y.IsPaused, y.Shocker.IsPaused)
                    })
                    .ToArray()
            })
            .Future();

        var incomingSharesFuture = _db.UserShares
            .AsNoTracking()
            .Where(x => x.SharedWithUserId == CurrentUser.Id && x.SharedWithUser.UserDeactivation == null)
            .GroupBy(x => x.Shocker.Device.OwnerId)
            .Select(g => new V2UserSharesListItemDto
            {
                Id = g.Key,
                Email = g.First().Shocker.Device.Owner.Email,
                AvatarId = g.First().Shocker.Device.Owner.AvatarId,
                UseGravatar = g.First().Shocker.Device.Owner.UseGravatar,
                Name = g.First().Shocker.Device.Owner.Name,
                Shares = g.Select(y => new UserShareInfo
                    {
                        Id = y.Shocker.Id,
                        Name = y.Shocker.Name,
                        CreatedOn = y.CreatedAt,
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
                    .ToArray()
            })
            .Future();

        return new V2UserShares
        {
            Outgoing = (await outgoingSharesFuture.ToArrayAsync(cancellationToken)).Select(x => x.ToV2UserSharesListItem()),
            Incoming = (await incomingSharesFuture.ToArrayAsync(cancellationToken)).Select(x => x.ToV2UserSharesListItem())
        };
    }

    public sealed class V2UserShares
    {
        public required IEnumerable<V2UserSharesListItem> Outgoing { get; init; }
        public required IEnumerable<V2UserSharesListItem> Incoming { get; init; }
    }
}
