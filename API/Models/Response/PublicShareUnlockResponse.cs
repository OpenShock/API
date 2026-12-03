namespace OpenShock.API.Models.Response;

public sealed class PublicShareUnlockResponse
{
    /// <summary>
    /// Send it in the OpenShockPublicShareUnlock header when loading the share, and as the unlockToken query
    /// parameter when connecting to its hub. Invalid once the password is changed.
    /// </summary>
    public required string Token { get; init; }

    public required DateTime ExpiresOn { get; init; }
}
