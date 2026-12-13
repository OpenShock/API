using System.Net;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// Every response is <c>Cache-Control: no-store</c>, whatever its status code, except the successful responses of
/// endpoints that opt in with <c>WithCacheControl</c> (the API docs, security.txt).
/// </summary>
public sealed class CacheControlTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task ApiResponse_DefaultsToNoStore()
    {
        using var client = WebApplicationFactory.CreateClient();

        // Reports whether the caller is signed in, so it must never be served from a cache
        var response = await client.GetAsync("/1");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Headers.CacheControl?.NoStore).IsTrue();
    }

    [Test]
    public async Task ErrorResponse_DefaultsToNoStore()
    {
        using var client = WebApplicationFactory.CreateClient();

        var response = await client.GetAsync("/1/users/self");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(response.Headers.CacheControl?.NoStore).IsTrue();
    }

    [Test]
    public async Task UnknownPath_DefaultsToNoStore()
    {
        using var client = WebApplicationFactory.CreateClient();

        var response = await client.GetAsync("/does-not-exist");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(response.Headers.CacheControl?.NoStore).IsTrue();
    }

    [Test]
    [Arguments("/openapi.json")]
    [Arguments("/openapi/frontend.json")]
    [Arguments("/scalar/viewer")]
    public async Task ApiDocs_AreBrieflyCacheable(string url)
    {
        using var client = WebApplicationFactory.CreateClient();

        var response = await client.GetAsync(url);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Headers.CacheControl?.Public).IsTrue();
        await Assert.That(response.Headers.CacheControl?.MaxAge).IsEqualTo(TimeSpan.FromMinutes(5));
    }

    [Test]
    public async Task UnknownOpenApiDocument_IsNoStore()
    {
        using var client = WebApplicationFactory.CreateClient();

        var response = await client.GetAsync("/openapi/does-not-exist.json");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(response.Headers.CacheControl?.NoStore).IsTrue();
        await Assert.That(response.Headers.CacheControl?.Public).IsFalse();
    }

    [Test]
    public async Task ScalarAsset_IsBrieflyCacheableAndRevalidates()
    {
        using var client = WebApplicationFactory.CreateClient();

        var response = await client.GetAsync("/scalar/viewer/scalar.js");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Headers.CacheControl?.Public).IsTrue();
        await Assert.That(response.Headers.CacheControl?.MaxAge).IsEqualTo(TimeSpan.FromMinutes(5));

        var revalidate = new HttpRequestMessage(HttpMethod.Get, "/scalar/viewer/scalar.js");
        revalidate.Headers.IfNoneMatch.Add(response.Headers.ETag!);
        var notModified = await client.SendAsync(revalidate);

        await Assert.That(notModified.StatusCode).IsEqualTo(HttpStatusCode.NotModified);
        await Assert.That(notModified.Headers.CacheControl?.NoStore ?? false).IsFalse();
    }

    [Test]
    public async Task SecurityTxt_IsCacheableForAnHour()
    {
        using var client = WebApplicationFactory.CreateClient(new() { BaseAddress = new Uri("https://api.example.org") });

        var response = await client.GetAsync("/.well-known/security.txt");

        await Assert.That(response.Headers.CacheControl?.Public).IsTrue();
        await Assert.That(response.Headers.CacheControl?.MaxAge).IsEqualTo(TimeSpan.FromHours(1));
        await Assert.That(response.Headers.CacheControl?.NoStore).IsFalse();
    }
}
