using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.OpenShockDb;
using OpenShock.IntegrationTests.Shared;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// Sharing a shocker hands control of it to another account, so the share endpoints need the user share
/// permissions. A token that may only use, edit or pause shockers must not reach them.
/// </summary>
public sealed class ShareTokenPermissionTests
{
    private const string Password = "SecurePassword123#";

    private static readonly List<PermissionType> ShockerOnlyPermissions =
        [PermissionType.Shockers_Use, PermissionType.Shockers_Edit, PermissionType.Shockers_Pause];

    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    [Arguments("GET", "/1/shockers/{shocker}/shares")]
    [Arguments("GET", "/1/shockers/{shocker}/shareCodes")]
    [Arguments("POST", "/1/shockers/{shocker}/shares")]
    [Arguments("PATCH", "/1/shockers/{shocker}/shares/{recipient}")]
    [Arguments("DELETE", "/1/shockers/{shocker}/shares/{recipient}")]
    [Arguments("POST", "/1/shockers/{shocker}/shares/{recipient}/pause")]
    [Arguments("PATCH", "/2/shares/user/{recipient}/shockers")]
    [Arguments("DELETE", "/2/shares/user/{recipient}/shockers")]
    public async Task ShockerOnlyToken_IsRefused_AndTheShareIsUnchanged(string method, string path)
    {
        var (owner, recipient, shockerId) = await CreateShare("shtokref");
        var (_, rawToken) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, owner.Id, "shares", ShockerOnlyPermissions);
        using var client = TestHelper.CreateApiTokenClient(WebApplicationFactory, rawToken);

        using var request = new HttpRequestMessage(new HttpMethod(method),
            path.Replace("{shocker}", shockerId.ToString()).Replace("{recipient}", recipient.Id.ToString()));
        if (method != "GET") request.Content = TestHelper.JsonContent(BodyFor(method, path, shockerId));

        var response = await client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var share = await db.UserShares.AsNoTracking().SingleAsync(x => x.ShockerId == shockerId && x.SharedWithUserId == recipient.Id);
        await Assert.That(share.AllowShock).IsFalse();
        await Assert.That(share.MaxIntensity).IsEqualTo((byte?)10);
        await Assert.That(share.IsPaused).IsFalse();
        await Assert.That(await db.ShockerShareCodes.CountAsync(x => x.ShockerId == shockerId)).IsEqualTo(0);
    }

    [Test]
    public async Task UserSharesToken_CanCreateAShareCode()
    {
        var (owner, _, shockerId) = await CreateShare("shtokok");
        var (_, rawToken) = await TestHelper.CreateApiTokenInDb(WebApplicationFactory, owner.Id, "shares", [PermissionType.Usershares_Edit]);
        using var client = TestHelper.CreateApiTokenClient(WebApplicationFactory, rawToken);

        var response = await client.PostAsync($"/1/shockers/{shockerId}/shares", TestHelper.JsonContent(BodyFor("POST", "/shares", shockerId)));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    private static object BodyFor(string method, string path, Guid shockerId)
    {
        if (path.EndsWith("/pause")) return new { pause = true };
        if (method == "DELETE" && path.StartsWith("/2/")) return new[] { shockerId };
        if (path.StartsWith("/2/") && path.EndsWith("/shockers"))
        {
            return new
            {
                shockers = new[] { shockerId },
                permissions = new { shock = true, vibrate = true, sound = true, live = true },
                limits = new { intensity = (int?)null, duration = (int?)null }
            };
        }

        return new
        {
            permissions = new { shock = true, vibrate = true, sound = true, live = true },
            limits = new { intensity = (int?)null, duration = (int?)null }
        };
    }

    private async Task<(AuthenticatedUser Owner, AuthenticatedUser Recipient, Guid ShockerId)> CreateShare(string prefix)
    {
        var owner = await CreateUser(prefix + "own");
        var recipient = await CreateUser(prefix + "rec");
        var shockerId = await ControlLogHelper.CreateShocker(WebApplicationFactory, owner.Id, "Shared");

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        db.UserShares.Add(new UserShare
        {
            SharedWithUserId = recipient.Id,
            ShockerId = shockerId,
            AllowShock = false,
            AllowVibrate = true,
            AllowSound = true,
            AllowLiveControl = true,
            IsPaused = false,
            MaxIntensity = 10,
            MaxDuration = 300
        });
        await db.SaveChangesAsync();

        return (owner, recipient, shockerId);
    }

    private Task<AuthenticatedUser> CreateUser(string prefix) =>
        TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username(prefix), UniqueNames.Email(prefix), Password);
}
