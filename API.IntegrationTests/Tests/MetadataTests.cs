using System.Net;
using System.Text.Json;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.IntegrationTests.Shared;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// <c>GET /1</c> is how the frontend learns how this instance is configured, so its fields are checked against
/// the configuration <see cref="WebApplicationFactory"/> boots with.
/// </summary>
public sealed class MetadataTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task GetMetadata_ReportsInstanceConfiguration()
    {
        using var client = WebApplicationFactory.CreateClient();

        var response = await client.GetAsync("/1");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        await Assert.That(doc.RootElement.GetProperty("message").GetString()).IsEqualTo("OpenShock");

        var data = doc.RootElement.GetProperty("data");
        await Assert.That(new Uri(data.GetProperty("frontendUrl").GetString()!)).IsEqualTo(new Uri("https://openshock.app"));
        await Assert.That(new Uri(data.GetProperty("shortLinkUrl").GetString()!)).IsEqualTo(new Uri("https://openshock.app"));
        await Assert.That(data.GetProperty("turnstileSiteKey").GetString()).IsEqualTo("turnstile-site-key");
        await Assert.That(data.GetProperty("oAuthProviders").EnumerateArray().Select(p => p.GetString()!).ToArray())
            .IsEquivalentTo(["discord"]);
        await Assert.That(data.GetProperty("isMailEnabled").GetBoolean()).IsTrue();
        await Assert.That(data.GetProperty("isUserAuthenticated").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task GetMetadata_WithSession_ReportsUserAuthenticated()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("metadata"), UniqueNames.Email("metadata"), "SecurePassword123#");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        using var doc = JsonDocument.Parse(await client.GetStringAsync("/1"));

        await Assert.That(doc.RootElement.GetProperty("data").GetProperty("isUserAuthenticated").GetBoolean()).IsTrue();
    }
}
