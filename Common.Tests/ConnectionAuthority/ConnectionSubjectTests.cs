using MessagePack;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Constants;

namespace OpenShock.Common.Tests.ConnectionAuthority;

public sealed class ConnectionSubjectTests
{
    [Test]
    public async Task ShareChangeOnlyRefreshesRecipientOnThatHub()
    {
        var change = AuthorityChange.UserShare(Device, User);
        await Assert.That(LiveControl.IsAffectedBy(change)).IsTrue();
        await Assert.That(new LiveControlSubject(new SessionCredential(User, "test"), Device, Owner).IsAffectedBy(change)).IsTrue();
        await Assert.That(LiveControl.IsAffectedBy(AuthorityChange.UserShare(Device, Owner))).IsFalse();
        await Assert.That(LiveControl.IsAffectedBy(AuthorityChange.UserShare(Share, User))).IsFalse();
        await Assert.That(HubSocket.IsAffectedBy(change)).IsFalse();
    }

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

        // A change of another kind with the same id does not match.
        await Assert.That(LiveControl.IsAffectedBy(AuthorityChange.Device(Token))).IsFalse();
        await Assert.That(LiveControl.IsAffectedBy(AuthorityChange.ApiToken(Device))).IsFalse();
        await Assert.That(OnPublicShare.IsAffectedBy(AuthorityChange.PublicShare(User))).IsFalse();

        // A change to something this kind of connection does not depend on does not match.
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

        // A session is stored under the hash of its token. A session change carries that hash.
        await Assert.That(storedId).IsNotEqualTo(credential.SessionToken);
        await Assert.That(credential.SessionId).IsEqualTo(storedId);
        await Assert.That(session.IsAffectedBy(AuthorityChange.Session(storedId))).IsTrue();
        await Assert.That(session.IsAffectedBy(AuthorityChange.Session("another-id"))).IsFalse();

        // A connection that authenticated with an API token has no session, so no session change matches it.
        await Assert.That(LiveControl.IsAffectedBy(AuthorityChange.Session(storedId))).IsFalse();
    }

    public static IEnumerable<Func<AuthorityChange>> EveryKindOfChange()
    {
        yield return () => AuthorityChange.User(Guid.NewGuid());
        yield return () => AuthorityChange.Session("stored-id");
        yield return () => AuthorityChange.ApiToken(Guid.NewGuid());
        yield return () => AuthorityChange.Device(Guid.NewGuid());
        yield return () => AuthorityChange.UserShare(Guid.NewGuid(), Guid.NewGuid());
        yield return () => AuthorityChange.PublicShare(Guid.NewGuid());
    }

    [Test]
    [MethodDataSource(nameof(EveryKindOfChange))]
    public async Task Change_SurvivesTheTripOverRedis(AuthorityChange change)
    {
        var bytes = MessagePackSerializer.Serialize(change);
        var received = MessagePackSerializer.Deserialize<AuthorityChange>(bytes);

        await Assert.That(received).IsEqualTo(change);
        await Assert.That(received.GetType()).IsEqualTo(change.GetType());
    }

    [Test]
    public async Task SessionChange_DoesNotPrintTheSessionId()
    {
        await Assert.That(AuthorityChange.Session("stored-id").ToString()).DoesNotContain("stored-id");
    }

    [Test]
    public async Task Guest_IsNotAffectedByAnEmptyId()
    {
        var guest = new SignalRSubject(Credential: null, new PublicShareAccess(Share, ShareOwner, PasswordStamp: null));

        await Assert.That(guest.IsAffectedBy(AuthorityChange.User(Guid.Empty))).IsFalse();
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
