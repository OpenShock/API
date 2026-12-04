using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.OpenShockDb;
using OpenShock.IntegrationTests.Shared;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// Disconnecting a provider must not leave an account with no way to sign in.
/// </summary>
public sealed class OAuthConnectionTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task RemoveOAuthConnection_PasswordlessAccountWithTwo_RemovesOne_ThenKeepsTheLast()
    {
        var user = await CreatePasswordlessUserAsync("oauthtwo", "discord", "google");

        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        await Assert.That((await client.DeleteAsync("/1/account/connections/discord")).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That((await client.DeleteAsync("/1/account/connections/google")).StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That((await client.DeleteAsync("/1/account/connections/discord")).StatusCode).IsEqualTo(HttpStatusCode.NotFound);

        await Assert.That(await GetProvidersAsync(user.Id)).IsEquivalentTo(["google"]);
    }

    [Test]
    public async Task RemoveOAuthConnection_PasswordlessAccountWithTwo_RemovedAtTheSameTime_KeepsOne()
    {
        var user = await CreatePasswordlessUserAsync("oauthrace", "discord", "google");

        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        var responses = await Task.WhenAll(
            client.DeleteAsync("/1/account/connections/discord"),
            client.DeleteAsync("/1/account/connections/google"));

        await Assert.That(responses.Count(r => r.StatusCode == HttpStatusCode.NoContent)).IsEqualTo(1);
        await Assert.That(responses.Count(r => r.StatusCode == HttpStatusCode.Conflict)).IsEqualTo(1);
        await Assert.That((await GetProvidersAsync(user.Id)).Count).IsEqualTo(1);
    }

    [Test]
    public async Task RemoveOAuthConnection_AccountWithPassword_RemovesIt()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("oauthpw"), UniqueNames.Email("oauth-pw"), "OwnerPassword123#");
        await AddOAuthConnectionAsync(user.Id, "discord");

        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        var response = await client.DeleteAsync("/1/account/connections/discord");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(await GetProvidersAsync(user.Id)).IsEmpty();
    }

    private async Task<AuthenticatedUser> CreatePasswordlessUserAsync(string prefix, params string[] providers)
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix), UniqueNames.Email(prefix), "Placeholder123#");
        foreach (var provider in providers) await AddOAuthConnectionAsync(user.Id, provider);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.PasswordHash, (string?)null));

        return user;
    }

    private async Task AddOAuthConnectionAsync(Guid userId, string provider)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        db.UserOAuthConnections.Add(new UserOAuthConnection
        {
            UserId = userId,
            ProviderKey = provider,
            ExternalId = Guid.CreateVersion7().ToString(),
            DisplayName = "external"
        });
        await db.SaveChangesAsync();
    }

    private async Task<List<string>> GetProvidersAsync(Guid userId)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        return await db.UserOAuthConnections.AsNoTracking().Where(c => c.UserId == userId).Select(c => c.ProviderKey).ToListAsync();
    }
}
