using System.Net;
using Npgsql;
using OpenShock.Common.Options;
using OpenShock.Common.Services.Avatars;
using OpenShock.Common.Utils;
using OpenShock.Internal.Common.Utils;
using StackExchange.Redis;

namespace OpenShock.Common.Extensions;

file sealed class RedisSection
{
    public string? Conn { get; init; }
    public string? User { get; init; }
    public string? Password { get; init; }
    public string? Host { get; init; }
    public string? Port { get; init; }
}

public static class ConfigurationExtensions
{
    public static DatabaseOptions RegisterDatabaseOptions(this WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetRequiredSection("OpenShock:DB").Get<DatabaseOptions>();
        if (options is null) 
            throw new InvalidOperationException("Missing or invalid configuration for OpenShock:DB.");
        
        if (string.IsNullOrEmpty(options.Conn)) throw new InvalidOperationException("Missing or invalid connection string (OpenShock:DB:Conn).");

        // Npgsql names its connection pool after the Application Name, falling back to the connection string
        // with only Password stripped. That name is exported as a metric label, so make sure it is never the
        // connection string (which may hold an SSL Password). It also labels our sessions in pg_stat_activity.
        var applicationName = builder.Environment.ApplicationName;
        options = new DatabaseOptions
        {
            Conn = WithApplicationName(options.Conn, applicationName)!,
            ReadConn = WithApplicationName(options.ReadConn, applicationName),
            MigrationConn = WithApplicationName(options.MigrationConn, applicationName),
            SkipMigration = options.SkipMigration,
            Debug = options.Debug
        };

        builder.Services.AddSingleton(options);
        return options;
    }

    private static string? WithApplicationName(string? connectionString, string applicationName)
    {
        if (string.IsNullOrEmpty(connectionString)) return connectionString;

        var connBuilder = new NpgsqlConnectionStringBuilder(connectionString);
        if (!string.IsNullOrEmpty(connBuilder.ApplicationName)) return connectionString;

        connBuilder.ApplicationName = applicationName;
        return connBuilder.ConnectionString;
    }

    public static ConfigurationOptions RegisterRedisOptions(this WebApplicationBuilder builder)
    {
        var section = builder.Configuration.GetRequiredSection("OpenShock:Redis").Get<RedisSection>();
        if (section is null) 
            throw new InvalidOperationException("Missing or invalid configuration for OpenShock:Redis.");

        ConfigurationOptions options;

        if (!string.IsNullOrEmpty(section.Conn))
        {
            options = ConfigurationOptions.Parse(section.Conn);
        }
        else
        {
            if (string.IsNullOrEmpty(section.Host)) throw new InvalidOperationException("Redis Host field is required if no connectionstring is specified (OpenShock:Redis:Host).");

            // Parse port with sane default + validation
            ushort port = 6379;
            if (!string.IsNullOrWhiteSpace(section.Port))
            {
                if (!ushort.TryParse(section.Port, out port) || port == 0)
                    throw new InvalidOperationException("Redis Port must be a number between 1 and 65535 (OpenShock:Redis:Port).");
            }

            options = new ConfigurationOptions
            {
                User = section.User ?? string.Empty,
                Password = section.Password ?? string.Empty,
                Ssl = false,
                EndPoints = { { section.Host, port } },
            };
        }

        // Sensible defaults (adjust to taste)
        options.AbortOnConnectFail = true;

        builder.Services.AddSingleton(options);
        return options;
    }

    public static MetricsOptions RegisterMetricsOptions(this WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection("OpenShock:Metrics").Get<MetricsOptions>();

        options = new MetricsOptions
        {
            AllowedNetworks = options?.AllowedNetworks.Count is > 0 ? options.AllowedNetworks : TrustedProxiesFetcher.PrivateNetworks
        };

        builder.Services.AddSingleton(options);
        return options;
    }

    public static GeoOptions RegisterGeoOptions(this WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection(GeoOptions.SectionName).Get<GeoOptions>() ?? new GeoOptions();
        builder.Services.AddSingleton(options);
        return options;
    }

    public static AccountOptions RegisterAccountOptions(this WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection("OpenShock:Account").Get<AccountOptions>()
                      ?? new AccountOptions();

        builder.Services.AddSingleton(options);
        return options;
    }

    public static MailOptions RegisterMailOptions(this WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetRequiredSection(MailOptions.SectionName).Get<MailOptions>();
        if (options is null)
            throw new InvalidOperationException($"Missing or invalid configuration for {MailOptions.SectionName}.");

        builder.Services.AddSingleton(options);
        return options;
    }

