namespace OpenShock.Common.Extensions;

/// <summary>
/// Opts an endpoint out of the host's <c>no-store</c> default; read by the Cache-Control middleware in
/// <see cref="OpenShockMiddlewareHelper"/>.
/// </summary>
public sealed record CacheControlMetadata(string CacheControl);

public static class EndpointConventionBuilderExtensions
{
    /// <summary>
    /// Sends <paramref name="cacheControl"/> on the endpoint's successful responses (200, and the 304 that
    /// revalidates one). Every other response, errors included, keeps the host's <c>no-store</c>.
    /// </summary>
    public static TBuilder WithCacheControl<TBuilder>(this TBuilder builder, string cacheControl)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheControl);

        return builder.WithMetadata(new CacheControlMetadata(cacheControl));
    }
}
