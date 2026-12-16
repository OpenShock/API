

namespace OpenShock.API.Options.OAuth;

public sealed class GitHubOAuthOptions
{
    public const string SectionName = "OpenShock:OAuth2:GitHub";

    public required string ClientId { get; init; }
    public required string ClientSecret { get; init; }
}
