using System.Net;
using System.Text.Json;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.IntegrationTests.Shared;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class SessionsTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task DeleteSession_OwnSession_EndsIt()
    {
        var user = await CreateUser("sessdel");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var selfResponse = await client.GetAsync("/1/sessions/self");
        await Assert.That(selfResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var selfDoc = JsonDocument.Parse(await selfResponse.Content.ReadAsStringAsync());
        var sessionId = selfDoc.RootElement.GetProperty("id").GetGuid();
        await Assert.That(IPAddress.TryParse(selfDoc.RootElement.GetProperty("ip").GetString(), out _)).IsTrue();

        var response = await client.DeleteAsync($"/1/sessions/{sessionId}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var afterwards = await client.GetAsync("/1/sessions/self");
        await Assert.That(afterwards.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task DeleteSession_OfAnotherUser_Returns404AndKeepsIt()
    {
        var victim = await CreateUser("sessvictim");
        var attacker = await CreateUser("sessattacker");
        using var victimClient = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, victim.SessionToken);
        using var attackerClient = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, attacker.SessionToken);

        using var selfDoc = JsonDocument.Parse(await victimClient.GetStringAsync("/1/sessions/self"));
        var victimSessionId = selfDoc.RootElement.GetProperty("id").GetGuid();

        var response = await attackerClient.DeleteAsync($"/1/sessions/{victimSessionId}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var victimAfterwards = await victimClient.GetAsync("/1/sessions/self");
        await Assert.That(victimAfterwards.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    private Task<AuthenticatedUser> CreateUser(string prefix) =>
        TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix), UniqueNames.Email(prefix), "SecurePassword123#");
}
