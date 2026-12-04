using System.Net;
using System.Text.Json;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.IntegrationTests.Shared;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class UsersTests
{
    private const string Password = "SecurePassword123#";

    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    // --- Get Self ---

    [Test]
    public async Task GetSelf_ReturnsCurrentUserInfo()
    {
        var username = UniqueNames.Username("userself");
        var email = UniqueNames.Email("userself");
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, username, email, Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await client.GetAsync("/1/users/self");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var data = doc.RootElement.GetProperty("data");
        await Assert.That(data.GetProperty("id").GetGuid()).IsEqualTo(user.Id);
        await Assert.That(data.GetProperty("name").GetString()).IsEqualTo(username);
        await Assert.That(data.GetProperty("email").GetString()).IsEqualTo(email);
        await Assert.That(data.TryGetProperty("image", out _)).IsTrue();
        await Assert.That(data.TryGetProperty("roles", out _)).IsTrue();
    }

    // --- Lookup by Name ---

    [Test]
    public async Task LookupByName_ReturnsTheNamedUserWithoutTheirEmail_And404ForAnUnknownName()
    {
        var targetName = UniqueNames.Username("lookupme");
        var targetId = await TestHelper.CreateUserInDb(WebApplicationFactory, targetName, UniqueNames.Email("lookupme"), Password);
        var caller = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("lookupcaller"), UniqueNames.Email("lookupcaller"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, caller.SessionToken);

        var response = await client.GetAsync($"/1/users/by-name/{targetName}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        await Assert.That(doc.RootElement.GetProperty("id").GetGuid()).IsEqualTo(targetId);
        await Assert.That(doc.RootElement.GetProperty("name").GetString()).IsEqualTo(targetName);
        await Assert.That(doc.RootElement.TryGetProperty("email", out _)).IsFalse();

        var unknown = await client.GetAsync($"/1/users/by-name/{UniqueNames.Username("nobody")}");
        await Assert.That(unknown.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }
}
