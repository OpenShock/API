using System.Net.Http.Headers;
using System.Security.Claims;
using OpenShock.API.Services.Signup;
using System.Text.Json;
using AspNet.Security.OAuth.GitHub;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.Connections;
using OpenShock.API.Options.OAuth;
using OpenShock.API.Realtime;
using OpenShock.API.Services.Account;
using OpenShock.API.Services.Avatars;
using OpenShock.API.Services.DeviceUpdate;
using OpenShock.API.Services.LCGNodeProvisioner;
using OpenShock.API.Services.OAuthConnection;
using OpenShock.API.Services.PublicShares;
using OpenShock.API.Services.Token;
using OpenShock.API.Services.Turnstile;
using OpenShock.API.Services.UserService;
using OpenShock.Common;
using OpenShock.Common.Extensions;
using OpenShock.Common.Hubs;
using OpenShock.Common.OpenApi;
using OpenShock.Common.Options;
using OpenShock.Common.Services;
using OpenShock.Common.Services.Device;
using OpenShock.Common.Services.Ota;
using Serilog;
using GitHubUserEmail = OpenShock.API.OAuth.GitHubUserEmail;
using OAuthConstants = OpenShock.API.OAuth.OAuthConstants;

var builder = OpenShockApplication.CreateDefaultBuilder<Program>(args);

var redisOptions = builder.RegisterRedisOptions();
var databaseOptions = builder.RegisterDatabaseOptions();
builder.RegisterMetricsOptions();
var frontendOptions = builder.RegisterFrontendOptions();
builder.RegisterGeoOptions();
builder.RegisterAccountOptions();
// The API never sends mail, but it must know whether anything ever will: with mail disabled there is
// no activation code, so accounts are created on signup instead of waiting for one.
builder.RegisterMailOptions();
var avatarOptions = builder.RegisterAvatarOptions();

