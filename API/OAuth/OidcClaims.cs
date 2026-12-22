using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;

namespace OpenShock.API.OAuth;

internal static class OidcClaims
{
    public static Task TokenValidated(TokenValidatedContext context)
    {
        var token = context.SecurityToken;
        if (string.IsNullOrWhiteSpace(token.Subject) || token.Issuer != context.Options.Authority)
        {
            context.Fail("Unexpected OIDC issuer or missing subject.");
            return Task.CompletedTask;
        }

        // A subject is unique only within its issuer. Keep the pair within the external ID column
        // even for long issuer URLs, and never copy arbitrary provider claims into the flow cookie.
        var key = JsonSerializer.SerializeToUtf8Bytes(new[] { token.Issuer, token.Subject });
        var identity = new ClaimsIdentity(OAuthConstants.OidcScheme);
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, Convert.ToHexString(SHA256.HashData(key))));
        identity.AddClaim(new Claim("sub", token.Subject));
        var claims = context.Principal!;
        AddProfile(identity, claims.FindFirst("preferred_username")?.Value, claims.FindFirst("name")?.Value,
            claims.FindFirst("email")?.Value, token.Payload.TryGetValue("email_verified", out var verified) && verified is true);
        context.Principal = new ClaimsPrincipal(identity);
        return Task.CompletedTask;
    }

    public static Task UserInformationReceived(UserInformationReceivedContext context)
    {
        var user = context.User.RootElement;
        string? Read(string key) => user.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

        var identity = (ClaimsIdentity)context.Principal!.Identity!;
        if (Read("sub") != identity.FindFirst("sub")!.Value)
        {
            context.Fail("OIDC UserInfo subject does not match the ID token.");
            return Task.CompletedTask;
        }

        AddProfile(identity, Read("preferred_username"), Read("name"), Read("email"),
            user.TryGetProperty("email_verified", out var verified) && verified.ValueKind == JsonValueKind.True);
        return Task.CompletedTask;
    }

    private static void AddProfile(ClaimsIdentity identity, string? username, string? name, string? email, bool verified)
    {
        if (!string.IsNullOrWhiteSpace(username) && !identity.HasClaim(c => c.Type == ClaimTypes.Name))
            identity.AddClaim(new Claim(ClaimTypes.Name, username));
        if (!string.IsNullOrWhiteSpace(name) && !identity.HasClaim(c => c.Type == OAuthConstants.ClaimDisplayName))
            identity.AddClaim(new Claim(OAuthConstants.ClaimDisplayName, name));

        // A verification flag from one source must never vouch for a different address from the other.
        if (string.IsNullOrWhiteSpace(email)) return;
        var existing = identity.FindFirst(ClaimTypes.Email);
        if (existing is null)
            identity.AddClaim(new Claim(ClaimTypes.Email, email));
        if (verified && (existing is null || existing.Value == email) && !identity.HasClaim(c => c.Type == OAuthConstants.ClaimEmailVerified))
            identity.AddClaim(new Claim(OAuthConstants.ClaimEmailVerified, "true"));
    }
}
