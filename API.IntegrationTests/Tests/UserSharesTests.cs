using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Services.RedisPubSub;
using OpenShock.IntegrationTests.Shared;
using StackExchange.Redis;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class UserSharesTests
{
    private const string Password = "SecurePassword123#";

    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task BulkUpdate_SavesTheShare_AndAnnouncesTheRecipient()
    {
        var owner = await CreateUser("bulkshowner");
        var recipient = await CreateUser("bulkshrecip");
        var shockerId = await ControlLogHelper.CreateShocker(WebApplicationFactory, owner.Id, "Shared");

        Guid deviceId;
        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            deviceId = await db.Shockers.Where(x => x.Id == shockerId).Select(x => x.DeviceId).SingleAsync();
            db.UserShares.Add(new UserShare
            {
                SharedWithUserId = recipient.Id,
                ShockerId = shockerId,
                AllowShock = true,
                AllowVibrate = true,
                AllowSound = true,
                AllowLiveControl = true,
                IsPaused = false
            });
            await db.SaveChangesAsync();
        }

        // Open live control connections only learn of the change through this announcement.
        var announced = await ListenForAuthorityChange(AuthorityChange.UserShare(deviceId, recipient.Id));

        using var ownerClient = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);
        var response = await ownerClient.PatchAsync($"/2/shares/user/{recipient.Id}/shockers", TestHelper.JsonContent(new
        {
            shockers = new[] { shockerId },
            permissions = new { shock = false, vibrate = true, sound = true, live = true },
            limits = new { intensity = 20, duration = 1000 }
        }));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        await announced.WaitAsync(TimeSpan.FromSeconds(10));

        using var visitor = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, recipient.SessionToken);
        var single = $"/1/shockers/{shockerId}/shares/{recipient.Id}";
        var bulk = $"/2/shares/user/{recipient.Id}/shockers";
        var denied = await visitor.PostAsync(single + "/pause", TestHelper.JsonContent(new { pause = true }));
        await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var partial = await ownerClient.PostAsync(bulk + "/pause",
            TestHelper.JsonContent(new { shockers = new[] { shockerId, Guid.NewGuid() }, pause = true }));
        await Assert.That(partial.StatusCode).IsEqualTo(HttpStatusCode.NotFound);

        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            var share = await db.UserShares.AsNoTracking().SingleAsync(x => x.ShockerId == shockerId && x.SharedWithUserId == recipient.Id);
            await Assert.That(share.IsPaused).IsFalse();
            await Assert.That(share.AllowShock).IsFalse();
            await Assert.That(share.MaxIntensity).IsEqualTo((byte?)20);
            await Assert.That(share.MaxDuration).IsEqualTo((ushort?)1000);
        }
        var removed = await visitor.DeleteAsync(single);
        await Assert.That(removed.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    private async Task<Task> ListenForAuthorityChange(AuthorityChange change)
    {
        var subscriber = WebApplicationFactory.Services.GetRequiredService<IConnectionMultiplexer>().GetSubscriber();
        var announced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var log = WebApplicationFactory.Services.GetRequiredService<IAuthorityChangeLog>();
        var from = await log.MarkAsync();
        await subscriber.SubscribeAsync(RedisChannels.AuthorityChanged, (_, _) => _ = Task.Run(async () =>
        {
            var entries = await log.ReadAfterAsync(from, 1000);
            if (entries.Any(entry => entry.Change == change)) announced.TrySetResult();
        }));

        return announced.Task;
    }

    private Task<AuthenticatedUser> CreateUser(string prefix) =>
        TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix), UniqueNames.Email(prefix), Password);
}