builder.Services
    .AddOpenShockMemDB(redisOptions)
    .AddOpenShockDB(databaseOptions)
    .AddOpenShockServices(auth =>
    {
        auth.AddCookie(OAuthConstants.FlowScheme, o => {
            // The flow cookie says which provider identity the browser just signed in with, so it must not be
            // one a sibling subdomain can plant: someone could put their own there and send a visitor through
            // the handoff with it. Over HTTPS it gets the __Host- prefix, which browsers only accept from this
            // exact host, and the unprefixed name is not read at all.
            if (frontendOptions.CookieSecure)
            {
                o.Cookie.Name = OAuthConstants.FlowSecureCookieName;
                o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                o.Cookie.Path = "/";
            }
            else
            {
                o.Cookie.Name = OAuthConstants.FlowCookieName;
            }
            o.ExpireTimeSpan = TimeSpan.FromMinutes(10);
            o.SlidingExpiration = false;
        });
            
        var discordOptions = builder.Configuration.GetSection(DiscordOAuthOptions.SectionName).Get<DiscordOAuthOptions>();
        if (discordOptions is not null)
        {
            auth.AddDiscord(OAuthConstants.DiscordScheme, options => {
                DefaultOptions(options, "discord");
                options.ClientId = discordOptions.ClientId;
                options.ClientSecret = discordOptions.ClientSecret;
                
                options.Scope.Add("email");
                
                options.Prompt = "none";

                options.ClaimActions.MapJsonKey(OAuthConstants.ClaimEmailVerified, "verified");
                options.ClaimActions.MapJsonKey(OAuthConstants.ClaimDisplayName, "global_name");

                options.Validate();
            });
        }
        
        var googleOptions = builder.Configuration.GetSection(GoogleOAuthOptions.SectionName).Get<GoogleOAuthOptions>();
        if (googleOptions is not null)
        {
            auth.AddGoogle(OAuthConstants.GoogleScheme, options => {
                DefaultOptions(options, "google");
                options.ClientId = googleOptions.ClientId;
                options.ClientSecret = googleOptions.ClientSecret;

                // The default Google claim actions don't map email_verified (OIDC userinfo v3). Without it every
                // Google signup is treated as an untrusted email and has to be completed with a mailed code.
                options.ClaimActions.MapJsonKey(OAuthConstants.ClaimEmailVerified, "email_verified");

                options.Validate();
            });
        }
        
        var gitHubOptions = builder.Configuration.GetSection(GitHubOAuthOptions.SectionName).Get<GitHubOAuthOptions>();
        if (gitHubOptions is not null)
        {
            auth.AddGitHub(OAuthConstants.GitHubScheme, options => {
                DefaultOptions(options, "github");
                options.ClientId = gitHubOptions.ClientId;
                options.ClientSecret = gitHubOptions.ClientSecret;

                // /user only carries the email if the user made it public, and doesn't say whether it is verified.
                // The package would fall back to the primary email from /user/emails without checking that either,
                // so we turn its lookup off and read the primary email and its verified flag ourselves.
                options.Scope.Add("user:email");
                options.UserEmailsEndpoint = string.Empty;

                options.ClaimActions.MapJsonKey(OAuthConstants.ClaimDisplayName, "name");
                options.ClaimActions.Remove(ClaimTypes.Email);

                options.Events.OnCreatingTicket = async context =>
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
                    if (primary is null || string.IsNullOrEmpty(primary.Email)) return;

                    identity.AddClaim(new Claim(ClaimTypes.Email, primary.Email, ClaimValueTypes.String, context.Options.ClaimsIssuer));
                    if (primary.Verified)
                        identity.AddClaim(new Claim(OAuthConstants.ClaimEmailVerified, "true", ClaimValueTypes.String, context.Options.ClaimsIssuer));
                };

                options.Validate();
            });
        }

        var twitterOptions = builder.Configuration.GetSection(TwitterOAuthOptions.SectionName).Get<TwitterOAuthOptions>();
        if (twitterOptions is not null)
        {
            auth.AddTwitter(OAuthConstants.TwitterScheme, options => {
                DefaultOptions(options, "twitter");
                options.ClientId = twitterOptions.ClientId;
                options.ClientSecret = twitterOptions.ClientSecret;

                // The package default of tweet.read + users.read covers id/username/name. tweet.read looks
                // redundant for a login, but X's spec requires both for /2/users/me, so it stays.
                // Email needs its own scope and field, and the X app must have "Request email from users"
                // enabled in the developer dashboard - without that the field is silently absent.
                options.Scope.Add("users.email");
                options.UserFields.Add("confirmed_email");

                // The user info payload is wrapped in a "data" object, so these need custom resolvers.
                options.ClaimActions.MapCustomJson(OAuthConstants.ClaimDisplayName, user => GetUserField(user, "name"));
                options.ClaimActions.MapCustomJson(ClaimTypes.Email, user => GetUserField(user, "confirmed_email"));
                // X only ever returns an address it has confirmed itself, so its presence is the verification signal.
                options.ClaimActions.MapCustomJson(OAuthConstants.ClaimEmailVerified, user =>
                    GetUserField(user, "confirmed_email") is null ? null : "true");

                options.Validate();
            });
        }

        return;

        static void DefaultOptions(RemoteAuthenticationOptions options, string provider)
        {
            options.SignInScheme = OAuthConstants.FlowScheme;
            
            options.CallbackPath = $"/oauth/{provider}/callback";
            options.AccessDeniedPath = $"/oauth/{provider}/rejected"; // TODO: Make this do something
                
            options.SaveTokens = false;

            // A callback without the browser's state, correlation cookie or code is a reload, a replay or a scanner,
            // not our fault, so it ends on the frontend's error page instead of a 500. Anything else still throws.
            options.Events.OnRemoteFailure = context =>
            {
                if (context.Failure?.Message is not (OAuthConstants.CallbackStateInvalid or OAuthConstants.CallbackCorrelationFailed or OAuthConstants.CallbackCodeMissing))
                    return Task.CompletedTask;

                var services = context.HttpContext.RequestServices;
                services.GetRequiredService<ILoggerFactory>().CreateLogger("OpenShock.API.OAuth")
                    .LogWarning("Rejected {Provider} OAuth callback: {Reason}", provider, context.Failure.Message);

                var frontendOptions = services.GetRequiredService<FrontendOptions>();
                context.Response.Redirect(new Uri(frontendOptions.BaseUrl, "/oauth/error?error=oauthFlowNotStarted").ToString());
                context.HandleResponse();
                return Task.CompletedTask;
            };
        }

        static string? GetUserField(JsonElement user, string field) =>
            user.TryGetProperty("data", out var data) && data.TryGetProperty(field, out var value)
                ? value.GetString()
                : null;
    })
    .AddOpenShockSignalR(redisOptions);

