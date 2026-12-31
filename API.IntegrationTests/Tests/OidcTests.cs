using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using OpenShock.API.OAuth;
using OpenShock.Common.Options;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class OidcTests
{
    private const string Issuer = "https://id.example.org";
    private const string Email = "user@example.org";

    [Test]
    [Arguments(true, Email, true, "123")]
    [Arguments(false, Email, false, "123")]
    [Arguments(true, "other@example.org", false, "123")]
    [Arguments(true, null, true, "123")]
    [Arguments(true, Email, false, "different")]
    public async Task Callback_OnlyTrustsVerificationForTheSameIdentityAndAddress(bool verified, string? userEmail,
        bool trusted, string subject)
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "test" };
        var provider = new Provider(key, verified, userEmail, subject);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenShock:OAuth2:Oidc:Authority"] = Issuer,
            ["OpenShock:OAuth2:Oidc:ClientId"] = "test",
            ["OpenShock:OAuth2:Oidc:ClientSecret"] = "secret"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        var frontend = new FrontendOptions
        {
            BaseUrl = new Uri("https://app.example.org"), ShortUrl = new Uri("https://app.example.org"), CookieDomains = []
        };
        services.AddSingleton(frontend);
        services.AddAuthentication().AddOpenShockOAuth(config, frontend);
        services.Configure<OpenIdConnectOptions>("oidc", options =>
        {
            options.Configuration = new OpenIdConnectConfiguration
            {
                Issuer = Issuer, AuthorizationEndpoint = Issuer + "/authorize", TokenEndpoint = Issuer + "/token",
                UserInfoEndpoint = userEmail is null ? null : Issuer + "/userinfo", SigningKeys = { key }
            };
            options.BackchannelHttpHandler = provider;
        });
        await using var root = services.BuildServiceProvider();
        var schemes = await root.GetRequiredService<IAuthenticationSchemeProvider>().GetAllOAuthSchemesAsync();
        await Assert.That(schemes).IsEquivalentTo(["oidc"]);

        using var start = root.CreateScope();
        var request = NewContext(start.ServiceProvider);
        await request.ChallengeAsync("oidc", OAuthUtil.StartOAuth("oidc", OAuthFlow.LoginOrCreate).Properties);
        var query = QueryHelpers.ParseQuery(new Uri(request.Response.Headers.Location.ToString()).Query);
        await Assert.That(query["code_challenge_method"].ToString()).IsEqualTo("S256");
        await Assert.That(query["redirect_uri"].ToString()).IsEqualTo("https://api.example.org/oauth/oidc/callback");
        provider.Nonce = query["nonce"].ToString();

        using var finish = root.CreateScope();
        var callback = NewContext(finish.ServiceProvider);
        callback.Request.Path = "/oauth/oidc/callback";
        callback.Request.QueryString = QueryString.Create("state", query["state"].ToString()).Add("code", "test-code");
        callback.Request.Headers.Cookie = string.Join("; ", request.Response.Headers.SetCookie.Select(c => c!.Split(';')[0]));
        var handler = await finish.ServiceProvider.GetRequiredService<IAuthenticationHandlerProvider>()
            .GetHandlerAsync(callback, "oidc");
        await ((IAuthenticationRequestHandler)handler!).HandleRequestAsync();
        if (subject != "123")
        {
            await Assert.That(callback.Response.Headers.Location.ToString()).Contains("oauthFlowNotStarted");
            await Assert.That(callback.Response.Headers.SetCookie.Any(c => c!.StartsWith(OAuthConstants.FlowSecureCookieName))).IsFalse();
            return;
        }
        await Assert.That(callback.Response.Headers.Location.ToString()).IsEqualTo("/1/oauth/oidc/handoff");
        var cookie = root.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(OAuthConstants.FlowScheme);
        var value = callback.Response.Headers.SetCookie.Single(c => c!.StartsWith(cookie.Cookie.Name + "="))!;
        var ticket = cookie.TicketDataFormat.Unprotect(value.Split(';')[0].Split('=')[1])!;
        await Assert.That(ticket.Properties.Items[".AuthScheme"]).IsEqualTo("oidc");
        await Assert.That(OAuthUtil.TryGetOAuthFlow(ticket.Properties, out var flow)).IsTrue();
        await Assert.That(flow).IsEqualTo(OAuthFlow.LoginOrCreate);
        await Assert.That(ticket.Principal.FindFirst(ClaimTypes.Email)?.Value).IsEqualTo(Email);
        await Assert.That(ticket.Principal.FindFirst(OAuthConstants.ClaimDisplayName)?.Value).IsEqualTo("Test User");
        await Assert.That(ticket.Principal.HasClaim(OAuthConstants.ClaimEmailVerified, "true")).IsEqualTo(trusted);
        await Assert.That(ticket.Principal.FindFirst(ClaimTypes.NameIdentifier)?.Value.Length).IsEqualTo(64);
    }

    private static DefaultHttpContext NewContext(IServiceProvider services) => new()
    {
        RequestServices = services, Request = { Scheme = "https", Host = new HostString("api.example.org"), Method = "GET" }
    };

    private sealed class Provider(SecurityKey key, bool verified, string? userEmail, string subject) : HttpMessageHandler
    {
        public string Nonce { get; set; } = "";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/userinfo")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { sub = subject, name = "Test User", email = userEmail, email_verified = verified })
                });

            var jwt = new JwtSecurityToken(Issuer, "test",
                [new Claim("nonce", Nonce), new Claim("sub", "123"), new Claim("email", Email)],
                expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new SigningCredentials(key, SecurityAlgorithms.RsaSha256));
            jwt.Payload["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (userEmail is null)
            {
                jwt.Payload["email_verified"] = verified;
                jwt.Payload["name"] = "Test User";
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { id_token = new JwtSecurityTokenHandler().WriteToken(jwt), access_token = "token", token_type = "Bearer" })
            });
        }
    }
}
