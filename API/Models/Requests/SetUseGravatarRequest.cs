namespace OpenShock.API.Models.Requests;

public sealed class SetUseGravatarRequest
{
    /// <summary>Whether the user's Gravatar is shown while they have no avatar of their own.</summary>
    public required bool Enabled { get; init; }
}
