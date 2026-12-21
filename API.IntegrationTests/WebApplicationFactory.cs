using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using OpenShock.API.IntegrationTests.HttpMessageHandlers;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Hubs;
using OpenShock.Common.Services.Avatars;
using OpenShock.Common.Services.Geo;
using OpenShock.IntegrationTests.Shared;
using Serilog;
using Serilog.Events;
using TUnit.Core.Interfaces;

namespace OpenShock.API.IntegrationTests;

// These tests exercise the API only. The API's job for transactional email is to write the
// EmailOutboxMessage row (and its business row) atomically - it never sends mail. Delivery, token
// minting, and newest-wins coalescing belong to the Cron host and are covered by Cron.IntegrationTests,
// so this factory deliberately boots no Cron host, no SMTP server, and no delivery loop.
public class WebApplicationFactory : WebApplicationFactory<Program>, IAsyncInitializer
{
    // Injected so the database is started and migrated before the host boots; the host reads PostgresFixture.ConnectionString.
    [ClassDataSource<PostgresFixture>(Shared = SharedType.PerTestSession)]
    public required PostgresFixture PostgreSql { get; init; }

    [ClassDataSource<RedisFixture>(Shared = SharedType.PerTestSession)]
    public required RedisFixture Redis { get; init; }

    /// <summary>
    /// The interval of the periodic connection check on this host. It is much longer than any test waits for a
    /// connection to close. A test that expects an announced change to close a connection therefore cannot pass
    /// because of the periodic check. Tests of the periodic check itself use
    /// <see cref="FrequentConnectionCheckWebApplicationFactory"/>.
    /// </summary>
    public virtual TimeSpan ConnectionCheckInterval => TimeSpan.FromMinutes(15);

    // The host boots on first use, and WebApplicationFactory does not lock that. Tests that share this factory
    // and start together could each boot one, leaving Server on one host and Services on another.
    public Task InitializeAsync()
    {
        StartServer();
        return Task.CompletedTask;
    }

    /// <summary>Where this host says avatars are served from. Nothing is.</summary>
    public string AvatarPublicBaseUrl => "https://avatars.openshock.test";

    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        // BCrypt hashing in concurrent tests can starve the thread pool on CI runners,
        // causing in-process requests to queue far beyond the default 100 s timeout.
        client.Timeout = TimeSpan.FromMinutes(5);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // TODO: Find a way to do the following instead of the current implementation
        /*
        builder.ConfigureAppConfiguration((_, configBuilder) =>
        {
            configBuilder.Sources.Clear();
            configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ...
            });
        });
        */
        var environmentVariables = new Dictionary<string, string>
        {
            { "ASPNETCORE_UNDER_INTEGRATION_TEST", "1" },

            { "OPENSHOCK__DB__CONN", PostgresFixture.ConnectionString },
            // PostgresFixture migrates the shared database once per test session. Every factory
            // variant boots its own host against that same database, and concurrent EF migrators
            // corrupt each other, so no host migrates on boot here.
            { "OPENSHOCK__DB__SKIPMIGRATION", "true" },
            { "OPENSHOCK__DB__DEBUG", "false" },

            { "OPENSHOCK__REDIS__CONN", Redis.Container.GetConnectionString() },

            { "OPENSHOCK__FRONTEND__BASEURL", "https://openshock.app" },
            { "OPENSHOCK__FRONTEND__SHORTURL", "https://openshock.app" },
            { "OPENSHOCK__FRONTEND__COOKIEDOMAIN", "openshock.app,localhost" },

            // The API never sends mail; it only reads the type to decide whether accounts wait for an
            // activation email. Any non-None value keeps the normal activation flow under test.
            // MailDisabledWebApplicationFactory covers the None behavior.
            { "OPENSHOCK__MAIL__TYPE", "Smtp" },

            { "OPENSHOCK__TURNSTILE__ENABLED", "true" },
            { "OPENSHOCK__TURNSTILE__SECRETKEY", InterceptedHttpMessageHandler.TurnstileSecretKey },
            { "OPENSHOCK__TURNSTILE__SITEKEY", "turnstile-site-key" },

            // Never contacted: enough for the provider to be offered and for the authorize endpoint to
            // build its redirect. OAuthFlowTests stands in for the provider's answer.
            { "OPENSHOCK__OAUTH2__DISCORD__CLIENTID", "test-discord-client-id" },
            { "OPENSHOCK__OAUTH2__DISCORD__CLIENTSECRET", "test-discord-client-secret" },

            // Never contacted: the bucket is replaced with InMemoryAvatarStorage below. The avatar processor
            // is the real one, built with the API and copied next to it.
            { "OPENSHOCK__AVATARS__PUBLICBASEURL", AvatarPublicBaseUrl },
            { "OPENSHOCK__AVATARS__S3__SERVICEURL", "https://s3.openshock.test" },
            { "OPENSHOCK__AVATARS__S3__BUCKET", "test-bucket" },
            { "OPENSHOCK__AVATARS__S3__ACCESSKEYID", "test-access-key-id" },
            { "OPENSHOCK__AVATARS__S3__SECRETACCESSKEY", "test-secret-access-key" },

            { "OPENSHOCK__LCG__FQDN", "de1-gateway.my-openshock-instance.net" },
            { "OPENSHOCK__LCG__COUNTRYCODE", "DE" },

            { "OPENSHOCK__SECURITYTXT__CONTACT", "mailto:security@example.org,https://example.org/report" },
            { "OPENSHOCK__SECURITYTXT__EXPIRES", "2099-01-01T00:00:00Z" },
            { "OPENSHOCK__SECURITYTXT__POLICY", "https://example.org/policy" }
        };

        foreach (var envVar in environmentVariables)
        {
            Environment.SetEnvironmentVariable(envVar.Key, envVar.Value);
        }

        builder.ConfigureServices(services =>
        {
            services.AddSerilog(configuration =>
            {
                configuration.WriteTo.Console(LogEventLevel.Warning);
            });
        });

        builder.ConfigureTestServices(services =>
        {
            services.AddTransient<HttpMessageHandlerBuilder, InterceptedHttpMessageHandlerBuilder>();

            // No GeoLite2 databases here: requests resolve to nothing unless a test places them with headers
            services.RemoveAll<IIpEnrichmentService>();
            services.AddSingleton<IIpEnrichmentService, HeaderIpEnrichmentService>();

            services.RemoveAll<IAvatarStorage>();
            services.AddSingleton<IAvatarStorage, InMemoryAvatarStorage>();

            // Set the interval of the periodic connection check, see ConnectionCheckInterval.
            services.Configure<ConnectionAuthorityOptions>(options =>
            {
                options.Interval = ConnectionCheckInterval;
                options.LiveControlInterval = ConnectionCheckInterval;
            });
        });
    }
}
