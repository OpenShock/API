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

    private static readonly ApiTokenCredential ByToken = new(User, Token);

    private static readonly LiveControlSubject LiveControl = new(ByToken, Device, Owner);

    private static readonly SignalRSubject OnPublicShare = new(ByToken, new PublicShareAccess(Share, ShareOwner, PasswordStamp: null));

    private static readonly HubSocketSubject HubSocket = new(Device, Owner, "hub-token");

    [Test]
    public async Task UserChange_AffectsTheUserTheHubOwnerAndTheShareOwner()
    {
        await Assert.That(LiveControl.IsAffectedBy(AuthorityChange.User(User))).IsTrue();
        await Assert.That(LiveControl.IsAffectedBy(AuthorityChange.User(Owner))).IsTrue();
        await Assert.That(LiveControl.IsAffectedBy(AuthorityChange.User(Guid.NewGuid()))).IsFalse();

        await Assert.That(OnPublicShare.IsAffectedBy(AuthorityChange.User(User))).IsTrue();
        await Assert.That(OnPublicShare.IsAffectedBy(AuthorityChange.User(ShareOwner))).IsTrue();
        await Assert.That(OnPublicShare.IsAffectedBy(AuthorityChange.User(Owner))).IsFalse();

        await Assert.That(HubSocket.IsAffectedBy(AuthorityChange.User(Owner))).IsTrue();
        await Assert.That(HubSocket.IsAffectedBy(AuthorityChange.User(User))).IsFalse();
    }

    [Test]
    public async Task OtherChanges_AffectOnlyTheirOwnKindOfId()
    {
        await Assert.That(LiveControl.IsAffectedBy(AuthorityChange.ApiToken(Token))).IsTrue();
        await Assert.That(LiveControl.IsAffectedBy(AuthorityChange.Device(Device))).IsTrue();
        await Assert.That(HubSocket.IsAffectedBy(AuthorityChange.Device(Device))).IsTrue();
        await Assert.That(OnPublicShare.IsAffectedBy(AuthorityChange.ApiToken(Token))).IsTrue();
        await Assert.That(OnPublicShare.IsAffectedBy(AuthorityChange.PublicShare(Share))).IsTrue();

        // The same id under another kind is a different thing.
        await Assert.That(LiveControl.IsAffectedBy(AuthorityChange.Device(Token))).IsFalse();
        await Assert.That(LiveControl.IsAffectedBy(AuthorityChange.ApiToken(Device))).IsFalse();
        await Assert.That(OnPublicShare.IsAffectedBy(AuthorityChange.PublicShare(User))).IsFalse();

        // And a kind of connection is not affected by what it does not depend on.
        await Assert.That(LiveControl.IsAffectedBy(AuthorityChange.PublicShare(Share))).IsFalse();
        await Assert.That(HubSocket.IsAffectedBy(AuthorityChange.ApiToken(Token))).IsFalse();
        await Assert.That(OnPublicShare.IsAffectedBy(AuthorityChange.Device(Device))).IsFalse();
    }

    [Test]
    public async Task SessionChange_AffectsOnlyConnectionsOfThatSession()
    {
        var credential = new SessionCredential(User, new string('t', AuthConstants.GeneratedTokenLength));
        var session = new SignalRSubject(credential);
        var storedId = SessionIds.FromToken(credential.SessionToken);

        // A session is stored under the hash of its token, and that is what a change names.
        await Assert.That(storedId).IsNotEqualTo(credential.SessionToken);
        await Assert.That(credential.SessionId).IsEqualTo(storedId);
        await Assert.That(session.IsAffectedBy(AuthorityChange.Session(storedId))).IsTrue();
        await Assert.That(session.IsAffectedBy(AuthorityChange.Session("another-id"))).IsFalse();

        // A token connection has no session, and a session change carries no id that could match anything else.
        await Assert.That(LiveControl.IsAffectedBy(AuthorityChange.Session(storedId))).IsFalse();
        await Assert.That(new SignalRSubject(Credential: null).IsAffectedBy(new AuthorityChange(AuthorityChangeKind.Session, Guid.Empty))).IsFalse();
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
    public async Task Guest_IsNotAffectedByAnEmptyId()
    {
        var guest = new SignalRSubject(Credential: null, new PublicShareAccess(Share, ShareOwner, PasswordStamp: null));

        await Assert.That(guest.IsAffectedBy(new AuthorityChange(AuthorityChangeKind.User, Guid.Empty))).IsFalse();
        await Assert.That(guest.IsAffectedBy(AuthorityChange.User(ShareOwner))).IsTrue();
    }

    [Test]
    public async Task ToString_LeavesOutTheCredentials()
    {
        var session = new SessionCredential(User, "secret-session-token");
        ConnectionSubject[] subjects =
        [
            new SignalRSubject(session),
            new LiveControlSubject(session, Device, Owner),
            new HubSocketSubject(Device, Owner, "secret-hub-token")
        ];

        foreach (var subject in subjects)
        {
            var text = subject.ToString();

            await Assert.That(text).DoesNotContain("secret-session-token");
            await Assert.That(text).DoesNotContain("secret-hub-token");
            await Assert.That(text).DoesNotContain(session.SessionId);
        }

        await Assert.That(session.ToString()).DoesNotContain("secret-session-token");
        await Assert.That(subjects[2].ToString()).Contains(Device.ToString());
    }
}
