namespace OpenShock.API.OAuth;

public static class OAuthConstants
{
    public const string FlowScheme = "OAuthFlowCookie";
    public const string FlowCookieName = ".OpenShock.OAuthFlow";
    public const string FlowSecureCookieName = "__Host-" + FlowCookieName;
    
    public const string DiscordScheme = "discord";
    public const string GitHubScheme  = "github";
    public const string GoogleScheme  = "google";
    public const string TwitterScheme = "twitter";
    public const string OidcScheme = "oidc";
    public static readonly string[] OAuth2Schemes = [DiscordScheme, GitHubScheme, GoogleScheme, TwitterScheme, OidcScheme];
    
    public const string ItemKeyFlowType = ".FlowType";
    
    public const string ClaimEmailVerified = "openshock.oauth.email_verified";
    public const string ClaimDisplayName = "openshock.oauth.display_name";

    // The failure messages OAuthHandler gives a callback without its state, correlation cookie or code.
    // It has no other way to tell them apart from failures that are ours.
    public const string CallbackStateInvalid = "The oauth state was missing or invalid.";
    public const string CallbackCorrelationFailed = "Correlation failed.";
    public const string CallbackCodeMissing = "Code was not found.";
}
