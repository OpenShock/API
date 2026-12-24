using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using AspNet.Security.OAuth.Discord;
using AspNet.Security.OAuth.GitHub;
using AspNet.Security.OAuth.Twitter;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using OpenShock.API.Options.OAuth;
using OpenShock.Common.Options;

namespace OpenShock.API.OAuth;

public static class OAuthAuthenticationBuilderExtensions
{
    /// <summary>
    /// Adds the OAuth flow cookie and every OAuth provider that has credentials configured.
    /// </summary>
    public static AuthenticationBuilder AddOpenShockOAuth(this AuthenticationBuilder auth, IConfiguration configuration,
        FrontendOptions frontendOptions)
    {
        auth.AddCookie(OAuthConstants.FlowScheme, options => ConfigureFlowCookie(options, frontendOptions));

        var discordOptions = configuration.GetSection(DiscordOAuthOptions.SectionName).Get<DiscordOAuthOptions>();
        if (discordOptions is not null)
            auth.AddDiscord(OAuthConstants.DiscordScheme, options => ConfigureDiscord(options, discordOptions));

        var googleOptions = configuration.GetSection(GoogleOAuthOptions.SectionName).Get<GoogleOAuthOptions>();
        if (googleOptions is not null)
            auth.AddGoogle(OAuthConstants.GoogleScheme, options => ConfigureGoogle(options, googleOptions));

        var gitHubOptions = configuration.GetSection(GitHubOAuthOptions.SectionName).Get<GitHubOAuthOptions>();
        if (gitHubOptions is not null)
            auth.AddGitHub(OAuthConstants.GitHubScheme, options => ConfigureGitHub(options, gitHubOptions));

        var twitterOptions = configuration.GetSection(TwitterOAuthOptions.SectionName).Get<TwitterOAuthOptions>();
        if (twitterOptions is not null)
            auth.AddTwitter(OAuthConstants.TwitterScheme, options => ConfigureTwitter(options, twitterOptions));

        var oidc = configuration.GetSection(OidcOAuthOptions.SectionName).Get<OidcOAuthOptions>();
        if (oidc is not null)
        {
            if (!Uri.TryCreate(oidc.Authority, UriKind.Absolute, out var issuer) || issuer.Scheme != Uri.UriSchemeHttps ||
                issuer.Query.Length != 0 || issuer.Fragment.Length != 0 || issuer.UserInfo.Length != 0 ||
                string.IsNullOrWhiteSpace(oidc.ClientId) || string.IsNullOrWhiteSpace(oidc.ClientSecret))
                throw new InvalidOperationException($"{OidcOAuthOptions.SectionName} requires an HTTPS issuer, ClientId and ClientSecret.");

            auth.AddOpenIdConnect(OAuthConstants.OidcScheme, options => ConfigureOidc(options, oidc));
        }

        return auth;
    }

    private static void ConfigureOidc(OpenIdConnectOptions options, OidcOAuthOptions config)
    {
        DefaultOptions(options, OAuthConstants.OidcScheme);
        options.Authority = config.Authority;
        options.ClientId = config.ClientId;
        options.ClientSecret = config.ClientSecret;
        options.ResponseType = OpenIdConnectResponseType.Code;
        options.ResponseMode = OpenIdConnectResponseMode.Query;
        options.UsePkce = true;
        options.Scope.Add("email");
        options.MapInboundClaims = false;
        options.GetClaimsFromUserInfoEndpoint = true;
        options.ClaimActions.Clear();
        options.RemoteSignOutPath = PathString.Empty;
        options.SignedOutCallbackPath = PathString.Empty;
        options.AccessDeniedPath = PathString.Empty;
        options.Events.OnTokenValidated = OidcClaims.TokenValidated;
        options.Events.OnUserInformationReceived = OidcClaims.UserInformationReceived;
        options.Events.OnRemoteFailure = RedirectFailedCallback;
    }

    private static void ConfigureFlowCookie(
        CookieAuthenticationOptions options,
        FrontendOptions frontendOptions)
    {
        // The flow cookie says which provider identity the browser just signed in with, so it must not be
        // one a sibling subdomain can plant: someone could put their own there and send a visitor through
        // the handoff with it. Over HTTPS it gets the __Host- prefix, which browsers only accept from this
        // exact host, and the unprefixed name is not read at all.
        if (frontendOptions.CookieSecure)
        {
            options.Cookie.Name = OAuthConstants.FlowSecureCookieName;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.Path = "/";
        }
        else
        {
            options.Cookie.Name = OAuthConstants.FlowCookieName;
        }

        options.ExpireTimeSpan = TimeSpan.FromMinutes(10);
        options.SlidingExpiration = false;
    }

    private static void ConfigureDiscord(DiscordAuthenticationOptions options, DiscordOAuthOptions config)
    {
        DefaultOptions(options, "discord");
        options.ClientId = config.ClientId;
        options.ClientSecret = config.ClientSecret;

        options.Scope.Add("email");

        options.Prompt = "none";

        options.ClaimActions.MapJsonKey(OAuthConstants.ClaimEmailVerified, "verified");
        options.ClaimActions.MapJsonKey(OAuthConstants.ClaimDisplayName, "global_name");

        options.Validate();
    }

