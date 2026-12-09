namespace OpenShock.API.Models.Response;

public sealed class AvatarResponse
{
    /// <summary>The image now shown for the user: the avatar they uploaded, their Gravatar, or the OpenShock icon.</summary>
    public required Uri Image { get; init; }
}
