using OpenShock.Common.Models;

namespace OpenShock.API.Models.Response;

public sealed class OwnUserProfileResponse
{
    public required bool IsPublic { get; init; }
    public required string? Pronouns { get; init; }
    public required string? Bio { get; init; }
    public required IReadOnlyList<UserProfileSocial> Socials { get; init; }
    public required Guid? DefaultPublicShareId { get; init; }
}
