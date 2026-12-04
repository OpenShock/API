using Hangfire;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenShock.Common.OpenShockDb;
using OpenShock.Cron.IntegrationTests.Docker;
using OpenShock.Cron.IntegrationTests.Helpers;
using OpenShock.Cron.Jobs;
using OpenShock.Cron.Services.Email.Outbox;
using OpenShock.IntegrationTests.Shared;
using Serilog;
using Serilog.Events;
using TUnit.Core.Interfaces;

namespace OpenShock.Cron.IntegrationTests;

/// <summary>
/// Boots the real Cron host (its <c>Program</c>) against throwaway Postgres / Redis / Mailpit containers, with
/// its background job processing taken out: no Hangfire server (so none of the recurring jobs ever fires) and no
/// listener enqueuing deliveries. Tests seed rows and then run a job themselves, e.g. one pass of the real
/// <see cref="EmailOutboxDeliveryJob"/> through <see cref="RunDeliveryAsync"/>, so nothing races the assertions.
/// </summary>
public sealed class CronApplicationFactory : WebApplicationFactory<Program>, IAsyncInitializer
{
    // Injected so the database is started and migrated before the host boots; the host reads PostgresFixture.ConnectionString.
    [ClassDataSource<PostgresFixture>(Shared = SharedType.PerTestSession)]
    public required PostgresFixture PostgreSql { get; init; }

    [ClassDataSource<RedisFixture>(Shared = SharedType.PerTestSession)]
    public required RedisFixture Redis { get; init; }

    [ClassDataSource<TestMailServer>(Shared = SharedType.PerTestSession)]
    public required TestMailServer Mailpit { get; init; }

    public MailpitHelper CreateMailpitHelper() => new(Mailpit.ApiBaseUrl);

    public IDbContextFactory<OpenShockContext> DbContextFactory =>
        Services.GetRequiredService<IDbContextFactory<OpenShockContext>>();

    public Task InitializeAsync()
    {
        _ = Services; // Boot the Cron host (email dispatcher, templates, db factory, etc.).
        return Task.CompletedTask;
    }

    /// <summary>
    /// Runs one pass of the real delivery job in a fresh DI scope. Deterministic: it returns only
    /// after the batch (claim → dispatch → record outcome) has completed.
    /// </summary>
    public async Task RunDeliveryAsync()
    {
        await using var scope = Services.CreateAsyncScope();
        var job = ActivatorUtilities.CreateInstance<EmailOutboxDeliveryJob>(scope.ServiceProvider);
        await job.Execute();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        var environmentVariables = new Dictionary<string, string>
        {
            { "ASPNETCORE_UNDER_INTEGRATION_TEST", "1" },

            // The shared fixture has already migrated the database
            { "OPENSHOCK__DB__CONN", PostgresFixture.ConnectionString },
            { "OPENSHOCK__DB__SKIPMIGRATION", "true" },
            { "OPENSHOCK__DB__DEBUG", "false" },

            { "OPENSHOCK__REDIS__CONN", Redis.Container.GetConnectionString() },

            { "OPENSHOCK__FRONTEND__BASEURL", "https://openshock.app" },
            { "OPENSHOCK__FRONTEND__SHORTURL", "https://openshock.app" },
            { "OPENSHOCK__FRONTEND__COOKIEDOMAIN", "openshock.app,localhost" },

            { "OPENSHOCK__MAIL__TYPE", "SMTP" },
            { "OPENSHOCK__MAIL__SENDER__EMAIL", "system@openshock.org" },
            { "OPENSHOCK__MAIL__SENDER__NAME", "OpenShock" },
            { "OPENSHOCK__MAIL__SMTP__HOST", Mailpit.SmtpHost },
            { "OPENSHOCK__MAIL__SMTP__PORT", Mailpit.SmtpPort.ToString() },
            { "OPENSHOCK__MAIL__SMTP__ENABLESSL", "false" },
            { "OPENSHOCK__MAIL__SMTP__VERIFYCERTIFICATE", "false" },
        };

        foreach (var envVar in environmentVariables)
        {
            Environment.SetEnvironmentVariable(envVar.Key, envVar.Value);
        }

        builder.ConfigureServices(services =>
        {
            services.AddSerilog(configuration => configuration.WriteTo.Console(LogEventLevel.Warning));
        });

        builder.ConfigureTestServices(RemoveBackgroundProcessing);
    }

    /// <summary>
    /// Removes the Hangfire server and the Redis listener that enqueues deliveries. Without the server the
    /// recurring jobs Program registers stay rows in Hangfire's storage and never run. Fails if either is not
    /// found, so a Hangfire upgrade that registers its server differently cannot silently bring it back.
    /// </summary>
    private static void RemoveBackgroundProcessing(IServiceCollection services)
    {
        // AddHangfireServer registers AddTransient<IHostedService, BackgroundJobServerHostedService>(factory), so
        // the descriptor has no ImplementationType, only a Func<IServiceProvider, BackgroundJobServerHostedService>.
        static bool IsHangfireServer(ServiceDescriptor d) =>
            d.ImplementationFactory?.GetType().GenericTypeArguments is [_, var produced] &&
            produced == typeof(BackgroundJobServerHostedService);

        static bool IsOutboxListener(ServiceDescriptor d) => d.ImplementationType == typeof(EmailOutboxNotificationListener);

        var hostedServices = services.Where(d => d.ServiceType == typeof(IHostedService) && !d.IsKeyedService).ToList();
        var hangfireServers = hostedServices.Where(IsHangfireServer).ToList();
        var listeners = hostedServices.Where(IsOutboxListener).ToList();

        if (hangfireServers.Count != 1 || listeners.Count != 1)
            throw new InvalidOperationException(
                $"Expected one Hangfire server and one outbox listener to remove, found {hangfireServers.Count} and {listeners.Count}");

        foreach (var descriptor in hangfireServers.Concat(listeners))
        {
            services.Remove(descriptor);
        }
    }
}
