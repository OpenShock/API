using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Services.RateLimiting;
using OpenShock.IntegrationTests.Shared;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// Covers flagging accounts whose requests keep being refused for being too many, and what admins see of
/// it. The rate limiter itself is off under test, so refused requests are reported to the tracker directly.
/// </summary>
public sealed class RateLimitFlagTests
{
    private const string Password = "SecurePassword123#";

    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task BelowTheThreshold_TheAccountIsNotFlagged()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("rlfbelow"), UniqueNames.Email("rlfbelow"), Password);

        await Record(user.Id, "GET /{version:apiVersion}/shockers/own", RateLimitViolationTracker.Threshold - 1);

        await Assert.That(await FlagOf(user.Id)).IsNull();
    }

    [Test]
    public async Task AtTheThreshold_TheAccountIsFlagged_WithTheEndpointsItHit()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("rlfat"), UniqueNames.Email("rlfat"), Password);

        await Record(user.Id, "GET /{version:apiVersion}/shockers/own", RateLimitViolationTracker.Threshold - 10);
        await Record(user.Id, "POST /{version:apiVersion}/shockers/control", 10);

        var flag = await FlagOf(user.Id);
        await Assert.That(flag).IsNotNull();
        await Assert.That(flag!.ViolationCount).IsEqualTo(RateLimitViolationTracker.Threshold);
        await Assert.That(flag.Endpoints).IsEquivalentTo(["GET /{version:apiVersion}/shockers/own", "POST /{version:apiVersion}/shockers/control"]);
    }

    [Test]
    public async Task GoingOn_AddsToTheSameFlag()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("rlfmore"), UniqueNames.Email("rlfmore"), Password);

        await Record(user.Id, "GET /{version:apiVersion}/shockers/own", RateLimitViolationTracker.Threshold);
        var first = await FlagOf(user.Id);

        await Record(user.Id, "GET /{version:apiVersion}/devices", RateLimitViolationTracker.Threshold);
        var second = await FlagOf(user.Id);

        await Assert.That(second!.Id).IsEqualTo(first!.Id);
        await Assert.That(second.CreatedAt).IsEqualTo(first.CreatedAt);
        await Assert.That(second.ViolationCount).IsEqualTo(RateLimitViolationTracker.Threshold * 2);
        await Assert.That(second.Endpoints).IsEquivalentTo(["GET /{version:apiVersion}/devices", "GET /{version:apiVersion}/shockers/own"]);
        await Assert.That(second.LastViolationAt).IsGreaterThanOrEqualTo(first.LastViolationAt);
    }

    [Test]
    public async Task Admin_SeesTheFlag_AndCanDismissIt_AfterWhichTheAccountCanBeFlaggedAnew()
    {
        var name = UniqueNames.Username("rlfadmin");
        var email = UniqueNames.Email("rlfadmin");
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, name, email, Password);
        using var admin = await CreateAdminClient("rlfadm");

        await Record(user.Id, "GET /{version:apiVersion}/shockers/own", RateLimitViolationTracker.Threshold);

        var listed = await ListedFlagOf(admin, user.Id);
        await Assert.That(listed).IsNotNull();
        await Assert.That(listed!.Value.GetProperty("userName").GetString()).IsEqualTo(name);
        await Assert.That(listed.Value.GetProperty("userEmail").GetString()).IsEqualTo(email);
        await Assert.That(listed.Value.GetProperty("violationCount").GetInt32()).IsEqualTo(RateLimitViolationTracker.Threshold);
        await Assert.That(listed.Value.GetProperty("endpoints")[0].GetString()).IsEqualTo("GET /{version:apiVersion}/shockers/own");

        var flagId = listed.Value.GetProperty("id").GetGuid();
        var dismissed = await admin.DeleteAsync($"/1/admin/rateLimitFlags/{flagId}");
        await Assert.That(dismissed.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await ListedFlagOf(admin, user.Id)).IsNull();

        var again = await admin.DeleteAsync($"/1/admin/rateLimitFlags/{flagId}");
        await Assert.That(again.StatusCode).IsEqualTo(HttpStatusCode.NotFound);

        await Record(user.Id, "GET /{version:apiVersion}/shockers/own", RateLimitViolationTracker.Threshold);
        var anew = await FlagOf(user.Id);
        await Assert.That(anew).IsNotNull();
        await Assert.That(anew!.Id).IsNotEqualTo(flagId);
        await Assert.That(anew.ViolationCount).IsEqualTo(RateLimitViolationTracker.Threshold);
    }

    [Test]
    public async Task NonAdmin_CanNeitherListNorDismiss()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("rlfuser"), UniqueNames.Email("rlfuser"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        await Assert.That((await client.GetAsync("/1/admin/rateLimitFlags")).StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That((await client.DeleteAsync($"/1/admin/rateLimitFlags/{Guid.NewGuid()}")).StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
    }

    [Test]
    public async Task DeletingTheAccount_DeletesItsFlag()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("rlfdel"), UniqueNames.Email("rlfdel"), Password);
        await Record(user.Id, "GET /{version:apiVersion}/shockers/own", RateLimitViolationTracker.Threshold);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await db.Users.Where(u => u.Id == user.Id).ExecuteDeleteAsync();

        await Assert.That(await FlagOf(user.Id)).IsNull();
    }

    private async Task Record(Guid userId, string endpoint, int times)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var tracker = scope.ServiceProvider.GetRequiredService<IRateLimitViolationTracker>();
        for (var i = 0; i < times; i++) await tracker.RecordAsync(userId, endpoint);
    }

    private async Task<UserRateLimitFlag?> FlagOf(Guid userId)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        return await db.UserRateLimitFlags.AsNoTracking().FirstOrDefaultAsync(flag => flag.UserId == userId);
    }

    private static async Task<JsonElement?> ListedFlagOf(HttpClient admin, Guid userId)
    {
        var response = await admin.GetAsync("/1/admin/rateLimitFlags");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var flag in json.RootElement.EnumerateArray())
        {
            if (flag.GetProperty("userId").GetGuid() == userId) return flag.Clone();
        }

        return null;
    }

    private async Task<HttpClient> CreateAdminClient(string prefix)
    {
        var admin = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix), UniqueNames.Email(prefix), Password);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await db.Users.Where(u => u.Id == admin.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Roles, [RoleType.Admin]));

        return TestHelper.CreateAuthenticatedClient(WebApplicationFactory, admin.SessionToken);
    }
}
