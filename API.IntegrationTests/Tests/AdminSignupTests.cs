using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using static OpenShock.API.IntegrationTests.Helpers.PendingSignupHelper;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// What an admin can do about signups that are not accounts: see and delete the pending ones, and activate
/// an account from before accounts were created activated, which nothing else can activate any more.
/// </summary>
public sealed class AdminSignupTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task ListPendingSignups_ByEmail_ReturnsTheSignup_WithoutItsCredentialOrCode()
    {
        var email = TestHelper.UniqueEmail("admin-pending-list");
        var username = TestHelper.UniqueUsername("adminpendinglist");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, username);
        using var client = await CreateAdminClient("adminpendinglister");

        var response = await client.GetAsync($"/1/admin/pendingSignups?match={Uri.EscapeDataString(email)}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        var signups = json.RootElement.EnumerateArray().ToList();
        await Assert.That(signups.Count).IsEqualTo(1);
        await Assert.That(signups[0].GetProperty("id").GetGuid()).IsEqualTo(pendingId);
        await Assert.That(signups[0].GetProperty("username").GetString()).IsEqualTo(username);
        await Assert.That(body).DoesNotContain("passwordHash", StringComparison.OrdinalIgnoreCase);
        await Assert.That(body).DoesNotContain("codeHash", StringComparison.OrdinalIgnoreCase);
    }

    [Test]
    public async Task DeletePendingSignup_RemovesIt_AndASecondDeleteReturns404()
    {
        var pendingId = await CreateInDbAsync(WebApplicationFactory, TestHelper.UniqueEmail("admin-pending-delete"), TestHelper.UniqueUsername("adminpendingdelete"));
        using var client = await CreateAdminClient("adminpendingdeleter");

        var first = await client.DeleteAsync($"/1/admin/pendingSignups/{pendingId}");
        var second = await client.DeleteAsync($"/1/admin/pendingSignups/{pendingId}");

        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(await FindAsync(WebApplicationFactory, pendingId)).IsNull();
    }

    [Test]
    public async Task PendingSignups_NotAnAdmin_IsRefused()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, TestHelper.UniqueUsername("adminpendingnobody"), TestHelper.UniqueEmail("admin-pending-nobody"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await client.GetAsync("/1/admin/pendingSignups");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
    }

    // The PendingSignups migration leaves a few unactivated accounts for a person to look at. Until an
    // admin activates one it cannot sign in, and nothing else activates it.
    [Test]
    public async Task ActivateUser_AccountLeftUnactivated_CanSignInAfterwards()
    {
        var email = TestHelper.UniqueEmail("admin-activate");
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, TestHelper.UniqueUsername("adminactivate"), email, Password);
        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s.SetProperty(u => u.ActivatedAt, (DateTime?)null));
        }

        using var anonymous = WebApplicationFactory.CreateClient();
        var before = await PostLoginAsync(anonymous, email, Password);
        await Assert.That(before.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(await before.Content.ReadAsStringAsync()).Contains("Account.AccountNotActivated");

        using var admin = await CreateAdminClient("adminactivator");
        var activate = await admin.PutAsync($"/1/admin/users/{userId}/activate", null);
        await Assert.That(activate.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var after = await PostLoginAsync(anonymous, email, Password);
        await Assert.That(after.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task ActivateUser_UnknownUser_Returns404()
    {
        using var admin = await CreateAdminClient("adminactivatenobody");

        var response = await admin.PutAsync($"/1/admin/users/{Guid.CreateVersion7()}/activate", null);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    private async Task<HttpClient> CreateAdminClient(string prefix)
    {
        var admin = await TestHelper.CreateAndLoginUser(WebApplicationFactory, TestHelper.UniqueUsername(prefix), TestHelper.UniqueEmail(prefix), Password);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await db.Users.Where(u => u.Id == admin.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Roles, [RoleType.Admin]));

        return TestHelper.CreateAuthenticatedClient(WebApplicationFactory, admin.SessionToken);
    }
}
