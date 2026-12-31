using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.Constants;
using OpenShock.Common.OpenShockDb;
using OpenShock.IntegrationTests.Shared;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class DashboardsTests
{
    private const string Password = "SecurePassword123#";

    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task Crud_RoundTrips()
    {
        var user = await CreateUser("dashcrud");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var created = await client.PostAsync("/1/dashboards", TestHelper.JsonContent(new { name = "  Main  ", layout = """{"widgets":[{"id":1}]}""" }));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = createdDoc.RootElement.GetProperty("id").GetGuid();
        await Assert.That(createdDoc.RootElement.GetProperty("name").GetString()).IsEqualTo("Main");
        await Assert.That(LayoutOf(createdDoc.RootElement).GetProperty("widgets")[0].GetProperty("id").GetInt32()).IsEqualTo(1);
        var createdUpdatedAt = createdDoc.RootElement.GetProperty("updatedAt").GetDateTime();
        await Assert.That(created.Headers.Location?.OriginalString).IsEqualTo($"/1/dashboards/{id}");

        var second = await client.PostAsync("/1/dashboards", TestHelper.JsonContent(new { name = "Second", layout = "{}" }));
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.Created);

        var list = await client.GetAsync("/1/dashboards");
        await Assert.That(list.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (var listDoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync()))
        {
            var names = listDoc.RootElement.EnumerateArray().Select(x => x.GetProperty("name").GetString()).ToArray();
            await Assert.That(names.SequenceEqual(["Main", "Second"])).IsTrue();
        }

        var updated = await client.PutAsync($"/1/dashboards/{id}", TestHelper.JsonContent(new { name = "Renamed", layout = """{"widgets":[]}""" }));
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (var updatedDoc = JsonDocument.Parse(await updated.Content.ReadAsStringAsync()))
        {
            await Assert.That(updatedDoc.RootElement.GetProperty("name").GetString()).IsEqualTo("Renamed");
            await Assert.That(LayoutOf(updatedDoc.RootElement).GetProperty("widgets").GetArrayLength()).IsEqualTo(0);
            await Assert.That(updatedDoc.RootElement.GetProperty("updatedAt").GetDateTime()).IsGreaterThan(createdUpdatedAt);
        }

        var get = await client.GetAsync($"/1/dashboards/{id}");
        await Assert.That(get.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (var getDoc = JsonDocument.Parse(await get.Content.ReadAsStringAsync()))
        {
            await Assert.That(getDoc.RootElement.GetProperty("name").GetString()).IsEqualTo("Renamed");
        }

        var deleted = await client.DeleteAsync($"/1/dashboards/{id}");
        await Assert.That(deleted.StatusCode).IsEqualTo(HttpStatusCode.NoContent);

        await AssertProblem(await client.GetAsync($"/1/dashboards/{id}"), HttpStatusCode.NotFound, "Dashboard.NotFound");
        await AssertProblem(await client.DeleteAsync($"/1/dashboards/{id}"), HttpStatusCode.NotFound, "Dashboard.NotFound");
    }

    [Test]
    public async Task OtherUsersDashboard_IsInvisibleAndUntouchable()
    {
        var owner = await CreateUser("dashown");
        var other = await CreateUser("dashoth");
        using var ownerClient = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);
        using var otherClient = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, other.SessionToken);

        var id = await CreateDashboard(ownerClient, "Private");

        var list = await otherClient.GetAsync("/1/dashboards");
        await Assert.That(list.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (var listDoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync()))
        {
            await Assert.That(listDoc.RootElement.GetArrayLength()).IsEqualTo(0);
        }

        await AssertProblem(await otherClient.GetAsync($"/1/dashboards/{id}"), HttpStatusCode.NotFound, "Dashboard.NotFound");
        await AssertProblem(await otherClient.PutAsync($"/1/dashboards/{id}", TestHelper.JsonContent(new { name = "Hijacked", layout = "{}" })),
            HttpStatusCode.NotFound, "Dashboard.NotFound");
        await AssertProblem(await otherClient.DeleteAsync($"/1/dashboards/{id}"), HttpStatusCode.NotFound, "Dashboard.NotFound");

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var stored = await db.Dashboards.SingleAsync(x => x.Id == id);
        await Assert.That(stored.Name).IsEqualTo("Private");
        await Assert.That(stored.UserId).IsEqualTo(owner.Id);
    }

    [Test]
    [Arguments("[]")]
    [Arguments("42")]
    [Arguments("\"text\"")]
    [Arguments("null")]
    [Arguments("{not json")]
    public async Task Create_LayoutNotAJsonObject_Returns400(string layout)
    {
        var user = await CreateUser("dashlayout");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        await AssertProblem(await client.PostAsync("/1/dashboards", TestHelper.JsonContent(new { name = "Bad", layout })),
            HttpStatusCode.BadRequest, "Dashboard.LayoutInvalid");
    }

    [Test]
    public async Task Update_LayoutNotAJsonObject_Returns400AndKeepsDashboard()
    {
        var user = await CreateUser("dashupdlayout");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        var id = await CreateDashboard(client, "Keep");

        await AssertProblem(await client.PutAsync($"/1/dashboards/{id}", TestHelper.JsonContent(new { name = "Changed", layout = "[1]" })),
            HttpStatusCode.BadRequest, "Dashboard.LayoutInvalid");

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await Assert.That((await db.Dashboards.SingleAsync(x => x.Id == id)).Name).IsEqualTo("Keep");
    }

    [Test]
    [Arguments("""{"a":"\u0000"}""")]
    [Arguments("""{"a":"\ud800"}""")]
    [Arguments("""{"a":1e200000}""")]
    public async Task LayoutNotStorableAsJsonb_Returns400AndKeepsDashboard(string layout)
    {
        var user = await CreateUser("dashjsonb");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        var id = await CreateDashboard(client, "Keep");

        await AssertProblem(await client.PostAsync("/1/dashboards", TestHelper.JsonContent(new { name = "Bad", layout })),
            HttpStatusCode.BadRequest, "Dashboard.LayoutInvalid");
        await AssertProblem(await client.PutAsync($"/1/dashboards/{id}", TestHelper.JsonContent(new { name = "Changed", layout })),
            HttpStatusCode.BadRequest, "Dashboard.LayoutInvalid");

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await Assert.That((await db.Dashboards.SingleAsync(x => x.UserId == user.Id)).Name).IsEqualTo("Keep");
    }

    [Test]
    public async Task Create_LayoutTooLong_Returns400()
    {
        var user = await CreateUser("dashlong");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var layout = $$"""{"x":"{{new string('a', ApiHardLimits.DashboardLayoutMaxLength)}}"}""";
        await AssertProblem(await client.PostAsync("/1/dashboards", TestHelper.JsonContent(new { name = "Huge", layout })),
            HttpStatusCode.BadRequest, "Validation.Error");
    }

    [Test]
    [Arguments("")]
    [Arguments("   ")]
    public async Task Create_BlankName_Returns400(string name)
    {
        var user = await CreateUser("dashblank");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        await AssertProblem(await client.PostAsync("/1/dashboards", TestHelper.JsonContent(new { name, layout = "{}" })),
            HttpStatusCode.BadRequest, "Validation.Error");
    }

    [Test]
    public async Task Create_NameTooLong_Returns400()
    {
        var user = await CreateUser("dashnamelong");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var name = new string('n', ApiHardLimits.DashboardNameMaxLength + 1);
        await AssertProblem(await client.PostAsync("/1/dashboards", TestHelper.JsonContent(new { name, layout = "{}" })),
            HttpStatusCode.BadRequest, "Validation.Error");
    }

    [Test]
    public async Task Create_AtLimit_Returns409()
    {
        var user = await CreateUser("dashcap");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            db.Dashboards.AddRange(Enumerable.Range(0, ApiHardLimits.MaxDashboardsPerUser - 1)
                .Select(i => new Dashboard { Id = Guid.CreateVersion7(), UserId = user.Id, Name = $"Dashboard {i}", Layout = "{}" }));
            await db.SaveChangesAsync();
        }

        var lastAllowed = await client.PostAsync("/1/dashboards", TestHelper.JsonContent(new { name = "Last", layout = "{}" }));
        await Assert.That(lastAllowed.StatusCode).IsEqualTo(HttpStatusCode.Created);

        await AssertProblem(await client.PostAsync("/1/dashboards", TestHelper.JsonContent(new { name = "Too many", layout = "{}" })),
            HttpStatusCode.Conflict, "Dashboard.LimitReached");

        // Another user's dashboards do not count against the limit
        var other = await CreateUser("dashcapoth");
        using var otherClient = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, other.SessionToken);
        await CreateDashboard(otherClient, "Mine");
    }

    [Test]
    public async Task DeletingUser_CascadesToDashboards()
    {
        var user = await CreateUser("dashcascade");
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        var id = await CreateDashboard(client, "Gone with the user");

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await db.Users.Where(x => x.Id == user.Id).ExecuteDeleteAsync();

        await Assert.That(await db.Dashboards.AnyAsync(x => x.Id == id)).IsFalse();
    }

    [Test]
    public async Task ApiToken_IsRejected()
    {
        var user = await CreateUser("dashtoken");
        var (_, token) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, user.Id,
            permissions: [PermissionType.Shockers_Use, PermissionType.Shockers_Edit, PermissionType.Publicshares_Edit]);
        using var client = TestHelper.CreateApiTokenClient(WebApplicationFactory, token);

        var response = await client.GetAsync("/1/dashboards");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    private Task<AuthenticatedUser> CreateUser(string prefix) =>
        TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix), UniqueNames.Email(prefix), Password);

    private static async Task<Guid> CreateDashboard(HttpClient client, string name)
    {
        var response = await client.PostAsync("/1/dashboards", TestHelper.JsonContent(new { name, layout = "{}" }));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("id").GetGuid();
    }

    private static JsonElement LayoutOf(JsonElement dashboard) =>
        JsonDocument.Parse(dashboard.GetProperty("layout").GetString()!).RootElement;

    private static async Task AssertProblem(HttpResponseMessage response, HttpStatusCode status, string type)
    {
        await Assert.That(response.StatusCode).IsEqualTo(status);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        await Assert.That(problem.RootElement.GetProperty("type").GetString()).IsEqualTo(type);
    }
}
