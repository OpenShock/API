using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.Constants;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class HubRevalidationIntervalTests
{
    [ClassDataSource<SlowHubRevalidationWebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required SlowHubRevalidationWebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task Invoke_ManyCallsInARow_ChecksTheApiTokenOncePerInterval()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, TestHelper.UniqueUsername("hubrevalcache"), TestHelper.UniqueEmail("hubrevalcache"), "SecurePassword123#");
        var (tokenId, rawToken) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, user.Id, "hub-revalidate-cached");
        await using var connection = await SignalRUserHubTests.ConnectAsync(WebApplicationFactory, AuthConstants.ApiTokenHeaderName, rawToken);
        await connection.InvokeAsync("Reboot", Guid.CreateVersion7());

        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            await db.ApiTokens.Where(t => t.Id == tokenId).ExecuteDeleteAsync();
        }

        // Within the interval the deleted token is not looked up again, so the call goes through. It would be
        // rejected, and the connection closed, if every call queried the database. Rejection once the interval
        // is over is covered by the fallback tests in SignalRUserHubTests.
        await connection.InvokeAsync("Reboot", Guid.CreateVersion7());
        await Assert.That(connection.State).IsEqualTo(HubConnectionState.Connected);
    }
}
