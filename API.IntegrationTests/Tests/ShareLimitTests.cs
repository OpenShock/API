using System.Net;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.Constants;
using OpenShock.Common.OpenShockDb;
using static OpenShock.API.IntegrationTests.Helpers.ControlLogHelper;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class ShareLimitTests
{
    private const string Password = "SecurePassword123#";

    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task LinkShareCode_ShockerAtShareLimit_Returns409()
    {
        var owner = await TestHelper.CreateAndLoginUser(WebApplicationFactory, TestHelper.UniqueUsername("sharecapowner"),
            TestHelper.UniqueEmail("sharecapowner"), Password);
        var recipient = await TestHelper.CreateAndLoginUser(WebApplicationFactory, TestHelper.UniqueUsername("sharecaprecip"),
            TestHelper.UniqueEmail("sharecaprecip"), Password);
        var shockerId = await CreateShocker(WebApplicationFactory, owner.Id, "Popular");
        var shareCodeId = Guid.CreateVersion7();

        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            var users = Enumerable.Range(0, ApiHardLimits.MaxUserSharesPerShocker).Select(_ =>
            {
                var name = TestHelper.UniqueUsername("sharecapfill");
                return new User { Id = Guid.CreateVersion7(), Name = name, Email = $"{name}@test.org", PasswordHash = "x" };
            }).ToArray();
            db.Users.AddRange(users);
            db.UserShares.AddRange(users.Select(u => new UserShare
            {
                SharedWithUserId = u.Id,
                ShockerId = shockerId,
                AllowShock = true,
                AllowVibrate = true,
                AllowSound = true,
                AllowLiveControl = true,
                IsPaused = false
            }));
            db.ShockerShareCodes.Add(new ShockerShareCode
            {
                Id = shareCodeId,
                ShockerId = shockerId,
                AllowShock = true,
                AllowVibrate = true,
                AllowSound = true,
                AllowLiveControl = true,
                IsPaused = false
            });
            await db.SaveChangesAsync();
        }

        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, recipient.SessionToken);
        var response = await client.PostAsync($"/1/shares/code/{shareCodeId}", null);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
    }
}