    private static void ConfigureGoogle(GoogleOptions options, GoogleOAuthOptions config)
    {
        DefaultOptions(options, "google");
        options.ClientId = config.ClientId;
        options.ClientSecret = config.ClientSecret;

        // The default Google claim actions don't map email_verified (OIDC userinfo v3). Without it every
        // Google signup is treated as an untrusted email and has to be completed with a mailed code.
        options.ClaimActions.MapJsonKey(OAuthConstants.ClaimEmailVerified, "email_verified");

        options.Validate();
    }

    private static void ConfigureGitHub(GitHubAuthenticationOptions options, GitHubOAuthOptions config)
    {
        DefaultOptions(options, "github");
        options.ClientId = config.ClientId;
        options.ClientSecret = config.ClientSecret;

        // /user only carries the email if the user made it public, and doesn't say whether it is verified.
        // The package would fall back to the primary email from /user/emails without checking that either,
        // so we turn its lookup off and read the primary email and its verified flag ourselves.
        options.Scope.Add("user:email");
        options.UserEmailsEndpoint = string.Empty;

        options.ClaimActions.MapJsonKey(OAuthConstants.ClaimDisplayName, "name");
        options.ClaimActions.Remove(ClaimTypes.Email);

        options.Events.OnCreatingTicket = AddGitHubPrimaryEmailAsync;

        options.Validate();
    }

    private static async Task AddGitHubPrimaryEmailAsync(OAuthCreatingTicketContext context)
    {
        var identity = context.Identity;
        if (identity is null) return;

        using var request = new HttpRequestMessage(HttpMethod.Get, GitHubAuthenticationDefaults.UserEmailsEndpoint);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.AccessToken);

        using var response = await context.Backchannel.SendAsync(request, context.HttpContext.RequestAborted);
        if (!response.IsSuccessStatusCode) return;

        // GitHub returns every address on the account; only the primary one is the account's email.
        var emails = await response.Content.ReadFromJsonAsync<GitHubUserEmail[]>(context.HttpContext.RequestAborted);
        var primary = emails?.FirstOrDefault(e => e.Primary);
        if (string.IsNullOrEmpty(primary?.Email)) return;

        identity.AddClaim(new Claim(ClaimTypes.Email, primary.Email, ClaimValueTypes.String,
            context.Options.ClaimsIssuer));
        if (primary.Verified)
            identity.AddClaim(new Claim(OAuthConstants.ClaimEmailVerified, "true", ClaimValueTypes.String,
                context.Options.ClaimsIssuer));
    }

    private static void ConfigureTwitter(TwitterAuthenticationOptions options, TwitterOAuthOptions config)
    {
        DefaultOptions(options, "twitter");
        options.ClientId = config.ClientId;
        options.ClientSecret = config.ClientSecret;

        // The package default of tweet.read + users.read covers id/username/name. tweet.read looks
        // redundant for a login, but X's spec requires both for /2/users/me, so it stays.
        // Email needs its own scope and field, and the X app must have "Request email from users"
        // enabled in the developer dashboard - without that the field is silently absent.
        options.Scope.Add("users.email");
        options.UserFields.Add("confirmed_email");

        // The user info payload is wrapped in a "data" object, so these need custom resolvers.
        options.ClaimActions.MapCustomJson(OAuthConstants.ClaimDisplayName, user => GetTwitterUserField(user, "name"));
        options.ClaimActions.MapCustomJson(ClaimTypes.Email, user => GetTwitterUserField(user, "confirmed_email"));
        // X only ever returns an address it has confirmed itself, so its presence is the verification signal.
        options.ClaimActions.MapCustomJson(OAuthConstants.ClaimEmailVerified, user =>
            GetTwitterUserField(user, "confirmed_email") is null ? null : "true");

        options.Validate();
    }

    private static string? GetTwitterUserField(JsonElement user, string field) =>
        user.TryGetProperty("data", out var data) && data.TryGetProperty(field, out var value)
            ? value.GetString()
            : null;

    private static void DefaultOptions(RemoteAuthenticationOptions options, string provider)
    {
        options.SignInScheme = OAuthConstants.FlowScheme;

        options.CallbackPath = $"/oauth/{provider}/callback";
        options.AccessDeniedPath = $"/oauth/{provider}/rejected"; // TODO: Make this do something

        options.SaveTokens = false;

        // A callback without the browser's state, correlation cookie or code is a reload, a replay or a scanner,
        // not our fault, so it ends on the frontend's error page instead of a 500. Anything else still throws.
        options.Events.OnRemoteFailure = context =>
        {
            if (context.Failure?.Message is not (OAuthConstants.CallbackStateInvalid
                or OAuthConstants.CallbackCorrelationFailed or OAuthConstants.CallbackCodeMissing))
                return Task.CompletedTask;

            var services = context.HttpContext.RequestServices;
            services.GetRequiredService<ILoggerFactory>().CreateLogger("OpenShock.API.OAuth")
                .LogWarning(context.Failure, "Rejected {Provider} OAuth callback:", provider);

            return RedirectFailedCallback(context);
        };
    }

    private static Task RedirectFailedCallback(RemoteFailureContext context)
    {
        var frontend = context.HttpContext.RequestServices.GetRequiredService<FrontendOptions>();
        context.Response.Redirect(new Uri(frontend.BaseUrl, "/oauth/error?error=oauthFlowNotStarted").ToString());
        context.HandleResponse();
        return Task.CompletedTask;
    }
}
