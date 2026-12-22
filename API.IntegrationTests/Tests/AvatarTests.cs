using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenShock.API.Services.Avatars;
using OpenShock.Common.Constants;
using OpenShock.Common.Results;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Services.Avatars;
using OpenShock.IntegrationTests.Shared;

namespace OpenShock.API.IntegrationTests.Tests;

// All uploads share the one processor of the shared host, which turns away a burst
[NotInParallel(nameof(AvatarTests))]
public sealed class AvatarTests
{
    private const string Password = "SecurePassword123#";
    private const string OpenShockIcon = "https://openshock.org/branding/Icon/Icon512.webp";
    private const string GravatarPrefix = "https://www.gravatar.com/avatar/";

    /// <summary>A WebP file is a RIFF container of type WEBP.</summary>
    private static bool IsWebP(byte[] data) => data.Length > 12 && data.AsSpan(0, 4).SequenceEqual("RIFF"u8) && data.AsSpan(8, 4).SequenceEqual("WEBP"u8);

    /// <summary>An animated WebP has one ANIM chunk, and an ANMF chunk for every frame.</summary>
    private static bool IsAnimated(byte[] data) => data.AsSpan().IndexOf("ANIM"u8) >= 0;

    private static int FrameCount(byte[] data) => data.AsSpan().Count("ANMF"u8);

    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    private InMemoryAvatarStorage Storage => (InMemoryAvatarStorage)WebApplicationFactory.Services.GetRequiredService<IAvatarStorage>();

    [Test]
    public async Task Upload_StoresAWebP_AndTheAccountShowsIt()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("avup"), UniqueNames.Email("avup"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var before = await GetSelf(client);
        await Assert.That(before.GetProperty("hasAvatar").GetBoolean()).IsFalse();
        await Assert.That(before.GetProperty("image").GetString()).StartsWith(GravatarPrefix);

        var response = await Upload(client, TestImages.Png(600, 300));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var image = await ReadImage(response);
        await Assert.That(image.AbsoluteUri).StartsWith($"{WebApplicationFactory.AvatarPublicBaseUrl}/avatars/{user.Id:N}/");

        var stored = Storage.Get(image);
        await Assert.That(stored).IsNotNull();
        await Assert.That(IsWebP(stored!)).IsTrue();
        await Assert.That(IsAnimated(stored!)).IsFalse();
        await Assert.That(Storage.GetContentType(image)).IsEqualTo("image/webp");

        var after = await GetSelf(client);
        await Assert.That(after.GetProperty("hasAvatar").GetBoolean()).IsTrue();
        await Assert.That(after.GetProperty("image").GetString()).IsEqualTo(image.AbsoluteUri);

        // The legacy endpoint shows the same image
        using var legacy = JsonDocument.Parse(await (await client.GetAsync("/1/users/self")).Content.ReadAsStringAsync());
        await Assert.That(legacy.RootElement.GetProperty("data").GetProperty("image").GetString()).IsEqualTo(image.AbsoluteUri);
    }

    [Test]
    public async Task Upload_AnimatedGif_StaysAnAnimation()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("avgif"), UniqueNames.Email("avgif"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var image = await ReadImage(await Upload(client, TestImages.AnimatedGif(frames: 3)));

        var stored = Storage.Get(image);
        await Assert.That(stored).IsNotNull();
        await Assert.That(IsWebP(stored!)).IsTrue();
        await Assert.That(Storage.GetContentType(image)).IsEqualTo("image/webp");
        await Assert.That(FrameCount(stored!)).IsEqualTo(3);
    }

    [Test]
    public async Task Upload_AnimatedPng_StaysAnAnimation()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("avapng"), UniqueNames.Email("avapng"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var image = await ReadImage(await Upload(client, TestImages.AnimatedPng(frames: 3)));

        var stored = Storage.Get(image);
        await Assert.That(stored).IsNotNull();
        await Assert.That(IsWebP(stored!)).IsTrue();
        await Assert.That(Storage.GetContentType(image)).IsEqualTo("image/webp");
        await Assert.That(FrameCount(stored!)).IsEqualTo(3);
    }

