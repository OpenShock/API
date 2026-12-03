using OpenShock.Common.Models;

namespace OpenShock.Common.OpenShockDb;

public sealed class UserProfile
{
    public required Guid UserId { get; init; }

    public required bool IsPublic { get; set; }

    public string? Pronouns { get; set; }

    public string? Bio { get; set; }

    public List<UserProfileSocial> Socials { get; set; } = [];

    public Guid? DefaultPublicShareId { get; set; }

    public DateTime CreatedAt { get; init; }

    public DateTime UpdatedAt { get; set; }

    // Navigations
    public User User { get; init; } = null!;
    public PublicShare? DefaultPublicShare { get; init; }
}
