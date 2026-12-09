using OpenShock.Common.Extensions;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Utils;

namespace OpenShock.API.Models.Response;

public sealed class LoginV2OkResponse
{
    public required Guid AccountId { get; init; }
    public required string AccountName { get; init; }
    public required string AccountEmail { get; init; }
    public required bool IsVerified { get; init; }
    public required Uri ProfileImage { get; init; }
    public required List<RoleType> AccountRoles { get; init; }

    public static LoginV2OkResponse FromUser(User argUser) => new()
    {
        AccountId = argUser.Id,
        AccountName = argUser.Name,
        AccountEmail = argUser.Email,
        IsVerified = argUser.ActivatedAt is not null,
        ProfileImage = argUser.GetImageUrl(),
        AccountRoles = argUser.Roles
    };

    /// <summary>
    /// A signup whose address still has to be verified. There is no account yet; <see cref="AccountId"/> is
    /// the id the account gets once the mailed code is entered.
    /// </summary>
    public static LoginV2OkResponse FromPendingSignup(PendingSignup pending) => new()
    {
        AccountId = pending.Id,
        AccountName = pending.Username,
        AccountEmail = pending.Email,
        IsVerified = false,
        // Not an account yet, so it has no avatar and has not asked for its Gravatar
        ProfileImage = UserImageUrls.GetUserImageUrl(pending.Id, pending.Email, avatarId: null, useGravatar: false),
        AccountRoles = []
    };
}
