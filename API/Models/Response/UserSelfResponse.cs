using OpenShock.Common.OpenShockDb;

namespace OpenShock.API.Models.Response;

public sealed class UserSelfResponse
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string Email { get; init; }
    public required Uri Image { get; init; }

    /// <summary>
    /// Whether <see cref="Image"/> is an avatar the user uploaded, which they can remove, rather than their Gravatar or the OpenShock icon.
    /// </summary>
    public required bool HasAvatar { get; init; }

    /// <summary>
    /// Whether the user's Gravatar is shown while they have no avatar, instead of the OpenShock icon. On
    /// unless they turned it off. Has no effect on an instance that has Gravatar turned off, see
    /// <c>isGravatarEnabled</c> of the backend info.
    /// </summary>
    public required bool UseGravatar { get; init; }
    public required List<RoleType> Roles { get; init; }
    public required bool HasPassword { get; init; }
}
