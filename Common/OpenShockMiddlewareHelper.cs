using System.Diagnostics;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using OpenShock.Common.Extensions;
using OpenShock.Common.HealthChecks;
using OpenShock.Common.Middleware;
using OpenShock.Common.OpenApi;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Options;
using OpenShock.Common.Redis;
using OpenShock.Internal.Common.Utils;
using Redis.OM;
using Redis.OM.Contracts;
using Scalar.AspNetCore;
using Serilog;
using Serilog.Events;
using ILogger = Microsoft.Extensions.Logging.ILogger;
using IPNetwork = System.Net.IPNetwork;

namespace OpenShock.Common;

public static class OpenShockMiddlewareHelper
{
    public static async Task<IApplicationBuilder> UseCommonOpenShockMiddleware(this WebApplication app, string? pathBase = null,
        bool openApiAudienceDocuments = false)
    {
        // Networks allowed to reach the operational endpoints (metrics, health). Defaults to the
        // private ranges, so in-cluster scrapers and container probes work without configuration.
        var metricsOptions = app.Services.GetRequiredService<MetricsOptions>();
        var internalAllowedIpNetworks = metricsOptions.AllowedNetworks.Select(IPNetwork.Parse).ToArray();

        // Mount the whole app under a path prefix (e.g. "/api" or "/gateway") when configured.
        // This must run before routing so controllers still match at their root-relative routes,
        // and it records Request.PathBase so generated URLs (OAuth redirect_uri, Scalar, ...)
        // include the prefix. The proxy forwards the full path unchanged (no StripPrefix).
        if (!string.IsNullOrWhiteSpace(pathBase))
        {
            app.UsePathBase(NormalizePathBase(pathBase));
        }

        // Built per application instead of shared statically: several hosts starting in the same process
        // (the integration tests) would otherwise add to one KnownIPNetworks list concurrently.
        var forwardedSettings = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.All,
            RequireHeaderSymmetry = false,
            ForwardLimit = null,
            ForwardedForHeaderName = "CF-Connecting-IP"
        };

        foreach (var proxy in await TrustedProxiesFetcher.GetTrustedNetworksAsync())
        {
            forwardedSettings.KnownIPNetworks.Add(proxy);
        }

        app.UseForwardedHeaders(forwardedSettings);

        // Nothing may store a response unless its endpoint opts in with WithCacheControl, and then only a
        // 200 (or the 304 that revalidates one): API responses are per-user and live, and without a header browsers and proxies may apply
        // heuristic caching. This overrides whatever a handler set, so the rule lives in one place. Set on
        // OnStarting so error responses get it too; the exception handler clears the endpoint before it
        // re-executes, so a failed opted-in request falls back to no-store.
        app.Use((context, next) =>
        {
            context.Response.OnStarting(static state =>
            {
                var context = (HttpContext)state;
                var optIn = context.GetEndpoint()?.Metadata.GetMetadata<CacheControlMetadata>();

                context.Response.Headers.CacheControl = optIn is not null && context.Response.StatusCode is StatusCodes.Status200OK or StatusCodes.Status304NotModified
                    ? optIn.CacheControl
                    : "no-store";
                return Task.CompletedTask;
            }, context);

            return next(context);
        });