// XML documentation comments are applied by a source generator that intercepts these calls, so they have to be made here in the host.
// The SDK document (the default, served at /openapi.json) has what third-party clients call; the frontend document has everything.
builder.Services.AddOpenApi(OpenShockServiceHelper.OpenApiDocumentName, OpenApiAudiences.ConfigureSdkDocument);
builder.Services.AddOpenApi(OpenApiAudiences.FrontendDocumentName, OpenApiAudiences.ConfigureFrontendDocument);

builder.Services.AddScoped<IDeviceService, DeviceService>();
builder.Services.AddScoped<IControlSender, ControlSender>();
builder.Services.AddScoped<IOtaService, OtaService>();
builder.Services.AddScoped<IDeviceUpdateService, DeviceUpdateService>();
builder.Services.AddScoped<ISignupService, SignupService>();
builder.Services.AddScoped<IAccountService, AccountService>();
builder.Services.AddScoped<IOAuthConnectionService, OAuthConnectionService>();
builder.Services.AddScoped<IUserService, UserService>();
builder.Services.AddScoped<IApiTokenService, ApiTokenService>();
builder.Services.AddScoped<IPublicShareService, PublicShareService>();
builder.Services.AddScoped<ILCGNodeProvisioner, LCGNodeProvisioner>();
builder.Services.AddSingleton<IAvatarImageProcessor, AvatarProcessorProcess>();
builder.Services.AddScoped<IAvatarService, AvatarService>();

if (avatarOptions.CanServe && !avatarOptions.CanStore)
{
    // The gateway gets by with the URL alone, the API does not: it is the one that takes the uploads.
    throw new InvalidOperationException($"Avatars are configured without a bucket to keep them in ({AvatarOptions.SectionName}:S3).");
}

if (avatarOptions.CanStore && !File.Exists(AvatarProcessorProcess.ResolveExecutablePath(avatarOptions)))
{
    // Better now than on the first upload.
    throw new InvalidOperationException(
        $"Avatars are configured, but the avatar processor was not found at '{AvatarProcessorProcess.ResolveExecutablePath(avatarOptions)}'. " +
        $"Build it from AvatarProcessor/ (cargo build --release), or point {AvatarOptions.SectionName}:ProcessorPath at it.");
}

builder.AddCloudflareTurnstileService();

builder.Services.AddHostedService<RedisSubscriberService>();

var app = builder.Build();

// `migrate` applies pending migrations and exits, for running them as a separate step before a rollout
if (args.Contains("migrate"))
{
    await app.ApplyPendingOpenShockMigrations(databaseOptions);
    return;
}

// Optional path prefix the API is served under (e.g. "/api" when reverse-proxied on a
// shared host). Empty by default -> served at root, unchanged behavior.
var apiPathBase = builder.Configuration.GetValue<string>("OpenShock:Api:PathBase");

await app.UseCommonOpenShockMiddleware(apiPathBase, openApiAudienceDocuments: true);

if (!databaseOptions.SkipMigration)
{
    await app.ApplyPendingOpenShockMigrations(databaseOptions);
}
else
{
    Log.Warning("Skipping possible database migrations...");
}

app.MapHub<UserHub>("/1/hubs/user", options => options.Transports = HttpTransportType.WebSockets);
app.MapHub<PublicShareHub>("/1/hubs/share/link/{id:guid}", options => options.Transports = HttpTransportType.WebSockets);

await app.RunAsync();

// Expose Program class for integrationtests
public partial class Program;
