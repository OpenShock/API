using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.Constants;
using OpenShock.Common.OpenShockDb;
using OpenShock.IntegrationTests.Shared;
using static OpenShock.API.IntegrationTests.Helpers.ControlLogHelper;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class ShareLinksTests
{
    private const string Password = "SecurePassword123#";

    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task DeleteShareLink_OtherUser_Returns404()
    {
        var user1 = await CreateUser("sharelinkown");
        var user2 = await CreateUser("sharelinkoth");

        using var client1 = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user1.SessionToken);
        using var client2 = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user2.SessionToken);
        var shareId = await CreateShare(client1, "User1's Share");

        var response = await client2.DeleteAsync($"/1/shares/links/{shareId}");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await Assert.That(await db.PublicShares.AnyAsync(x => x.Id == shareId)).IsTrue();
    }

    [Test]
    public async Task AddShocker_OtherUsersShocker_Returns404()
    {
        var owner = await CreateUser("sharelinkaddown");
        var victim = await CreateUser("sharelinkaddvic");
        var victimShockerId = await CreateShocker(WebApplicationFactory, victim.Id, "Not yours");

        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);
        var shareId = await CreateShare(client, "Grab");

        var response = await client.PostAsync($"/1/shares/links/{shareId}/{victimShockerId}", null);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await Assert.That(await db.PublicShareShockerMappings.AnyAsync(x => x.PublicShareId == shareId)).IsFalse();
    }

    [Test]
    public async Task CreateShareLink_AtLimit_Returns409_ExpiredSharesDoNotCount()
    {
        var user = await CreateUser("sharelinkcap");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            db.PublicShares.AddRange(Enumerable.Range(0, ApiHardLimits.MaxPublicSharesPerUser - 1)
                .Select(i => new PublicShare { Id = Guid.CreateVersion7(), OwnerId = user.Id, Name = $"Share {i}" }));
            db.PublicShares.Add(new PublicShare
            {
                Id = Guid.CreateVersion7(), OwnerId = user.Id, Name = "Expired", ExpiresAt = DateTime.UtcNow.AddMinutes(-1)
            });
            await db.SaveChangesAsync();
        }

        var lastAllowed = await client.PostAsync("/1/shares/links", TestHelper.JsonContent(new { name = "Last" }));
        await Assert.That(lastAllowed.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var overLimit = await client.PostAsync("/1/shares/links", TestHelper.JsonContent(new { name = "Too many" }));
        await Assert.That(overLimit.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
    }

    private Task<AuthenticatedUser> CreateUser(string prefix) =>
        TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix), UniqueNames.Email(prefix), Password);

    private static async Task<Guid> CreateShare(HttpClient client, string name)
    {
        var response = await client.PostAsync("/1/shares/links", TestHelper.JsonContent(new { name }));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("data").GetGuid();
    }
}
