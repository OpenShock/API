using MessagePack;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Constants;
using OpenShock.Common.Redis.PubSub;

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
    public async Task SessionChange_AffectsOnlyConnectionsOfThatSession()
    {
        var session = new ConnectionSubject { Kind = ConnectionKind.SignalR, UserId = User, SessionToken = new string('t', AuthConstants.GeneratedTokenLength) };
        var storedId = SessionIds.FromToken(session.SessionToken!);

        // A session is stored under the hash of its token, and that is what a change names.
        await Assert.That(storedId).IsNotEqualTo(session.SessionToken);
        await Assert.That(session.SessionId).IsEqualTo(storedId);
        await Assert.That(session.IsAffectedBy(AuthorityChange.Session(storedId))).IsTrue();
        await Assert.That(session.IsAffectedBy(AuthorityChange.Session("another-id"))).IsFalse();

        // A token connection has no session, and a session change carries no id that could match anything else.
        await Assert.That(Subject.IsAffectedBy(AuthorityChange.Session(storedId))).IsFalse();
        await Assert.That(new ConnectionSubject { Kind = ConnectionKind.SignalR }.IsAffectedBy(new AuthorityChange(AuthorityChangeKind.Session, Guid.Empty))).IsFalse();
    }

    [Test]
    [Arguments(AuthorityChangeKind.User)]
    [Arguments(AuthorityChangeKind.ApiToken)]
    [Arguments(AuthorityChangeKind.Device)]
    [Arguments(AuthorityChangeKind.PublicShare)]
    public async Task Change_SurvivesTheTripOverRedis(AuthorityChangeKind kind)
    {
        var change = new AuthorityChange(kind, Guid.NewGuid());

        var bytes = MessagePackSerializer.Serialize(AuthorityChangedMessage.From(change));
        var received = MessagePackSerializer.Deserialize<AuthorityChangedMessage>(bytes).ToChange();

        await Assert.That(received).IsEqualTo(change);
    }

    [Test]
    public async Task SessionChange_SurvivesTheTripOverRedis()
    {
        var change = AuthorityChange.Session("stored-id");

        var bytes = MessagePackSerializer.Serialize(AuthorityChangedMessage.From(change));
        var received = MessagePackSerializer.Deserialize<AuthorityChangedMessage>(bytes).ToChange();

        await Assert.That(received).IsEqualTo(change);
    }

    [Test]
    public async Task AnonymousSubject_IsNotAffectedByAnEmptyId()
    {
        var guest = new ConnectionSubject { Kind = ConnectionKind.SignalR };

        await Assert.That(guest.IsAffectedBy(new AuthorityChange(AuthorityChangeKind.User, Guid.Empty))).IsFalse();
    }

    [Test]
    public async Task ToString_LeavesOutTheCredentials()
    {
        var subject = new ConnectionSubject
        {
            Kind = ConnectionKind.HubSocket,
            DeviceId = Guid.NewGuid(),
            SessionToken = "secret-session-token",
            HubToken = "secret-hub-token"
        };

        var text = subject.ToString();

        await Assert.That(text).DoesNotContain("secret-session-token");
        await Assert.That(text).DoesNotContain("secret-hub-token");
        await Assert.That(text).DoesNotContain(subject.SessionId!);
        await Assert.That(text).Contains(subject.DeviceId.ToString()!);
    }
}
