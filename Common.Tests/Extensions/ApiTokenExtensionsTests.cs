using System.Net;
using OpenShock.Common.Extensions;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.Common.Tests.Extensions;

public sealed class ApiTokenExtensionsTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static ApiToken Token(DateTime? validUntil, params PermissionType[] permissions) => new()
    {
        UserId = Guid.NewGuid(),
        Name = "test",
        TokenHash = "hash",
        CreatedByIp = IPAddress.Loopback,
        Permissions = [.. permissions],
        ValidUntil = validUntil
    };

    [Test]
    public async Task CanControlShockers_ValidTokenWithShockersUse_True()
    {
        await Assert.That(Token(null, PermissionType.Shockers_Use).CanControlShockers(Now)).IsTrue();
        await Assert.That(Token(Now.AddMinutes(1), PermissionType.Shockers_Use).CanControlShockers(Now)).IsTrue();
    }

    [Test]
    public async Task CanControlShockers_Expired_False()
    {
        await Assert.That(Token(Now.AddSeconds(-1), PermissionType.Shockers_Use).CanControlShockers(Now)).IsFalse();
    }

    [Test]
    public async Task CanControlShockers_WithoutShockersUse_False()
    {
        await Assert.That(Token(null).CanControlShockers(Now)).IsFalse();
        await Assert.That(Token(null, PermissionType.Shockers_Edit).CanControlShockers(Now)).IsFalse();
    }

    [Test]
    public async Task CanControlShockers_PausedTokenKeepsAuthority_True()
    {
        var token = Token(null, PermissionType.Shockers_Use);
        token.ShockerControlPaused = true;
        await Assert.That(token.CanControlShockers(Now)).IsTrue();
    }
}
