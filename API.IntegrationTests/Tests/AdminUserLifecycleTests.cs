using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.IntegrationTests.Shared;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class AdminUserLifecycleTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task Admin_CanListUsersWithRoles()
    {
        using var admin = await CreateAdminClient("adminlclist");

        var response = await admin.GetAsync("/1/admin/users?$offset=0&$limit=1000");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var users = json.RootElement.GetProperty("data").EnumerateArray().ToArray();
        await Assert.That(json.RootElement.GetProperty("total").GetInt64()).IsGreaterThanOrEqualTo(users.Length);
        await Assert.That(users.Any(u => u.GetProperty("roles").GetArrayLength() > 0)).IsTrue();
    }

    [Test]
    public async Task Admin_CanDeactivateAndReactivateAUser()
    {
        using var admin = await CreateAdminClient("adminlcdeact");
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("adminlcdeactu"),
            UniqueNames.Email("adminlcdeactu"), "SecurePassword123#");

        var deactivate =
            await admin.PutAsync($"/1/admin/users/{userId}/deactivate?deleteLater=false&reason=test", null);
        await Assert.That(deactivate.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await IsDeactivated(userId)).IsTrue();

        var reactivate = await admin.PutAsync($"/1/admin/users/{userId}/reactivate?reason=test", null);
        await Assert.That(reactivate.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await IsDeactivated(userId)).IsFalse();
    }

    [Test]
    public async Task Admin_CanDeleteAUser()
    {
        using var admin = await CreateAdminClient("adminlcdelete");
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("adminlcdeleteu"),
            UniqueNames.Email("adminlcdeleteu"), "SecurePassword123#");

        var response = await admin.DeleteAsync($"/1/admin/users/{userId}?reason=test");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await Assert.That(await db.Users.AnyAsync(u => u.Id == userId)).IsFalse();
    }

    [Test]
    public async Task Admin_CannotDeleteAnotherAdmin()
    {
        using var admin = await CreateAdminClient("adminlcpriv");
        var otherAdmin = await TestHelper.CreateAndLoginUser(WebApplicationFactory,
            UniqueNames.Username("adminlcprivo"), UniqueNames.Email("adminlcprivo"), "SecurePassword123#");
        await SetRoles(otherAdmin.Id, [RoleType.Admin]);

        var response = await admin.DeleteAsync($"/1/admin/users/{otherAdmin.Id}");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Account.Deactivate.DeniedPrivileged");

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await Assert.That(await db.Users.AnyAsync(u => u.Id == otherAdmin.Id)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NonAdminSession_IsRefusedOnAdminEndpoints(bool staff)
    {
        var caller = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("adminlcnonadm"),
            UniqueNames.Email("adminlcnonadm"), "SecurePassword123#");
        if (staff) await SetRoles(caller.Id, [RoleType.Staff]);
        var targetId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("adminlcnonadmt"),
            UniqueNames.Email("adminlcnonadmt"), "SecurePassword123#");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, caller.SessionToken);

        var response = await client.DeleteAsync($"/1/admin/users/{targetId}?reason=test");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(await UserExists(targetId)).IsTrue();
    }

    [Test]
    public async Task AdminsApiToken_IsRefusedOnAdminEndpoints()
    {
        var admin = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("adminlctoken"),
            UniqueNames.Email("adminlctoken"), "SecurePassword123#");
        await SetRoles(admin.Id, [RoleType.Admin]);
        var (_, rawToken) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, admin.Id, "AdminsToken", [.. Enum.GetValues<PermissionType>()]);
        var targetId = await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("adminlctokent"),
            UniqueNames.Email("adminlctokent"), "SecurePassword123#");
        using var client = TestHelper.CreateApiTokenClient(WebApplicationFactory, rawToken);

        var response = await client.DeleteAsync($"/1/admin/users/{targetId}?reason=test");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(await UserExists(targetId)).IsTrue();
    }

    private async Task<bool> UserExists(Guid userId)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        return await db.Users.AnyAsync(u => u.Id == userId);
    }

    private async Task<HttpClient> CreateAdminClient(string prefix)
    {
        var admin = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix),
            UniqueNames.Email(prefix), "SecurePassword123#");
        await SetRoles(admin.Id, [RoleType.Admin]);
        return TestHelper.CreateAuthenticatedClient(WebApplicationFactory, admin.SessionToken);
    }

    private async Task SetRoles(Guid userId, List<RoleType> roles)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s.SetProperty(u => u.Roles, roles));
    }

    private async Task<bool> IsDeactivated(Guid userId)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        return await db.UserDeactivations.AnyAsync(d => d.DeactivatedUserId == userId);
    }
}
