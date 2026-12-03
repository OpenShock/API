namespace OpenShock.API.Models.Response;

public sealed class PublicShareResponse
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string? Slug { get; init; }
    
    public required DateTime CreatedOn { get; init; }
    public DateTime? ExpiresOn { get; init; }
    public required PublicShareAuthor Author { get; init; }

    /// <summary>
    /// Visitors have to enter a password before they can see or control the shockers.
    /// </summary>
    public required bool PasswordProtected { get; init; }

    /// <summary>
    /// The share is password protected and this request did not unlock it: <see cref="Devices"/> is empty.
    /// </summary>
    public required bool PasswordRequired { get; init; }

    public IList<PublicShareDevice> Devices { get; init; } =
        new List<PublicShareDevice>();
}

public sealed class PublicShareAuthor
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required Uri Image { get; init; }

    /// <summary>
    /// The author's profile, only present when they made it public.
    /// </summary>
    public required PublicUserProfileDetails? Profile { get; init; }
}
