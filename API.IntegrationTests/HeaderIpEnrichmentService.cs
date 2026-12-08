using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Http;
using OpenShock.Common.Services.Geo;

namespace OpenShock.API.IntegrationTests;

/// <summary>
/// Stands in for the GeoIP lookup in the test host: a request is placed wherever its test-only headers say, and
/// resolves to nothing without them, as production does without GeoLite2 databases. Every caller enriches the
/// address of the request it is handling, so reading that request's headers is equivalent. Only registered by
/// <see cref="WebApplicationFactory"/>; production never looks at these headers.
/// </summary>
public sealed class HeaderIpEnrichmentService : IIpEnrichmentService
{
    /// <summary>Alpha-2 country the request resolves to.</summary>
    public const string CountryHeader = "X-Test-Client-Country";

    /// <summary>Location the request resolves to, as <c>latitude,longitude</c> in invariant culture.</summary>
    public const string LocationHeader = "X-Test-Client-Location";

    private readonly IHttpContextAccessor _httpContextAccessor;

    public HeaderIpEnrichmentService(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public IpEnrichmentData? Enrich(IPAddress ip)
    {
        var headers = _httpContextAccessor.HttpContext?.Request.Headers;
        if (headers is null) return null;

        var countryCode = headers.TryGetValue(CountryHeader, out var country) ? country.ToString() : null;
        var location = headers.TryGetValue(LocationHeader, out var raw) ? ParseLocation(raw.ToString()) : null;

        return countryCode is null && location is null
            ? null
            : new IpEnrichmentData(null, null, null, countryCode, null, location, location is null ? null : 20);
    }

    /// <summary>Places every request <paramref name="client"/> sends; null leaves that part unresolved.</summary>
    public static HttpClient Place(HttpClient client, string? countryCode = null, GeoPoint? location = null)
    {
        if (countryCode is not null) client.DefaultRequestHeaders.Add(CountryHeader, countryCode);
        if (location is GeoPoint point) client.DefaultRequestHeaders.Add(LocationHeader, Format(point));
        return client;
    }

    /// <summary>Places a single request; null leaves that part unresolved.</summary>
    public static HttpRequestMessage Place(HttpRequestMessage request, string? countryCode = null, GeoPoint? location = null)
    {
        if (countryCode is not null) request.Headers.Add(CountryHeader, countryCode);
        if (location is GeoPoint point) request.Headers.Add(LocationHeader, Format(point));
        return request;
    }

    private static string Format(GeoPoint point) =>
        string.Create(CultureInfo.InvariantCulture, $"{point.Latitude},{point.Longitude}");

    private static GeoPoint? ParseLocation(string value)
    {
        var parts = value.Split(',');
        if (parts.Length != 2) throw new FormatException($"{LocationHeader} must be latitude,longitude, got '{value}'");

        return new GeoPoint(
            double.Parse(parts[0], CultureInfo.InvariantCulture),
            double.Parse(parts[1], CultureInfo.InvariantCulture));
    }
}
