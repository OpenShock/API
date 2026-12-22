namespace OpenShock.API.Options.OAuth;

public sealed class OidcOAuthOptions
{
    public const string SectionName = "OpenShock:OAuth2:Oidc";

    public required string Authority { get; init; }
    public required string ClientId { get; init; }
    public required string ClientSecret { get; init; }
}
