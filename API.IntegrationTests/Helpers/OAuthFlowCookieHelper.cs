using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenShock.API.OAuth;

namespace OpenShock.API.IntegrationTests.Helpers;

/// <summary>
/// There is no provider to talk to in tests. What the provider round trip leaves behind is the flow cookie, a
/// ticket holding the provider's claims and the properties the flow was started with, so tests mint it the way
/// the callback would.
/// </summary>
public static class OAuthFlowCookieHelper
{
    public static string Mint(WebApplicationFactory factory, string provider, string externalId, string? email = null,
        bool emailVerified = false, OAuthFlow flow = OAuthFlow.LoginOrCreate)
    {
        var options = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(OAuthConstants.FlowScheme);

        List<Claim> claims =
        [
            new(ClaimTypes.NameIdentifier, externalId),
            new(ClaimTypes.Name, "external-" + externalId[..8])
        ];
        if (email is not null) claims.Add(new Claim(ClaimTypes.Email, email));
        if (emailVerified) claims.Add(new Claim(OAuthConstants.ClaimEmailVerified, "true"));

        var properties = new AuthenticationProperties
        {
            IssuedUtc = DateTimeOffset.UtcNow,
            ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(10)
        };
        properties.Items[".AuthScheme"] = provider;
        OAuthUtil.SetOAuthFlow(properties, flow);

        var ticket = new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, provider)), properties, OAuthConstants.FlowScheme);

        return $"{options.Cookie.Name}={options.TicketDataFormat.Protect(ticket)}";
    }
}
