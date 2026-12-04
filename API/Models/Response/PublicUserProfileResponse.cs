using OpenShock.Common.Models;

namespace OpenShock.API.Models.Response;

public sealed class PublicUserProfileResponse
{
    public required BasicUserInfo User { get; init; }
    public required PublicUserProfileDetails Profile { get; init; }
    public required PublicUserProfilePublicShare? DefaultPublicShare { get; init; }
}

public sealed class PublicUserProfilePublicShare
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string? Slug { get; init; }
    public required bool PasswordProtected { get; init; }
}

public sealed class PublicUserProfileDetails
{
    public required string? Pronouns { get; init; }
    public required string? Bio { get; init; }
    public required IReadOnlyList<UserProfileSocial> Socials { get; init; }
}