    /// <summary>
    /// Reads where avatars are kept and served from (<see cref="AvatarOptions"/>), points
    /// <see cref="UserImageUrls"/> at it and registers the <see cref="IAvatarStorage"/>. All of it is
    /// optional: a host without the section links to no avatars and stores nothing.
    /// </summary>
    public static AvatarOptions RegisterAvatarOptions(this WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection(AvatarOptions.SectionName).Get<AvatarOptions>() ?? new AvatarOptions();

        if (options.PublicBaseUrl is Uri publicBaseUrl)
        {
            if (!publicBaseUrl.IsAbsoluteUri || (publicBaseUrl.Scheme != Uri.UriSchemeHttp && publicBaseUrl.Scheme != Uri.UriSchemeHttps))
                throw new InvalidOperationException($"Avatars PublicBaseUrl must be an absolute http or https URL ({AvatarOptions.SectionName}:PublicBaseUrl).");

            // Object keys are appended to its path, which a query or fragment would swallow.
            if (publicBaseUrl.Query.Length > 0 || publicBaseUrl.Fragment.Length > 0)
                throw new InvalidOperationException($"Avatars PublicBaseUrl must not have a query string or fragment ({AvatarOptions.SectionName}:PublicBaseUrl).");
        }

        // The prefix is the start of an object key and of a URL path: "avatars/", or empty for the bucket's root.
        if (options.KeyPrefix.StartsWith('/') || (options.KeyPrefix.Length > 0 && !options.KeyPrefix.EndsWith('/')))
            throw new InvalidOperationException($"Avatars KeyPrefix must be empty or end with a slash, and must not start with one ({AvatarOptions.SectionName}:KeyPrefix).");

        // It goes into URLs as it is. S3 would take more, but "#" or "?" would end the path there, and the
        // link would no longer be to the object.
        if (options.KeyPrefix.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.')))
            throw new InvalidOperationException($"Avatars KeyPrefix can only contain letters, digits, '-', '_', '.' and '/' ({AvatarOptions.SectionName}:KeyPrefix).");

        // A URL resolves "." and ".." segments away, while to S3 they are part of the key like any other:
        // the link would be to another key than the one written.
        if (options.KeyPrefix.Split('/').Any(segment => segment is "." or ".."))
            throw new InvalidOperationException($"Avatars KeyPrefix must not have '.' or '..' as a path segment ({AvatarOptions.SectionName}:KeyPrefix).");

        if (options.S3 is AvatarS3Options s3)
        {
            // A bucket nothing links to would take uploads that are never shown.
            if (options.PublicBaseUrl is null)
                throw new InvalidOperationException($"Avatars PublicBaseUrl is required when a bucket is configured ({AvatarOptions.SectionName}:PublicBaseUrl).");

            if (s3.ServiceUrl is null || !s3.ServiceUrl.IsAbsoluteUri)
                throw new InvalidOperationException($"Avatars S3 ServiceUrl must be an absolute URL ({AvatarOptions.SectionName}:S3:ServiceUrl).");
            if (string.IsNullOrEmpty(s3.Bucket))
                throw new InvalidOperationException($"Avatars S3 Bucket is required ({AvatarOptions.SectionName}:S3:Bucket).");
            if (string.IsNullOrEmpty(s3.AccessKeyId))
                throw new InvalidOperationException($"Avatars S3 AccessKeyId is required ({AvatarOptions.SectionName}:S3:AccessKeyId).");
            if (string.IsNullOrEmpty(s3.SecretAccessKey))
                throw new InvalidOperationException($"Avatars S3 SecretAccessKey is required ({AvatarOptions.SectionName}:S3:SecretAccessKey).");

            builder.Services.AddSingleton<IAvatarStorage>(_ => new S3AvatarStorage(s3));
        }
        else
        {
            builder.Services.AddSingleton<IAvatarStorage, DisabledAvatarStorage>();
        }

        UserImageUrls.Configure(options.PublicBaseUrl, options.KeyPrefix, options.GravatarEnabled);

        builder.Services.AddSingleton(options);
        return options;
    }

    public static FrontendOptions RegisterFrontendOptions(this WebApplicationBuilder builder)
    {
        var section = builder.Configuration.GetRequiredSection("OpenShock:Frontend");
        
        var options = new FrontendOptions
        {
            AdditionalOrigins = FrontendOptions.ReadAdditionalOrigins(section),
            BaseUrl = section.GetValue<Uri>("BaseUrl") ?? throw new InvalidOperationException("Frontend BaseUrl is required (OpenShock:Frontend:BaseUrl)."),
            ShortUrl = section.GetValue<Uri>("ShortUrl") ?? throw new InvalidOperationException("Frontend ShortUrl is required (OpenShock:Frontend:ShortUrl)."),
            CookieDomains = ParseDomainList(section["CookieDomain"] ?? throw new InvalidOperationException("Frontend CookieDomain is required (OpenShock:Frontend:CookieDomain).")),
        };
        
        if (options.CookieDomains.Count == 0) throw new InvalidOperationException("At least one cookie domain must be configured (OpenShock:Frontend:CookieDomain).");

        // A relative or exotic-scheme URL binds without complaint but makes CookieSecure false, so an
        // unnoticed typo here would quietly downgrade auth cookies. Fail at startup instead.
        RequireHttpUrl(options.BaseUrl, "BaseUrl");
        RequireHttpUrl(options.ShortUrl, "ShortUrl");

        builder.Services.AddSingleton(options);
        return options;

        static void RequireHttpUrl(Uri url, string name)
        {
            if (!url.IsAbsoluteUri)
                throw new InvalidOperationException($"Frontend {name} must be an absolute URL (OpenShock:Frontend:{name}).");

            if (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException($"Frontend {name} must use http or https, got '{url.Scheme}' (OpenShock:Frontend:{name}).");
        }

        static string[] ParseDomainList(string csv)
        {
            var entries = csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            for (var i = 0; i < entries.Length; i++)
            {
                var domain = entries[i];

                // leave localhost alone
                if (string.Equals(domain, "localhost", StringComparison.OrdinalIgnoreCase))
                {
                    entries[i] = "localhost";
                    continue;
                }

                // leave IP addresses alone
                if (IPAddress.TryParse(domain, out _)) continue;
                
                if (!DomainUtils.IsValidDomain(domain))
                    throw new Exception($"Invalid domain: {domain}");

                // normalize FQDN: ensure it starts with a dot
                if (!domain.StartsWith('.'))
                    domain = "." + domain.ToLowerInvariant();

                entries[i] = domain;
            }

            return entries;
        }
    }
}
