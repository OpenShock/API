using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.OpenShockDb;
using OpenShock.IntegrationTests.Shared;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class PublicShareProfileTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    private async Task<(AuthenticatedUser User, HttpClient Client)> CreateUser(string prefix)
    {
        var username = UniqueNames.Username(prefix);
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, username, UniqueNames.Email(prefix), "SecurePassword123#");
        return (user, TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken));
    }

    private static async Task<HttpResponseMessage> CreateShare(HttpClient client, string name, string? slug, string? password = null) =>
        await client.PostAsync("/1/shares/links", TestHelper.JsonContent(new { name, slug, password }));

    private static async Task<Guid> CreateShareId(HttpClient client, string name, string? slug, string? password = null)
    {
        var response = await CreateShare(client, name, slug, password);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("data").GetGuid();
    }

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    private static Task<HttpResponseMessage> PutProfile(HttpClient client, object body) =>
        client.PutAsync("/1/account/profile", TestHelper.JsonContent(body));

    // --- Slugs ---

    [Test]
    public async Task CreateWithSlug_ResolvesBySlug_CaseInsensitive()
    {
        var (user, client) = await CreateUser("slugres");
        var shareId = await CreateShareId(client, "Fun", "Fun-Times");

        using var anon = WebApplicationFactory.CreateClient();
        var response = await anon.GetAsync($"/1/public/shares/links/by-slug/{user.Username.ToUpperInvariant()}/FUN-times");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var data = (await ReadJson(response)).GetProperty("data");
        await Assert.That(data.GetProperty("id").GetGuid()).IsEqualTo(shareId);
        await Assert.That(data.GetProperty("slug").GetString()).IsEqualTo("fun-times");
        await Assert.That(data.GetProperty("author").GetProperty("profile").ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    [Test]
    public async Task CreateWithInvalidSlug_Returns400()
    {
        var (_, client) = await CreateUser("sluginv");
        var response = await CreateShare(client, "Bad", "a--b");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task DuplicateSlug_SameOwner_Returns409_OtherOwnerAllowed()
    {
        var (_, client) = await CreateUser("slugdup");
        var (_, otherClient) = await CreateUser("slugdupo");

        await CreateShareId(client, "First", "mine");
        var duplicate = await CreateShare(client, "Second", "mine");
        await Assert.That(duplicate.StatusCode).IsEqualTo(HttpStatusCode.Conflict);

        await CreateShareId(otherClient, "Other", "mine");
    }

    [Test]
    public async Task ExpiredShare_ReleasesSlug()
    {
        var (_, client) = await CreateUser("slugexp");
        var oldId = await CreateShareId(client, "Old", "reuse");

        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            await db.PublicShares.Where(x => x.Id == oldId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAt, DateTime.UtcNow.AddMinutes(-1)));
        }

        await CreateShareId(client, "New", "reuse");
    }

    [Test]
    public async Task EditShare_SetsAndClearsSlug()
    {
        var (user, client) = await CreateUser("slugedit");
        var shareId = await CreateShareId(client, "Edit me", null);

        var edit = await client.PutAsync($"/1/shares/links/{shareId}", TestHelper.JsonContent(new { name = "Renamed", expiresOn = (DateTime?)null, slug = "edited" }));
        await Assert.That(edit.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var edited = await ReadJson(edit);
        await Assert.That(edited.GetProperty("name").GetString()).IsEqualTo("Renamed");
        await Assert.That(edited.GetProperty("slug").GetString()).IsEqualTo("edited");

        using var anon = WebApplicationFactory.CreateClient();
        var bySlug = await anon.GetAsync($"/1/public/shares/links/by-slug/{user.Username}/edited");
        await Assert.That(bySlug.StatusCode).IsEqualTo(HttpStatusCode.OK);

        // Saving the share with the slug it already has is not a conflict with itself
        var keep = await client.PutAsync($"/1/shares/links/{shareId}", TestHelper.JsonContent(new { name = "Renamed", expiresOn = (DateTime?)null, slug = "edited" }));
        await Assert.That(keep.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var clear = await client.PutAsync($"/1/shares/links/{shareId}", TestHelper.JsonContent(new { name = "Renamed", expiresOn = (DateTime?)null, slug = (string?)null }));
        await Assert.That(clear.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var gone = await anon.GetAsync($"/1/public/shares/links/by-slug/{user.Username}/edited");
        await Assert.That(gone.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task EditShare_OtherUser_Returns404()
    {
        var (_, client) = await CreateUser("slugeown");
        var (_, otherClient) = await CreateUser("slugeoth");
        var shareId = await CreateShareId(client, "Mine", null);

        var edit = await otherClient.PutAsync($"/1/shares/links/{shareId}", TestHelper.JsonContent(new { name = "Stolen", expiresOn = (DateTime?)null, slug = (string?)null }));
        await Assert.That(edit.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    // --- Profiles ---

    [Test]
    public async Task Profile_PrivateByDefault()
    {
        var (user, client) = await CreateUser("profdef");

        var own = await ReadJson(await client.GetAsync("/1/account/profile"));
        await Assert.That(own.GetProperty("isPublic").GetBoolean()).IsFalse();

        using var anon = WebApplicationFactory.CreateClient();
        var response = await anon.GetAsync($"/1/public/users/{user.Username}");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task Profile_Public_ShowsDetailsAndDefaultShare()
    {
        var (user, client) = await CreateUser("profpub");
        var shareId = await CreateShareId(client, "Main", "main", password: "hunter22");

        var put = await PutProfile(client, new
        {
            isPublic = true,
            pronouns = "they/them",
            bio = "Hello there",
            socials = new object[]
            {
                new { platform = "Website", value = "https://example.org" },
                new { platform = "Bluesky", value = "someone.bsky.social" }
            },
            defaultPublicShareId = shareId
        });
        await Assert.That(put.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var anon = WebApplicationFactory.CreateClient();
        var response = await anon.GetAsync($"/1/public/users/{user.Username}");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var profile = await ReadJson(response);
        await Assert.That(profile.GetProperty("profile").GetProperty("pronouns").GetString()).IsEqualTo("they/them");
        await Assert.That(profile.GetProperty("profile").GetProperty("bio").GetString()).IsEqualTo("Hello there");
        await Assert.That(profile.GetProperty("profile").GetProperty("socials").GetArrayLength()).IsEqualTo(2);
        await Assert.That(profile.GetProperty("profile").GetProperty("socials")[1].GetProperty("platform").GetString()).IsEqualTo("Bluesky");
        await Assert.That(profile.GetProperty("defaultPublicShare").GetProperty("id").GetGuid()).IsEqualTo(shareId);
        await Assert.That(profile.GetProperty("defaultPublicShare").GetProperty("slug").GetString()).IsEqualTo("main");
        await Assert.That(profile.GetProperty("defaultPublicShare").GetProperty("passwordProtected").GetBoolean()).IsTrue();

        var share = (await ReadJson(await anon.GetAsync($"/1/public/shares/links/{shareId}"))).GetProperty("data");
        await Assert.That(share.GetProperty("author").GetProperty("profile").GetProperty("pronouns").GetString()).IsEqualTo("they/them");
    }

    [Test]
    public async Task Profile_TurnedPrivate_HidesProfileButShareStillWorks()
    {
        var (user, client) = await CreateUser("profpriv");
        var shareId = await CreateShareId(client, "Main", "main");

        await PutProfile(client, new { isPublic = true, bio = "Hi", defaultPublicShareId = shareId });
        await PutProfile(client, new { isPublic = false, bio = "Hi", defaultPublicShareId = shareId });

        using var anon = WebApplicationFactory.CreateClient();
        var profile = await anon.GetAsync($"/1/public/users/{user.Username}");
        await Assert.That(profile.StatusCode).IsEqualTo(HttpStatusCode.NotFound);

        var share = await anon.GetAsync($"/1/public/shares/links/by-slug/{user.Username}/main");
        await Assert.That(share.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var data = (await ReadJson(share)).GetProperty("data");
        await Assert.That(data.GetProperty("author").GetProperty("profile").ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    [Test]
    public async Task Profile_DefaultShareOfOtherUser_Returns400()
    {
        var (_, client) = await CreateUser("profdefo");
        var (_, otherClient) = await CreateUser("profdefx");
        var otherShare = await CreateShareId(otherClient, "Theirs", null);

        var put = await PutProfile(client, new { isPublic = true, defaultPublicShareId = otherShare });
        await Assert.That(put.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task Profile_InvalidSocial_Returns400()
    {
        var (_, client) = await CreateUser("profsoc");
        var put = await PutProfile(client, new { isPublic = true, socials = new[] { new { platform = "Website", value = "javascript:alert(1)" } } });
        await Assert.That(put.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task Profile_DeletingDefaultShare_ClearsDefault()
    {
        var (user, client) = await CreateUser("profdel");
        var shareId = await CreateShareId(client, "Main", null);
        await PutProfile(client, new { isPublic = true, defaultPublicShareId = shareId });

        var delete = await client.DeleteAsync($"/1/shares/links/{shareId}");
        await Assert.That(delete.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var own = await ReadJson(await client.GetAsync("/1/account/profile"));
        await Assert.That(own.GetProperty("defaultPublicShareId").ValueKind).IsEqualTo(JsonValueKind.Null);

        using var anon = WebApplicationFactory.CreateClient();
        var profile = await ReadJson(await anon.GetAsync($"/1/public/users/{user.Username}"));
        await Assert.That(profile.GetProperty("defaultPublicShare").ValueKind).IsEqualTo(JsonValueKind.Null);
    }
}
