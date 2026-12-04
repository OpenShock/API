using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.Constants;
using OpenShock.Common.OpenShockDb;
using OpenShock.IntegrationTests.Shared;
using static OpenShock.API.IntegrationTests.Helpers.ControlLogHelper;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class ShareCodeTests
{
    private const string Password = "SecurePassword123#";

    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task LinkShareCode_CopiesPermissionsLimitsAndPause_AndConsumesTheCode()
    {
        var owner = await CreateUser("sharecodeowner");
        var recipient = await CreateUser("sharecoderecip");
        var shockerId = await CreateShocker(WebApplicationFactory, owner.Id, "Coded");
        var shareCodeId = await CreateShareCode(shockerId, new ShockerShareCode
        {
            Id = Guid.CreateVersion7(),
            ShockerId = shockerId,
            AllowShock = false,
            AllowVibrate = true,
            AllowSound = false,
            AllowLiveControl = true,
            MaxIntensity = 40,
            MaxDuration = 2000,
            IsPaused = true
        });

        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, recipient.SessionToken);
        var response = await client.PostAsync($"/1/shares/code/{shareCodeId}", null);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var share = await db.UserShares.AsNoTracking().SingleAsync(x => x.ShockerId == shockerId);
        await Assert.That(share.SharedWithUserId).IsEqualTo(recipient.Id);
        await Assert.That(share.AllowShock).IsFalse();
        await Assert.That(share.AllowVibrate).IsTrue();
        await Assert.That(share.AllowSound).IsFalse();
        await Assert.That(share.AllowLiveControl).IsTrue();
        await Assert.That(share.MaxIntensity).IsEqualTo((byte)40);
        await Assert.That(share.MaxDuration).IsEqualTo((ushort)2000);
        await Assert.That(share.IsPaused).IsTrue();
        await Assert.That(await db.ShockerShareCodes.AnyAsync(x => x.Id == shareCodeId)).IsFalse();
    }

    [Test]
    public async Task LinkShareCode_OwnCode_Returns400()
    {
        var owner = await CreateUser("sharecodeself");
        var shockerId = await CreateShocker(WebApplicationFactory, owner.Id, "Mine");
        var shareCodeId = await CreateShareCode(shockerId, null);

        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);
        var response = await client.PostAsync($"/1/shares/code/{shareCodeId}", null);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await Assert.That(await db.UserShares.AnyAsync(x => x.ShockerId == shockerId)).IsFalse();
        await Assert.That(await db.ShockerShareCodes.AnyAsync(x => x.Id == shareCodeId)).IsTrue();
    }

    [Test]
    public async Task LinkShareCode_ShockerAtShareLimit_Returns409()
    {
        var owner = await CreateUser("sharecapowner");
        var recipient = await CreateUser("sharecaprecip");
        var shockerId = await CreateShocker(WebApplicationFactory, owner.Id, "Popular");

        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            var users = Enumerable.Range(0, ApiHardLimits.MaxUserSharesPerShocker).Select(_ =>
            {
                var name = UniqueNames.Username("sharecapfill");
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
            await db.SaveChangesAsync();
        }

        var shareCodeId = await CreateShareCode(shockerId, null);

        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, recipient.SessionToken);
        var response = await client.PostAsync($"/1/shares/code/{shareCodeId}", null);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
    }

    private Task<AuthenticatedUser> CreateUser(string prefix) =>
        TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix), UniqueNames.Email(prefix), Password);

    private async Task<Guid> CreateShareCode(Guid shockerId, ShockerShareCode? code)
    {
        code ??= new ShockerShareCode
        {
            Id = Guid.CreateVersion7(),
            ShockerId = shockerId,
            AllowShock = true,
            AllowVibrate = true,
            AllowSound = true,
            AllowLiveControl = true,
            IsPaused = false
        };

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        db.ShockerShareCodes.Add(code);
        await db.SaveChangesAsync();
        return code.Id;
    }
}
