using OpenShock.Common.ConnectionAuthority;

namespace OpenShock.Common.Tests.ConnectionAuthority;

public sealed class ConnectionSubjectTests
{
    private static readonly Guid User = Guid.NewGuid();
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Token = Guid.NewGuid();
    private static readonly Guid Device = Guid.NewGuid();
    private static readonly Guid Share = Guid.NewGuid();
    private static readonly Guid ShareOwner = Guid.NewGuid();

    private static readonly ConnectionSubject Subject = new()
    {
        Kind = ConnectionKind.LiveControl,
        UserId = User,
        ApiTokenId = Token,
        DeviceId = Device,
        DeviceOwnerId = Owner,
        PublicShareId = Share,
        PublicShareOwnerId = ShareOwner
    };

    [Test]
    public async Task UserChange_AffectsTheUserTheHubOwnerAndTheShareOwner()
    {
        await Assert.That(Subject.IsAffectedBy(new AuthorityChange(AuthorityChangeKind.User, User))).IsTrue();
        await Assert.That(Subject.IsAffectedBy(new AuthorityChange(AuthorityChangeKind.User, Owner))).IsTrue();
        await Assert.That(Subject.IsAffectedBy(new AuthorityChange(AuthorityChangeKind.User, ShareOwner))).IsTrue();
        await Assert.That(Subject.IsAffectedBy(new AuthorityChange(AuthorityChangeKind.User, Guid.NewGuid()))).IsFalse();
    }

    [Test]
    public async Task OtherChanges_AffectOnlyTheirOwnKindOfId()
    {
        await Assert.That(Subject.IsAffectedBy(new AuthorityChange(AuthorityChangeKind.ApiToken, Token))).IsTrue();
        await Assert.That(Subject.IsAffectedBy(new AuthorityChange(AuthorityChangeKind.Device, Device))).IsTrue();
        await Assert.That(Subject.IsAffectedBy(new AuthorityChange(AuthorityChangeKind.PublicShare, Share))).IsTrue();

        // The same id under another kind is a different thing.
        await Assert.That(Subject.IsAffectedBy(new AuthorityChange(AuthorityChangeKind.Device, Token))).IsFalse();
        await Assert.That(Subject.IsAffectedBy(new AuthorityChange(AuthorityChangeKind.ApiToken, Device))).IsFalse();
        await Assert.That(Subject.IsAffectedBy(new AuthorityChange(AuthorityChangeKind.PublicShare, User))).IsFalse();
    }

    [Test]
    public async Task AnonymousSubject_IsNotAffectedByAnEmptyId()
    {
        var guest = new ConnectionSubject { Kind = ConnectionKind.SignalR };

        await Assert.That(guest.IsAffectedBy(new AuthorityChange(AuthorityChangeKind.User, Guid.Empty))).IsFalse();
    }
}