    [Test]
    public async Task Upload_GifWithOneFrame_IsStoredAsAStillImage()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("avgif1"), UniqueNames.Email("avgif1"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var image = await ReadImage(await Upload(client, TestImages.AnimatedGif(frames: 1)));

        var stored = Storage.Get(image);
        await Assert.That(stored).IsNotNull();
        await Assert.That(IsWebP(stored!)).IsTrue();
        await Assert.That(IsAnimated(stored!)).IsFalse();
    }

    [Test]
    public async Task Upload_AnimationWithTooManyFrames_Returns400()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("avgifmany"), UniqueNames.Email("avgifmany"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await Upload(client, TestImages.AnimatedGif(frames: 251));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Avatar.AnimationTooLarge");
        await Assert.That(Storage.KeysOf(user.Id)).IsEmpty();
    }

    [Test]
    public async Task Upload_WhileTooManyAreBeingProcessed_Returns503_AndSaysWhenToTryAgain()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("avbusy"), UniqueNames.Email("avbusy"), Password);

        // The same API over the same database and Redis, with a processor that never has a turn to give
        await using var busyApi = WebApplicationFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAvatarImageProcessor>();
            services.AddSingleton<IAvatarImageProcessor, BusyAvatarProcessor>();
        }));
        using var client = busyApi.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        client.DefaultRequestHeaders.Add("Cookie", $"{AuthConstants.UserSessionCookieName}={user.SessionToken}");

        var response = await Upload(client, TestImages.Png(64, 64));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Avatar.Busy");
        await Assert.That(response.Headers.RetryAfter?.Delta).IsEqualTo(TimeSpan.FromSeconds(7));
        await Assert.That(Storage.KeysOf(user.Id)).IsEmpty();
    }

    [Test]
    // Nobody else waiting: the two runs in progress have to end, which takes one average run
    [Arguments(0, 500, 1)]
    [Arguments(0, 3000, 3)]
    // Four waiting and two running are six ahead, two at a time
    [Arguments(4, 2000, 6)]
    [Arguments(4, 2500, 8)]
    // Never less than a second, never more than the longest a run may take
    [Arguments(0, 50, 1)]
    [Arguments(100, 20000, 30)]
    public async Task RetryAfter_IsHowLongThoseAheadWillTake(int waiting, int averageRunMilliseconds, int expectedSeconds)
    {
        var retryAfter = AvatarProcessorProcess.EstimateRetryAfter(waiting, TimeSpan.FromMilliseconds(averageRunMilliseconds));

        await Assert.That(retryAfter).IsEqualTo(TimeSpan.FromSeconds(expectedSeconds));
    }

    private sealed class BusyAvatarProcessor : IAvatarImageProcessor
    {
        public Task<Union6<ProcessedAvatar, InvalidImage, ImageDimensionsTooLarge, ImageTooLarge, AnimationTooLarge, AvatarProcessorBusy>> ProcessAsync(byte[] image, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<Union6<ProcessedAvatar, InvalidImage, ImageDimensionsTooLarge, ImageTooLarge, AnimationTooLarge, AvatarProcessorBusy>>(new AvatarProcessorBusy(TimeSpan.FromSeconds(7)));
        }
    }

    [Test]
    public async Task Upload_Again_ReplacesTheAvatar_AndDeletesTheOldOne()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("avrep"), UniqueNames.Email("avrep"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var first = await ReadImage(await Upload(client, TestImages.Png(64, 64)));
        var second = await ReadImage(await Upload(client, TestImages.Png(80, 80)));

        await Assert.That(second).IsNotEqualTo(first);
        await Assert.That(Storage.Get(first)).IsNull();
        await Assert.That(Storage.Get(second)).IsNotNull();
        await Assert.That(Storage.KeysOf(user.Id).Length).IsEqualTo(1);
    }

    [Test]
    public async Task Upload_NotAnImage_Returns400_AndStoresNothing()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("avbad"), UniqueNames.Email("avbad"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        // Named and typed like a PNG, which must not be what decides
        var response = await Upload(client, "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>"u8.ToArray());

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Avatar.InvalidImage");
        await Assert.That(Storage.KeysOf(user.Id)).IsEmpty();
        await Assert.That((await GetSelf(client)).GetProperty("hasAvatar").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task Upload_TooManyPixels_Returns400()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("avdim"), UniqueNames.Email("avdim"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await Upload(client, TestImages.Png(5000, 2));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Avatar.DimensionsTooLarge");
        await Assert.That(Storage.KeysOf(user.Id)).IsEmpty();
    }

    [Test]
    public async Task Upload_TooManyBytes_Returns413()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("avbig"), UniqueNames.Email("avbig"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var response = await Upload(client, new byte[10 * 1024 * 1024 + 1]);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Avatar.TooLarge");
    }

    [Test]
    public async Task Upload_FromAnotherSite_IsRefused()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("avorigin"), UniqueNames.Email("avorigin"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        client.DefaultRequestHeaders.Add("Origin", "https://evil.example");

        var response = await Upload(client, TestImages.Png(64, 64));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Authorization.Origin.NotTrusted");
        await Assert.That(Storage.KeysOf(user.Id)).IsEmpty();
    }

    [Test]
    public async Task Upload_FromTheFrontend_IsAccepted()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("avfront"), UniqueNames.Email("avfront"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        client.DefaultRequestHeaders.Add("Origin", "https://openshock.app");

        var response = await Upload(client, TestImages.Png(64, 64));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task Upload_Unauthenticated_Returns401()
    {
        using var client = WebApplicationFactory.CreateClient();

        var response = await Upload(client, TestImages.Png(64, 64));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task Remove_ShowsTheGravatarAgain_AndDeletesTheObject()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("avrem"), UniqueNames.Email("avrem"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        var image = await ReadImage(await Upload(client, TestImages.Png(64, 64)));

        var response = await client.DeleteAsync("/1/account/avatar");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await ReadImage(response)).AbsoluteUri).StartsWith(GravatarPrefix);
        await Assert.That(Storage.Get(image)).IsNull();

        var self = await GetSelf(client);
        await Assert.That(self.GetProperty("hasAvatar").GetBoolean()).IsFalse();
        await Assert.That(self.GetProperty("image").GetString()).StartsWith(GravatarPrefix);

        // Removing what is not there is fine
        await Assert.That((await client.DeleteAsync("/1/account/avatar")).StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task Gravatar_IsOnUntilTheUserTurnsItOff_AndAnAvatarStillWins()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("avgrav"), UniqueNames.Email("avgrav"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        var before = await GetSelf(client);
        await Assert.That(before.GetProperty("useGravatar").GetBoolean()).IsTrue();
        await Assert.That(before.GetProperty("image").GetString()).StartsWith(GravatarPrefix);

        var off = await client.PutAsync("/1/account/gravatar", TestHelper.JsonContent(new { enabled = false }));
        await Assert.That((await ReadImage(off)).AbsoluteUri).IsEqualTo(OpenShockIcon);

        var self = await GetSelf(client);
        await Assert.That(self.GetProperty("useGravatar").GetBoolean()).IsFalse();
        await Assert.That(self.GetProperty("image").GetString()).IsEqualTo(OpenShockIcon);

        // An uploaded avatar is shown either way, and removing it shows the icon again
        var avatar = await ReadImage(await Upload(client, TestImages.Png(64, 64)));
        await Assert.That((await GetSelf(client)).GetProperty("image").GetString()).IsEqualTo(avatar.AbsoluteUri);
        await Assert.That((await ReadImage(await client.DeleteAsync("/1/account/avatar"))).AbsoluteUri).IsEqualTo(OpenShockIcon);

        var on = await client.PutAsync("/1/account/gravatar", TestHelper.JsonContent(new { enabled = true }));
        await Assert.That((await ReadImage(on)).AbsoluteUri).StartsWith(GravatarPrefix);
        await Assert.That((await GetSelf(client)).GetProperty("useGravatar").GetBoolean()).IsTrue();
    }

    [Test]
    public async Task BackendInfo_SaysGravatarIsAllowed()
    {
        using var client = WebApplicationFactory.CreateClient();

        using var doc = JsonDocument.Parse(await (await client.GetAsync("/1")).Content.ReadAsStringAsync());

        await Assert.That(doc.RootElement.GetProperty("data").GetProperty("isGravatarEnabled").GetBoolean()).IsTrue();
    }

    [Test]
    public async Task UploadAndRemove_AreInTheAuditLog()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("avaudit"), UniqueNames.Email("avaudit"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);

        await Upload(client, TestImages.Png(64, 64));
        await client.DeleteAsync("/1/account/avatar");
        await client.DeleteAsync("/1/account/avatar");

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var actions = await db.UserAuditLogs
            .Where(x => x.UserId == user.Id && (x.Action == AuditAction.AvatarChanged || x.Action == AuditAction.AvatarRemoved))
            .OrderBy(x => x.CreatedAt)
            .Select(x => x.Action)
            .ToArrayAsync();

        // The second removal changed nothing, and is not logged
        await Assert.That(actions).IsEquivalentTo([AuditAction.AvatarChanged, AuditAction.AvatarRemoved]);
    }

    [Test]
    public async Task Admin_CanRemoveAUsersAvatar()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("avadmu"), UniqueNames.Email("avadmu"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        var image = await ReadImage(await Upload(client, TestImages.Png(64, 64)));
        using var admin = await CreateAdminClient("avadm");

        var response = await admin.DeleteAsync($"/1/admin/users/{user.Id}/avatar?reason=not%20okay");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Storage.Get(image)).IsNull();
        await Assert.That((await GetSelf(client)).GetProperty("hasAvatar").GetBoolean()).IsFalse();

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var entry = await db.UserAuditLogs.SingleAsync(x => x.UserId == user.Id && x.Action == AuditAction.AvatarRemoved);
        await Assert.That(entry.Reason).IsEqualTo("not okay");
        await Assert.That(entry.ActorId).IsNotEqualTo(user.Id);
    }

    [Test]
    public async Task Admin_RemoveAvatar_OfUnknownUser_Returns404()
    {
        using var admin = await CreateAdminClient("avadm404");

        var response = await admin.DeleteAsync($"/1/admin/users/{Guid.CreateVersion7()}/avatar");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task NonAdmin_CannotRemoveAnotherUsersAvatar()
    {
        var owner = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("avownr"), UniqueNames.Email("avownr"), Password);
        using var ownerClient = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, owner.SessionToken);
        var image = await ReadImage(await Upload(ownerClient, TestImages.Png(64, 64)));

        var other = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("avothr"), UniqueNames.Email("avothr"), Password);
        using var otherClient = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, other.SessionToken);

        var response = await otherClient.DeleteAsync($"/1/admin/users/{owner.Id}/avatar");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(Storage.Get(image)).IsNotNull();
    }

    [Test]
    public async Task DeletingAnAccount_DeletesItsAvatar()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("avdel"), UniqueNames.Email("avdel"), Password);
        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        var image = await ReadImage(await Upload(client, TestImages.Png(64, 64)));
        using var admin = await CreateAdminClient("avdeladm");

        var response = await admin.DeleteAsync($"/1/admin/users/{user.Id}?reason=test");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Storage.Get(image)).IsNull();
        await Assert.That(Storage.KeysOf(user.Id)).IsEmpty();
    }

    [Test]
    public async Task BackendInfo_SaysAvatarsCanBeUploaded()
    {
        using var client = WebApplicationFactory.CreateClient();

        using var doc = JsonDocument.Parse(await (await client.GetAsync("/1")).Content.ReadAsStringAsync());

        await Assert.That(doc.RootElement.GetProperty("data").GetProperty("isAvatarUploadEnabled").GetBoolean()).IsTrue();
    }

    private static async Task<HttpResponseMessage> Upload(HttpClient client, byte[] image)
    {
        using var file = new ByteArrayContent(image);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        using var form = new MultipartFormDataContent();
        form.Add(file, "file", "avatar.png");

        return await client.PostAsync("/1/account/avatar", form);
    }

    private static async Task<Uri> ReadImage(HttpResponseMessage response)
    {
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return new Uri(doc.RootElement.GetProperty("image").GetString()!);
    }

    private static async Task<JsonElement> GetSelf(HttpClient client)
    {
        using var doc = JsonDocument.Parse(await (await client.GetAsync("/1/account")).Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    private async Task<HttpClient> CreateAdminClient(string prefix)
    {
        var admin = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix), UniqueNames.Email(prefix), Password);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await db.Users.Where(u => u.Id == admin.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Roles, new List<RoleType> { RoleType.Admin }));

        return TestHelper.CreateAuthenticatedClient(WebApplicationFactory, admin.SessionToken);
    }
}