        // Health is operational data, gated by the same allow-list as /metrics. This runs after
        // UseForwardedHeaders, so a proxied request is judged on its real client IP, and before routing,
        // so a rejected caller cannot even tell the endpoints exist.
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments(HealthCheckPaths.Health)
                && !IsAllowed(context.Connection.RemoteIpAddress, internalAllowedIpNetworks))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await next(context);
        });

        app.UseSerilogRequestLogging(options =>
        {
            // Probes hit the health endpoint every few seconds and would drown the request log, so drop
            // *successful* ones to Verbose. A failing probe is the thing we actually want to see, so it
            // - and every other request - keeps Serilog's own level policy instead of a hand-rolled copy.
            var defaultGetLevel = options.GetLevel;
            options.GetLevel = (context, elapsed, exception) =>
                exception is null
                && context.Response.StatusCode < 400
                && context.Request.Path.StartsWithSegments(HealthCheckPaths.Health)
                    ? LogEventLevel.Verbose
                    : defaultGetLevel(context, elapsed, exception);
        });

        // We will only log request body in development
        if (app.Environment.IsDevelopment())
        {
            // Enable request body buffering. Needed to allow rewinding the body reader,
            // if the body has already been read before.
            // Runs before the request action is executed and body is read.
            app.Use((context, next) =>
            {
                context.Request.EnableBuffering();
                return next.Invoke();
            });
        }
        app.UseExceptionHandler();

        // The gateway may run without frontend settings. In that case only non-credentialed
        // cross-origin requests are supported. Never infer trust from the cookie domain.
        var frontend = app.Configuration.GetSection("OpenShock:Frontend");
        var origins = FrontendOptions.ReadAdditionalOrigins(frontend).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (frontend.GetValue<Uri>("BaseUrl") is { } baseUrl)
            origins.Add(baseUrl.GetLeftPart(UriPartial.Authority));

        bool TrustedFrontend(HttpContext context) => origins.Contains(context.Request.Headers.Origin.ToString());

        app.UseWhen(TrustedFrontend, branch => branch.UseCors(policy => policy
            .WithOrigins([.. origins]).AllowCredentials().AllowAnyHeader().AllowAnyMethod()));
        app.UseWhen(context => !TrustedFrontend(context), branch => branch.UseCors(policy => policy
            .AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));
        
        // CORS alone does not stop simple requests or WebSocket handshakes carrying a session.
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            if (request.Headers.ContainsKey("Origin") &&
                request.Cookies.ContainsKey(Constants.AuthConstants.UserSessionCookieName) &&
                !TrustedFrontend(context) &&
                !string.Equals(request.Headers.Origin.ToString(), $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase) &&
                // TLS can terminate at a self-hosted proxy before reaching the application.
                !string.Equals(request.Headers.Origin.ToString(), $"https://{request.Host}", StringComparison.OrdinalIgnoreCase))
            {
                await Errors.AuthorizationError.OriginNotTrusted.WriteAsJsonAsync(context,
                    JsonSerialization.JsonOptions.Default, context.RequestAborted);
                return;
            }

            await next(context);
        });

        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromMinutes(1)
        });
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        
        // Redis
        var redisConnection = app.Services.GetRequiredService<IRedisConnectionProvider>().Connection;

        await redisConnection.CreateIndexAsync(typeof(LoginSession));
        await redisConnection.CreateIndexAsync(typeof(DeviceOnline));
        await redisConnection.CreateIndexAsync(typeof(DevicePair));
        await redisConnection.CreateIndexAsync(typeof(LcgNode));

        // Resolve the X-OpenShock-Automation-Token header (if present) before rate limiting so the
        // rate limiter partition selectors can honor the bypass for this same request.
        app.UseMiddleware<AutomationTokenMiddleware>();

        app.UseRateLimiter();
        
        app.UseOpenTelemetryPrometheusScrapingEndpoint(context =>
        {
            if(context.Request.Path != "/metrics") return false;

            return IsAllowed(context.Connection.RemoteIpAddress, internalAllowedIpNetworks);
        });
        
        // The documents and the viewer change only on deploy, so a short shared cache spares repeat fetches
        // while a new deploy still shows up within minutes
        const string apiDocsCacheControl = "public, max-age=300";

        app.MapOpenApi(OpenShockServiceHelper.OpenApiDocumentPath).WithCacheControl(apiDocsCacheControl);
        // The complete frontend document, which only a host that registered it asks for (see OpenApiAudiences)
        if (openApiAudienceDocuments) app.MapOpenApi(OpenApiAudiences.DocumentPathPattern).WithCacheControl(apiDocsCacheControl);

        app.MapScalarApiReference("/scalar/viewer", options =>
        {
            options
                .WithOpenApiRoutePattern(OpenShockServiceHelper.OpenApiDocumentPath)
                .AddDocument(OpenShockServiceHelper.OpenApiDocumentName, "OpenShock API (SDK)", isDefault: true);

            if (openApiAudienceDocuments)
                options.AddDocument(OpenApiAudiences.FrontendDocumentName, "OpenShock API (complete, frontend)", OpenApiAudiences.DocumentPathPattern);
        }).WithCacheControl(apiDocsCacheControl);
        
        // Reports whether every dependency this host needs to serve is reachable. The LCG gates its
        // self-onlining on the same set, so a probe sees exactly what the gateway acts on.
        app.MapHealthChecks(HealthCheckPaths.Health, new HealthCheckOptions
        {
            // Informational checks fail as Degraded, which still answers 200
            Predicate = registration => registration.Tags.Contains(HealthCheckTags.Ready)
                                        || registration.Tags.Contains(HealthCheckTags.Informational),
            ResponseWriter = WriteHealthReportAsync
        });

        app.MapSecurityTxt();

        app.MapControllers();

        return app;
    }

    /// <summary>
    /// Publishes <c>/.well-known/security.txt</c> (RFC 9116) when <see cref="SecurityTxtOptions"/> is
    /// configured. Unconfigured hosts get no endpoint at all, and an expired file is withheld: the RFC
    /// prefers no file over stale contact information.
    /// </summary>
    private static void MapSecurityTxt(this WebApplication app)
    {
        var options = SecurityTxtOptions.FromConfiguration(app.Configuration);
        if (options is null) return;

        if (options.IsExpired(DateTimeOffset.UtcNow))
        {
            Log.Warning("{Section}:Expires ({Expires}) is in the past, security.txt will not be served until it is renewed",
                SecurityTxtOptions.SectionName, options.Expires);
        }

        app.MapGet(SecurityTxtOptions.Path, (HttpContext context) =>
        {
            if (options.IsExpired(DateTimeOffset.UtcNow)) return Microsoft.AspNetCore.Http.Results.NotFound();

            // The file only speaks for the host root it is served from. Under a path base it is not at
            // the well-known location, so it cannot truthfully name a canonical URL.
            var request = context.Request;
            var canonical = request.PathBase.HasValue || !request.IsHttps
                ? null
                : new Uri($"https://{request.Host.Value}{SecurityTxtOptions.Path}");

            return Microsoft.AspNetCore.Http.Results.Text(options.Render(canonical), "text/plain", Encoding.UTF8);
        }).WithCacheControl("public, max-age=3600").ExcludeFromDescription();
    }

    private static bool IsAllowed(IPAddress? remoteIp, IPNetwork[] allowedNetworks) =>
        remoteIp is not null && allowedNetworks.Any(network => network.Contains(remoteIp));

    /// <summary>
    /// Writes the per-check breakdown instead of the default bare status word, so a failing probe says
    /// which dependency is down. Safe to be this detailed: the endpoint is allow-list gated.
    /// </summary>
    private static Task WriteHealthReportAsync(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json";

        return context.Response.WriteAsJsonAsync(HealthReportResponse.From(report));
    }

    /// <summary>
    /// Normalizes a configured path base into a valid <see cref="PathString"/>: ensures a single
    /// leading slash and strips any trailing slash (so "api", "/api", "/api/" all become "/api").
    /// </summary>
    private static string NormalizePathBase(string pathBase)
    {
        var trimmed = pathBase.Trim().Trim('/');
        return trimmed.Length == 0 ? "/" : "/" + trimmed;
    }

    public static async Task<IApplicationBuilder> ApplyPendingOpenShockMigrations(this IApplicationBuilder app, DatabaseOptions options)
    {
        using var scope = app.ApplicationServices.CreateScope();
        var loggerFactory = scope.ServiceProvider.GetRequiredService<ILoggerFactory>();
        var logger = loggerFactory.CreateLogger("MigrationHelper");

        logger.LogInformation("Running database migrations...");

        // Straight to the primary when MigrationConn is set: migrations take session-level locks and must not
        // go through a transaction-mode pooler
        await using var migrationContext = new MigrationOpenShockContext(options.EffectiveMigrationConn, options.Debug, loggerFactory);

        // Migrations can rewrite whole tables, e.g. building control_stats from every control log
        migrationContext.Database.SetCommandTimeout(0); // no timeout

        var databaseCreator = migrationContext.GetService<IRelationalDatabaseCreator>();
        var databaseExists = await databaseCreator.ExistsAsync();
        if (!databaseExists)
        {
            await databaseCreator.CreateAsync();
        }

        await EnsureTimescaleDbAsync(options.EffectiveMigrationConn);

        var pendingMigrations = (await migrationContext.Database.GetPendingMigrationsAsync()).ToArray();
        var stopping = app.ApplicationServices.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None;
        var typeCatalogReloads = new List<Task>(2);

        if (pendingMigrations.Length > 0)
        {
            logger.LogInformation("Found pending migrations, applying [{@Migrations}]", string.Join(", ", pendingMigrations));

            // One at a time, so a slow migration shows up in the logs
            var migrator = migrationContext.GetService<IMigrator>();
            foreach (var migration in pendingMigrations)
            {
                logger.LogInformation("Applying migration {Migration}", migration);
                var stopwatch = Stopwatch.StartNew();
                await migrator.MigrateAsync(migration);
                logger.LogInformation("Applied migration {Migration} in {Elapsed}", migration, stopwatch.Elapsed);
            }

            logger.LogInformation("Applied database migrations... proceeding with startup");

            // A migration may have introduced new Postgres types (e.g. a new enum, or a new value on an
            // existing one). Npgsql snapshots the type catalog (OID -> type) on the runtime data source's
            // first connection and caches it for the process lifetime. Since this pooled data source is
            // distinct from the throwaway migration context above, it can hold a catalog from before the
            // migration ran and fail reading the new type with "DataTypeName '-.-'". Reload it now that the
            // new types exist so this process does not need a restart to see them.
            typeCatalogReloads.Add(ReloadTypeCatalogAsync<OpenShockContext>(app.ApplicationServices, logger, null, stopping));
        }
        else
        {
            logger.LogInformation("No pending migrations found, proceeding with startup");
        }

        // The read path can be an async replica, which replays a migration some time after the primary applied
        // it, whether that was just now or by an earlier start. So this runs on every start, not only after
        // migrating here.
        if (migrationContext.Database.GetMigrations().LastOrDefault() is string lastMigration)
            typeCatalogReloads.Add(ReloadTypeCatalogAsync<OpenShockReadContext>(app.ApplicationServices, logger, lastMigration, stopping));

        try
        {
            // Bounds startup only: on timeout the reloads keep running in the background, a stalled query included
            await Task.WhenAll(typeCatalogReloads).WaitAsync(TimeSpan.FromSeconds(30), stopping);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("Npgsql type catalogs are not reloaded after 30 seconds, continuing startup while they retry " +
                              "in the background; until then reads of a Postgres type a migration added may fail");
        }

        return app;
    }

    /// <summary>
    /// Creates the extension in a transaction that is rolled back: <c>shared_preload_libraries</c> is only readable
    /// by privileged roles, and the extension only reports its license once created.
    /// </summary>
    public static async Task EnsureTimescaleDbAsync(string connectionString)
    {
        const string requirement = "The database requires the TimescaleDB Community edition, installed and listed in shared_preload_libraries.";

        var builder = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        object? license;
        try
        {
            await using var create = new NpgsqlCommand("CREATE EXTENSION IF NOT EXISTS timescaledb", connection, transaction);
            await create.ExecuteNonQueryAsync();

            await using var read = new NpgsqlCommand("SELECT current_setting('timescaledb.license', true)", connection, transaction);
            license = await read.ExecuteScalarAsync();
        }
        catch (PostgresException ex)
        {
            throw new InvalidOperationException($"{requirement} {ex.MessageText}", ex);
        }

        if (license is not "timescale")
        {
            throw new InvalidOperationException(license is string edition
                ? $"{requirement} Found the {edition} edition."
                : $"{requirement} It is not preloaded.");
        }
    }

    /// <summary>
    /// Forces the Npgsql data source of a runtime pooled context (<see cref="OpenShockContext"/> or
    /// <see cref="OpenShockReadContext"/>) to reload its Postgres type catalog, so types (enums) added by a
    /// migration are visible without a process restart. Replication is async, so the read path may not have them
    /// yet: pass <paramref name="waitForMigration"/> to reload only once its instance has replayed that migration.
    /// Retries until it succeeds or <paramref name="stopping"/> fires, instead of settling for a catalog from
    /// before the migration.
    /// </summary>
    private static async Task ReloadTypeCatalogAsync<TContext>(IServiceProvider services, ILogger logger,
        string? waitForMigration, CancellationToken stopping) where TContext : OpenShockContext
    {
        // Hosts built without AddOpenShockDB (the test database fixture) have no runtime contexts to reload
        if (services.GetService<IDbContextFactory<TContext>>() is null) return;

        // Backs off gently: a replica that is not back within moments is likely to take a while longer
        const double retryDelayGrowth = 1.25;
        var maxRetryDelay = TimeSpan.FromSeconds(30);
        var delay = TimeSpan.FromSeconds(1);
        while (true)
        {
            try
            {
                // The check and the reload share one transaction, so a transaction-mode pooler keeps them on one
                // backend: otherwise the check could see a replica that has caught up and the reload read one
                // that has not
                await using var scope = services.CreateAsyncScope();
                var context = scope.ServiceProvider.GetRequiredService<TContext>();
                // The connection is owned by the DbContext and disposed with it; do not dispose it here.
#pragma warning disable IDISP001
                var connection = (NpgsqlConnection)context.Database.GetDbConnection();
#pragma warning restore IDISP001
                await connection.OpenAsync(stopping);
                await using var transaction = await connection.BeginTransactionAsync(stopping);

                var caughtUp = true;
                if (waitForMigration is not null)
                {
                    await using var command = new NpgsqlCommand(
                        "SELECT EXISTS (SELECT 1 FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = @id)",
                        connection, transaction);
                    command.Parameters.AddWithValue("id", waitForMigration);
                    caughtUp = await command.ExecuteScalarAsync(stopping) is true;
                }

                if (caughtUp)
                {
                    await connection.ReloadTypesAsync(stopping);
                    await transaction.CommitAsync(stopping);
                    logger.LogInformation("Reloaded Npgsql type catalog of {Context}", typeof(TContext).Name);
                    return;
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return; // Shutting down
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to reload Npgsql type catalog of {Context}, retrying", typeof(TContext).Name);
            }

            await Task.Delay(delay, stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (stopping.IsCancellationRequested) return;
            delay = TimeSpan.FromTicks(Math.Min((delay * retryDelayGrowth).Ticks, maxRetryDelay.Ticks));
        }
    }

    /// <summary>
    /// Blocks startup until the database schema is up to date (no pending migrations), for hosts that do
    /// <em>not</em> own migrations (e.g. the Cron worker - the API is the sole migrator). This is not just
    /// tidiness: <see cref="OpenShockContext"/> binds Postgres enum types (<c>email_status</c>,
    /// <c>email_type</c>, ...) to CLR enums <em>by name</em>, and Npgsql resolves those names against the
    /// type catalog it loads on the data source's first connection and caches for the life of the process.
    /// If that first connection happens before the migrator has created a newly-added enum, every query
    /// using it fails permanently ("data type name '...' could not be found") until the process restarts.
    /// Waiting here guarantees the schema - and its enum types - exists before anything opens the pooled
    /// context, closing the deploy-time race without this host performing any schema writes of its own.
    /// </summary>
    public static async Task<IApplicationBuilder> WaitForOpenShockSchemaReady(this IApplicationBuilder app,
        DatabaseOptions options, TimeSpan? timeout = null)
    {
        using var scope = app.ApplicationServices.CreateScope();
        var loggerFactory = scope.ServiceProvider.GetRequiredService<ILoggerFactory>();
        var logger = loggerFactory.CreateLogger("SchemaReadyGate");

        // If migrations are skipped (schema is managed out-of-band), there is no migrator to wait for -
        // blocking here would just stall startup until the timeout. Skip the gate, same as the API skips
        // applying migrations under this flag.
        if (options.SkipMigration)
        {
            logger.LogWarning("SkipMigration is set; not waiting for database schema readiness");
            return app;
        }

        logger.LogInformation("Waiting for database schema to be up to date (migrations owned by another host)...");

        // No deadline by default, a migration may legitimately take long, e.g. when run as a separate step
        var waitStart = Stopwatch.GetTimestamp();
        var delay = TimeSpan.FromSeconds(1);
        var maxDelay = TimeSpan.FromSeconds(15);

        while (true)
        {
            try
            {
                await using var migrationContext = new MigrationOpenShockContext(options.Conn, options.Debug, loggerFactory);
                var pending = (await migrationContext.Database.GetPendingMigrationsAsync()).ToArray();
                if (pending.Length == 0)
                {
                    logger.LogInformation("Database schema is up to date; proceeding with startup");
                    return app;
                }

                logger.LogWarning("Schema not ready: {Count} pending migration(s) [{Migrations}] not yet applied by the migrator",
                    pending.Length, string.Join(", ", pending));
            }
            catch (Exception ex)
            {
                // Database not reachable yet, or the migrator is mid-run. Keep waiting rather than crash-looping.
                logger.LogWarning(ex, "Could not determine migration state; will retry");
            }

            if (timeout is not null && Stopwatch.GetElapsedTime(waitStart) >= timeout)
                throw new TimeoutException(
                    "Timed out waiting for the database schema to be brought up to date by the migrator. " +
                    "Ensure the API host (the sole migrator) is running and reachable.");

            await Task.Delay(delay);
            delay = TimeSpan.FromSeconds(Math.Min(maxDelay.TotalSeconds, delay.TotalSeconds * 2));
        }
    }
}
