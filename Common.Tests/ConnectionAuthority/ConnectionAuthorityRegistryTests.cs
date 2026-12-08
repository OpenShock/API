using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenShock.Common.ConnectionAuthority;

namespace OpenShock.Common.Tests.ConnectionAuthority;

public sealed class ConnectionAuthorityRegistryTests
{
    private sealed class FakeResolver : IGrantResolver
    {
        /// <summary>What the next check returns. Replace it to simulate a change in the database.</summary>
        public Func<ConnectionSubject, Task<Grant?>> Resolve { get; set; } = _ => Task.FromResult<Grant?>(Grant.Empty);

        public int Calls;

        public Task<Grant?> ResolveAsync(ConnectionSubject subject, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Resolve(subject);
        }
    }

    private sealed class FakeConnection : IAuthorizedConnection
    {
        public bool AcceptGrants { get; set; } = true;
        public int Closed;
        public RevokeReason? ClosedFor;
        public Grant? LastApplied;

        /// <summary>The task <c>CloseAsync</c> returns. Replace it to simulate a remote end that is slow to close.</summary>
        public Task Closing { get; set; } = Task.CompletedTask;

        public bool TryApplyGrant(Grant grant)
        {
            LastApplied = grant;
            return AcceptGrants;
        }

        public Task CloseAsync(RevokeReason reason)
        {
            ClosedFor = reason;
            Interlocked.Increment(ref Closed);
            return Closing;
        }
    }

    private static (ConnectionAuthorityRegistry Registry, FakeResolver Resolver) Create(TimeSpan? interval = null, TimeSpan? liveControlInterval = null)
    {
        var resolver = new FakeResolver();
        var services = new ServiceCollection();
        services.AddScoped<IGrantResolver>(_ => resolver);
        var provider = services.BuildServiceProvider();

        var options = Microsoft.Extensions.Options.Options.Create(new ConnectionAuthorityOptions
        {
            Interval = interval ?? TimeSpan.FromMinutes(1),
            LiveControlInterval = liveControlInterval ?? interval ?? TimeSpan.FromMinutes(1)
        });
        var registry = new ConnectionAuthorityRegistry(provider.GetRequiredService<IServiceScopeFactory>(), options, NullLogger<ConnectionAuthorityRegistry>.Instance)
        {
            StaleCheckRetryDelay = TimeSpan.Zero
        };
        return (registry, resolver);
    }

    private static LiveControlSubject LiveControl(Guid? userId = null, Guid? tokenId = null, Guid? deviceId = null, Guid? ownerId = null) => new(
        new ApiTokenCredential(userId ?? Guid.NewGuid(), tokenId ?? Guid.NewGuid()),
        deviceId ?? Guid.NewGuid(),
        ownerId ?? Guid.NewGuid());

    private static SignalRSubject SignalR(Guid? tokenId = null) => new(new ApiTokenCredential(Guid.NewGuid(), tokenId ?? Guid.NewGuid()));

    private static SignalRSubject OnPublicShare(ConnectionHandle handle, Guid publicShareId) =>
        (SignalRSubject)handle.Subject with { PublicShare = new PublicShareAccess(publicShareId, Guid.NewGuid(), PasswordStamp: null) };

    private static Guid? PublicShareOf(ConnectionSubject? subject) => (subject as SignalRSubject)?.PublicShare?.PublicShareId;

    /// <summary>Waits for the running check (and any rerun) to finish. Needed because Signal starts a check without waiting for it.</summary>
    private static Task Settle(ConnectionHandle handle) => handle.WhenIdleAsync();

    [Test]
    public async Task Register_LooksOnceAndKeepsTheGrant()
    {
        var (registry, resolver) = Create();
        var grant = new Grant { ExpiresAt = DateTime.UtcNow.AddHours(1) };
        resolver.Resolve = _ => Task.FromResult<Grant?>(grant);
        var connection = new FakeConnection();

        var (handle, result) = await registry.RegisterAsync(LiveControl(), connection);

        await Assert.That(result).IsEqualTo(RefreshResult.Valid);
        await Assert.That(handle.Grant).IsSameReferenceAs(grant);
        await Assert.That(handle.IsRevoked).IsFalse();
        await Assert.That(connection.Closed).IsEqualTo(0);
        await Assert.That(registry.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Register_NothingGranted_ClosesAndStopsTracking()
    {
        var (registry, resolver) = Create();
        resolver.Resolve = _ => Task.FromResult<Grant?>(null);
        var connection = new FakeConnection();

        var (handle, result) = await registry.RegisterAsync(LiveControl(), connection);

        await Assert.That(result).IsEqualTo(RefreshResult.Revoked);
        await Assert.That(handle.IsRevoked).IsTrue();
        await Assert.That(connection.Closed).IsEqualTo(1);
        await Assert.That(registry.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Refresh_ConnectionCannotGoOnUnderTheGrant_Closes()
    {
        var (registry, _) = Create();
        var connection = new FakeConnection { AcceptGrants = false };

        var (handle, result) = await registry.RegisterAsync(LiveControl(), connection);

        await Assert.That(result).IsEqualTo(RefreshResult.Revoked);
        await Assert.That(handle.Grant).IsNull();
        await Assert.That(connection.Closed).IsEqualTo(1);
    }

    [Test]
    public async Task Refresh_LookFails_KeepsTheGrantAndTheConnection()
    {
        var (registry, resolver) = Create();
        var connection = new FakeConnection();
        var (handle, _) = await registry.RegisterAsync(LiveControl(), connection);
        var before = handle.Grant;

        resolver.Resolve = _ => throw new InvalidOperationException("database is down");
        var result = await handle.RefreshAsync();

        await Assert.That(result).IsEqualTo(RefreshResult.Failed);
        await Assert.That(handle.Grant).IsSameReferenceAs(before);
        await Assert.That(handle.IsRevoked).IsFalse();
        await Assert.That(connection.Closed).IsEqualTo(0);
        await Assert.That(registry.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Signal_ReplacesTheGrantOfAffectedConnectionsOnly()
    {
        var (registry, resolver) = Create();
        var tokenId = Guid.NewGuid();
        var (affected, _) = await registry.RegisterAsync(LiveControl(tokenId: tokenId), new FakeConnection());
        var (other, _) = await registry.RegisterAsync(LiveControl(tokenId: Guid.NewGuid()), new FakeConnection());
        var otherBefore = other.Grant;

        var changed = new Grant { ExpiresAt = DateTime.UtcNow.AddHours(1) };
        resolver.Resolve = _ => Task.FromResult<Grant?>(changed);
        registry.Signal(AuthorityChange.ApiToken(tokenId));
        await Settle(affected);

        await Assert.That(affected.Grant).IsSameReferenceAs(changed);
        await Assert.That(other.Grant).IsSameReferenceAs(otherBefore);
    }

    [Test]
    public async Task Signal_NothingGrantedAnymore_ClosesOnce()
    {
        var (registry, resolver) = Create();
        var userId = Guid.NewGuid();
        var connection = new FakeConnection();
        var (handle, _) = await registry.RegisterAsync(LiveControl(userId: userId), connection);

        resolver.Resolve = _ => Task.FromResult<Grant?>(null);
        registry.Signal(AuthorityChange.User(userId));
        registry.Signal(AuthorityChange.User(userId));
        await Settle(handle);

        await Assert.That(handle.IsRevoked).IsTrue();
        await Assert.That(connection.Closed).IsEqualTo(1);
        await Assert.That(await handle.RefreshAsync()).IsEqualTo(RefreshResult.Revoked);
        await Assert.That(connection.Closed).IsEqualTo(1);
    }

    [Test]
    public async Task Signal_Session_ReachesTheConnectionsOfThatSession()
    {
        var (registry, resolver) = Create();
        var connection = new FakeConnection();
        var subject = new SignalRSubject(new SessionCredential(Guid.NewGuid(), "session-a"));
        var (handle, _) = await registry.RegisterAsync(subject, connection);

        resolver.Resolve = _ => Task.FromResult<Grant?>(null);
        registry.Signal(AuthorityChange.Session("session-b"));
        await Settle(handle);
        await Assert.That(handle.IsRevoked).IsFalse();

        registry.Signal(AuthorityChange.Session("session-a"));
        await Settle(handle);
        await Assert.That(handle.IsRevoked).IsTrue();
    }

    /// <summary>
    /// The reason for the version counter: a check that read the old state is still running when the change
    /// arrives. Its result must not be the final one.
    /// </summary>
    [Test]
    public async Task Signal_DuringARunningLook_LooksAgainAndTheLaterReadWins()
    {
        var (registry, resolver) = Create();
        var deviceId = Guid.NewGuid();
        var (handle, _) = await registry.RegisterAsync(LiveControl(deviceId: deviceId), new FakeConnection());

        var stale = new Grant { ExpiresAt = DateTime.UtcNow.AddHours(1) };
        var current = new Grant { ExpiresAt = DateTime.UtcNow.AddHours(2) };
        var staleReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStaleRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var reads = 0;
        resolver.Resolve = async _ =>
        {
            if (Interlocked.Increment(ref reads) > 1) return current;

            staleReadStarted.SetResult();
            await releaseStaleRead.Task;
            return stale;
        };

        var first = handle.RefreshAsync();
        await staleReadStarted.Task;

        // The change is saved and announced while the first check is still running with the old state it read.
        registry.Signal(AuthorityChange.Device(deviceId));
        releaseStaleRead.SetResult();
        await first;

        await Assert.That(reads).IsEqualTo(2);
        await Assert.That(handle.Grant).IsSameReferenceAs(current);
    }

    /// <summary>
    /// Signal marks the grant stale first and requests a check second. The running check can finish between the
    /// two. A caller awaiting that check must not be told the connection is valid based on what it read before the change.
    /// </summary>
    [Test]
    public async Task Invalidate_DuringARunningLook_IsNotAnsweredFromThatLook()
    {
        var (registry, resolver) = Create();
        var (handle, _) = await registry.RegisterAsync(LiveControl(), new FakeConnection());

        var stale = new Grant { ExpiresAt = DateTime.UtcNow.AddHours(1) };
        var current = new Grant { ExpiresAt = DateTime.UtcNow.AddHours(2) };
        var staleReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStaleRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var reads = 0;
        resolver.Resolve = async _ =>
        {
            if (Interlocked.Increment(ref reads) > 1) return current;

            staleReadStarted.SetResult();
            await releaseStaleRead.Task;
            return stale;
        };

        var waiting = handle.RefreshAsync();
        await staleReadStarted.Task;

        handle.Invalidate();
        releaseStaleRead.SetResult();

        await Assert.That(await waiting).IsEqualTo(RefreshResult.Valid);
        await Assert.That(reads).IsEqualTo(2);
        await Assert.That(handle.Grant).IsSameReferenceAs(current);
    }

    [Test]
    public async Task EnsureFresh_GrantExpiredSinceTheLastLook_LooksAgain()
    {
        var (registry, resolver) = Create();
        resolver.Resolve = _ => Task.FromResult<Grant?>(new Grant { ExpiresAt = DateTime.UtcNow.AddSeconds(-1) });
        var connection = new FakeConnection();
        var (handle, _) = await registry.RegisterAsync(SignalR(), connection);
        var callsAfterRegister = resolver.Calls;

        // The connection was checked a moment ago, but its grant has expired since. The check finds the token expired.
        resolver.Resolve = _ => Task.FromResult<Grant?>(null);
        await Assert.That(await handle.EnsureFreshAsync(TimeSpan.FromMinutes(1))).IsEqualTo(RefreshResult.Revoked);
        await Assert.That(resolver.Calls).IsEqualTo(callsAfterRegister + 1);
        await Assert.That(connection.Closed).IsEqualTo(1);
        await Assert.That(connection.ClosedFor).IsEqualTo(RevokeReason.AccessLost);
    }

    /// <summary>
    /// An expired grant gives the connection nothing to keep. When the lookup keeps failing, the connection is
    /// closed, the same as one with a stale grant.
    /// </summary>
    [Test]
    public async Task Sweep_GrantExpired_CheckFails_Closes()
    {
        var (registry, resolver) = Create();
        resolver.Resolve = _ => Task.FromResult<Grant?>(new Grant { ExpiresAt = DateTime.UtcNow.AddSeconds(-1) });
        var connection = new FakeConnection();
        var (handle, _) = await registry.RegisterAsync(SignalR(), connection);

        resolver.Resolve = _ => throw new InvalidOperationException("database is down");
        registry.Sweep(DateTime.UtcNow);
        await Settle(handle);

        await Assert.That(handle.IsRevoked).IsTrue();
        await Assert.That(connection.Closed).IsEqualTo(1);
        await Assert.That(connection.ClosedFor).IsEqualTo(RevokeReason.CouldNotVerify);
    }

    [Test]
    public async Task EnsureFresh_LooksAgainOnlyOnceTheLastLookIsTooOld()
    {
        var (registry, resolver) = Create();
        var (handle, _) = await registry.RegisterAsync(LiveControl(), new FakeConnection());
        var callsAfterRegister = resolver.Calls;

        await handle.EnsureFreshAsync(TimeSpan.FromMinutes(1));
        await Assert.That(resolver.Calls).IsEqualTo(callsAfterRegister);

        await handle.EnsureFreshAsync(TimeSpan.Zero);
        await Assert.That(resolver.Calls).IsEqualTo(callsAfterRegister + 1);
    }

    [Test]
    public async Task UpdateSubject_MakesTheNextUseLookAgain()
    {
        var (registry, resolver) = Create();
        var (handle, _) = await registry.RegisterAsync(SignalR(), new FakeConnection());
        var callsAfterRegister = resolver.Calls;

        var publicShareId = Guid.NewGuid();
        handle.UpdateSubject(OnPublicShare(handle, publicShareId));
        await handle.EnsureFreshAsync(TimeSpan.FromMinutes(1));

        await Assert.That(resolver.Calls).IsEqualTo(callsAfterRegister + 1);
        await Assert.That(PublicShareOf(handle.Subject)).IsEqualTo(publicShareId);
    }

    [Test]
    public async Task Track_DoesNotLookUntilUsed()
    {
        var (registry, resolver) = Create();

        var handle = registry.Track(new SignalRSubject(Credential: null, new PublicShareAccess(Guid.NewGuid(), Guid.NewGuid(), PasswordStamp: null)), new FakeConnection());

        await Assert.That(resolver.Calls).IsEqualTo(0);
        await Assert.That(handle.WasCheckedWithin(TimeSpan.FromMinutes(1))).IsFalse();
    }

    /// <summary>
    /// The subject is replaced while a check of the old subject is running. That check must not make the grant
    /// look up to date. A caller awaiting it gets the result of a check of the new subject.
    /// </summary>
    [Test]
    public async Task UpdateSubject_DuringARunningCheck_IsNotAnsweredUntilTheNewSubjectIsChecked()
    {
        var (registry, resolver) = Create();
        var (handle, _) = await registry.RegisterAsync(SignalR(), new FakeConnection());

        var checkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkedSubjects = new List<ConnectionSubject>();
        resolver.Resolve = async subject =>
        {
            lock (checkedSubjects) checkedSubjects.Add(subject);
            checkStarted.TrySetResult();
            await releaseCheck.Task;
            return Grant.Empty;
        };

        var running = handle.RefreshAsync();
        await checkStarted.Task;

        var publicShareId = Guid.NewGuid();
        handle.UpdateSubject(OnPublicShare(handle, publicShareId));

        // The check of the old subject is still running. It does not cover the new subject.
        await Assert.That(handle.WasCheckedWithin(TimeSpan.FromMinutes(1))).IsFalse();
        await Assert.That(handle.Grant).IsNull();

        releaseCheck.SetResult();

        await Assert.That(await running).IsEqualTo(RefreshResult.Valid);
        await Assert.That(checkedSubjects.Count).IsEqualTo(2);
        await Assert.That(PublicShareOf(checkedSubjects[0])).IsNull();
        await Assert.That(PublicShareOf(checkedSubjects[1])).IsEqualTo(publicShareId);
        await Assert.That(handle.WasCheckedWithin(TimeSpan.FromMinutes(1))).IsTrue();
        await Assert.That(handle.Grant).IsNotNull();
    }

    /// <summary>
    /// When the lookup keeps failing after a change, the connection is closed. Its old grant can no longer be
    /// trusted and its new one cannot be read. Only the affected connection is closed.
    /// </summary>
    [Test]
    public async Task Signal_CheckFails_ClosesTheAffectedConnectionOnly()
    {
        var (registry, resolver) = Create();
        var tokenId = Guid.NewGuid();
        var connection = new FakeConnection();
        var (handle, _) = await registry.RegisterAsync(LiveControl(tokenId: tokenId), connection);
        var other = new FakeConnection();
        var (otherHandle, _) = await registry.RegisterAsync(LiveControl(), other);

        resolver.Resolve = _ => throw new InvalidOperationException("database is down");
        registry.Signal(AuthorityChange.ApiToken(tokenId));
        await Settle(handle);

        await Assert.That(handle.IsRevoked).IsTrue();
        await Assert.That(handle.RevokeReason).IsEqualTo(RevokeReason.CouldNotVerify);
        await Assert.That(handle.Grant).IsNull();
        await Assert.That(connection.Closed).IsEqualTo(1);
        await Assert.That(connection.ClosedFor).IsEqualTo(RevokeReason.CouldNotVerify);
        await Assert.That(await handle.RefreshAsync()).IsEqualTo(RefreshResult.Revoked);

        await Assert.That(otherHandle.IsRevoked).IsFalse();
        await Assert.That(otherHandle.Grant).IsNotNull();
        await Assert.That(other.Closed).IsEqualTo(0);
        await Assert.That(registry.Count).IsEqualTo(1);
    }

    /// <summary>
    /// A periodic check that fails leaves the connection open, unless a change arrived while it ran. The grant is
    /// then stale when the lookup fails, so the lookup is retried and the connection is closed when it keeps failing.
    /// </summary>
    [Test]
    public async Task Signal_DuringACheckThatFails_ClosesOnceTheCheckForItFails()
    {
        var (registry, resolver) = Create(interval: TimeSpan.Zero);
        var tokenId = Guid.NewGuid();
        var connection = new FakeConnection();
        var (handle, _) = await registry.RegisterAsync(SignalR(tokenId), connection);

        var firstCheckStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        resolver.Resolve = async _ =>
        {
            if (Interlocked.Increment(ref checks) == 1)
            {
                firstCheckStarted.SetResult();
                await releaseFirstCheck.Task;
            }

            throw new InvalidOperationException("database is down");
        };

        registry.Sweep(DateTime.UtcNow);
        await firstCheckStarted.Task;
        registry.Signal(AuthorityChange.ApiToken(tokenId));

        await Assert.That(connection.Closed).IsEqualTo(0);

        releaseFirstCheck.SetResult();
        await Settle(handle);

        // The change arrived before the periodic check failed, so that failure already counts as the first of
        // the four attempts.
        await Assert.That(checks).IsEqualTo(4);
        await Assert.That(handle.IsRevoked).IsTrue();
        await Assert.That(connection.Closed).IsEqualTo(1);
    }

    /// <summary>Replacing the subject makes the grant stale, the same as a change does. Failing lookups then close the connection.</summary>
    [Test]
    public async Task UpdateSubject_CheckFails_Closes()
    {
        var (registry, resolver) = Create();
        var connection = new FakeConnection();
        var (handle, _) = await registry.RegisterAsync(SignalR(), connection);

        resolver.Resolve = _ => throw new InvalidOperationException("database is down");
        handle.UpdateSubject(OnPublicShare(handle, Guid.NewGuid()));

        await Assert.That(await handle.EnsureFreshAsync(TimeSpan.FromMinutes(1))).IsEqualTo(RefreshResult.Revoked);
        await Assert.That(connection.Closed).IsEqualTo(1);
        await Assert.That(registry.Count).IsEqualTo(0);
    }

    /// <summary>An outage on its own closes nothing: with no change, a connection keeps its grant when the lookup fails.</summary>
    [Test]
    public async Task Sweep_CheckFailsWithNoChangeAnnounced_NeverCloses()
    {
        var (registry, resolver) = Create(interval: TimeSpan.Zero);
        var connection = new FakeConnection();
        var (handle, _) = await registry.RegisterAsync(SignalR(), connection);

        resolver.Resolve = _ => throw new InvalidOperationException("database is down");
        for (var i = 0; i < 3; i++)
        {
            registry.Sweep(DateTime.UtcNow);
            await Settle(handle);
        }

        await Assert.That(connection.Closed).IsEqualTo(0);
        await Assert.That(handle.Grant).IsNotNull();
    }

    /// <summary>A lookup that fails twice after a change and then succeeds does not close the connection.</summary>
    [Test]
    public async Task Signal_CheckFailsThenSucceedsOnRetry_KeepsTheConnection()
    {
        var (registry, resolver) = Create();
        var tokenId = Guid.NewGuid();
        var connection = new FakeConnection();
        var (handle, _) = await registry.RegisterAsync(LiveControl(tokenId: tokenId), connection);

        var updated = new Grant { ExpiresAt = DateTime.UtcNow.AddHours(1) };
        var attempts = 0;
        resolver.Resolve = _ => Interlocked.Increment(ref attempts) < 3
            ? throw new InvalidOperationException("database is down")
            : Task.FromResult<Grant?>(updated);

        registry.Signal(AuthorityChange.ApiToken(tokenId));
        await Settle(handle);

        await Assert.That(attempts).IsEqualTo(3);
        await Assert.That(handle.IsRevoked).IsFalse();
        await Assert.That(connection.Closed).IsEqualTo(0);
        await Assert.That(handle.Grant).IsSameReferenceAs(updated);
    }

    /// <summary>
    /// The subject is replaced during the last failing attempt for the old subject. Those failures say nothing
    /// about the new subject, so it is checked and not closed.
    /// </summary>
    [Test]
    public async Task Signal_SubjectReplacedDuringTheLastFailingAttempt_ChecksTheNewSubject()
    {
        var (registry, resolver) = Create();
        var tokenId = Guid.NewGuid();
        var publicShareId = Guid.NewGuid();
        var connection = new FakeConnection();
        var (handle, _) = await registry.RegisterAsync(SignalR(tokenId), connection);

        var attempts = 0;
        resolver.Resolve = subject =>
        {
            if (PublicShareOf(subject) == publicShareId) return Task.FromResult<Grant?>(Grant.Empty);

            // The fourth attempt is the last one before the connection would be closed.
            if (Interlocked.Increment(ref attempts) == 4) handle.UpdateSubject(OnPublicShare(handle, publicShareId));
            throw new InvalidOperationException("database is down");
        };

        registry.Signal(AuthorityChange.ApiToken(tokenId));
        await Settle(handle);

        await Assert.That(attempts).IsEqualTo(4);
        await Assert.That(handle.IsRevoked).IsFalse();
        await Assert.That(connection.Closed).IsEqualTo(0);
        await Assert.That(handle.Grant).IsNotNull();
    }

    /// <summary>
    /// A periodic check starts while the grant is still good and fails after the grant has expired. Whether the
    /// lookup must succeed is decided when it fails, so it is retried and the connection is closed.
    /// </summary>
    [Test]
    public async Task Sweep_GrantExpiresDuringACheckThatFails_Closes()
    {
        var (registry, resolver) = Create(interval: TimeSpan.Zero);
        resolver.Resolve = _ => Task.FromResult<Grant?>(new Grant { ExpiresAt = DateTime.UtcNow.AddMilliseconds(200) });
        var connection = new FakeConnection();
        var (handle, _) = await registry.RegisterAsync(SignalR(), connection);

        var checkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        resolver.Resolve = async _ =>
        {
            Interlocked.Increment(ref attempts);
            checkStarted.TrySetResult();

            // Fails only after the grant has expired.
            await Task.Delay(400);
            throw new InvalidOperationException("database is down");
        };

        registry.Sweep(DateTime.UtcNow);
        await checkStarted.Task;
        await Settle(handle);

        await Assert.That(attempts).IsEqualTo(4);
        await Assert.That(handle.IsRevoked).IsTrue();
        await Assert.That(connection.ClosedFor).IsEqualTo(RevokeReason.CouldNotVerify);
    }

    /// <summary>A guest connection is tracked without a first check. A change followed by failing lookups closes it too.</summary>
    [Test]
    public async Task Signal_TrackedButNeverChecked_CheckFails_Closes()
    {
        var (registry, resolver) = Create();
        var tokenId = Guid.NewGuid();
        var connection = new FakeConnection();
        var handle = registry.Track(SignalR(tokenId), connection);

        resolver.Resolve = _ => throw new InvalidOperationException("database is down");
        registry.Signal(AuthorityChange.ApiToken(tokenId));
        await Settle(handle);

        await Assert.That(handle.IsRevoked).IsTrue();
        await Assert.That(connection.Closed).IsEqualTo(1);
        await Assert.That(registry.Count).IsEqualTo(0);
    }

    [Test]
    public async Task SignalAll_ChecksFail_ClosesEveryConnection()
    {
        var (registry, resolver) = Create();
        var first = new FakeConnection();
        var (firstHandle, _) = await registry.RegisterAsync(LiveControl(), first);
        var second = new FakeConnection();
        var (secondHandle, _) = await registry.RegisterAsync(SignalR(), second);

        resolver.Resolve = _ => throw new InvalidOperationException("database is down");
        registry.SignalAll();
        await Settle(firstHandle);
        await Settle(secondHandle);

        await Assert.That(first.Closed).IsEqualTo(1);
        await Assert.That(second.Closed).IsEqualTo(1);
        await Assert.That(registry.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Sweep_ChecksEveryDueConnection_IdleHubConnectionsIncluded()
    {
        var (registry, resolver) = Create(interval: TimeSpan.Zero);
        var (liveControl, _) = await registry.RegisterAsync(LiveControl(), new FakeConnection());
        var (signalR, _) = await registry.RegisterAsync(SignalR(), new FakeConnection());
        var callsAfterRegister = resolver.Calls;

        registry.Sweep(DateTime.UtcNow);
        await Settle(liveControl);
        await Settle(signalR);

        await Assert.That(resolver.Calls).IsEqualTo(callsAfterRegister + 2);
    }

    [Test]
    public async Task Sweep_ChecksLiveControlOnItsOwnShorterInterval()
    {
        var (registry, resolver) = Create(interval: TimeSpan.FromHours(1), liveControlInterval: TimeSpan.FromMilliseconds(1));
        var (liveControl, _) = await registry.RegisterAsync(LiveControl(), new FakeConnection());
        var (signalR, _) = await registry.RegisterAsync(SignalR(), new FakeConnection());
        var callsAfterRegister = resolver.Calls;
        await Task.Delay(20);

        registry.Sweep(DateTime.UtcNow);
        await Settle(liveControl);
        await Settle(signalR);

        // Only the live control connection was due.
        await Assert.That(resolver.Calls).IsEqualTo(callsAfterRegister + 1);
    }

    [Test]
    public async Task Sweep_LeavesARecentlyCheckedConnectionAlone()
    {
        var (registry, resolver) = Create();
        var (handle, _) = await registry.RegisterAsync(LiveControl(), new FakeConnection());
        var callsAfterRegister = resolver.Calls;

        registry.Sweep(DateTime.UtcNow);
        await Settle(handle);

        await Assert.That(resolver.Calls).IsEqualTo(callsAfterRegister);
    }

    [Test]
    public async Task Sweep_ClosesAConnectionWhoseGrantExpired_WhateverItsKind()
    {
        var (registry, resolver) = Create();
        var expiresAt = DateTime.UtcNow.AddMinutes(5);
        resolver.Resolve = _ => Task.FromResult<Grant?>(new Grant { ExpiresAt = expiresAt });
        var connection = new FakeConnection();
        var (handle, _) = await registry.RegisterAsync(SignalR(), connection);

        // Not expired yet, and checked a moment ago, so the sweep does nothing.
        registry.Sweep(expiresAt.AddMinutes(-1));
        await Settle(handle);
        await Assert.That(handle.IsRevoked).IsFalse();

        // The token expires. No change is announced for an expiry.
        resolver.Resolve = _ => Task.FromResult<Grant?>(null);
        registry.Sweep(expiresAt.AddSeconds(1));
        await Settle(handle);

        await Assert.That(handle.IsRevoked).IsTrue();
        await Assert.That(connection.Closed).IsEqualTo(1);
    }

    /// <summary>SignalAll is used after a Redis outage, when any change may have been missed.</summary>
    [Test]
    public async Task SignalAll_ChecksEveryConnection()
    {
        var (registry, resolver) = Create();
        var liveControlConnection = new FakeConnection();
        var signalRConnection = new FakeConnection();
        var (liveControl, _) = await registry.RegisterAsync(LiveControl(), liveControlConnection);
        var (signalR, _) = await registry.RegisterAsync(SignalR(), signalRConnection);

        // The token was revoked during the outage, so no change arrived for it.
        resolver.Resolve = _ => Task.FromResult<Grant?>(null);
        registry.SignalAll();
        await Settle(liveControl);
        await Settle(signalR);

        await Assert.That(liveControl.IsRevoked).IsTrue();
        await Assert.That(liveControlConnection.Closed).IsEqualTo(1);
        await Assert.That(signalR.IsRevoked).IsTrue();
        await Assert.That(signalRConnection.Closed).IsEqualTo(1);
    }

    /// <summary>
    /// A check that started during the outage may have read the database before a missed change. It must not count
    /// as the check that SignalAll asks for.
    /// </summary>
    [Test]
    public async Task SignalAll_DuringARunningCheck_ChecksAgain()
    {
        var (registry, resolver) = Create();
        var connection = new FakeConnection();
        var (handle, _) = await registry.RegisterAsync(LiveControl(), connection);

        var staleReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStaleRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        resolver.Resolve = async _ =>
        {
            if (Interlocked.Increment(ref reads) > 1) return null;

            staleReadStarted.SetResult();
            await releaseStaleRead.Task;
            return Grant.Empty;
        };

        var running = handle.RefreshAsync();
        await staleReadStarted.Task;

        registry.SignalAll();
        releaseStaleRead.SetResult();
        await running;

        await Assert.That(reads).IsEqualTo(2);
        await Assert.That(handle.IsRevoked).IsTrue();
        await Assert.That(connection.Closed).IsEqualTo(1);
    }

    [Test]
    public async Task CloseAll_RevokesEveryConnection_WithoutWaitingForThemToClose()
    {
        var (registry, _) = Create();
        var neverClosed = new TaskCompletionSource();
        var stalled = new FakeConnection { Closing = neverClosed.Task };
        var other = new FakeConnection();
        var (stalledHandle, _) = await registry.RegisterAsync(SignalR(), stalled);
        var (otherHandle, _) = await registry.RegisterAsync(LiveControl(), other);

        registry.CloseAll();

        await Assert.That(stalledHandle.IsRevoked).IsTrue();
        await Assert.That(otherHandle.IsRevoked).IsTrue();
        await Assert.That(stalled.Closed).IsEqualTo(1);
        await Assert.That(other.Closed).IsEqualTo(1);
        await Assert.That(other.ClosedFor).IsEqualTo(RevokeReason.CouldNotVerify);
        await Assert.That(registry.Count).IsEqualTo(0);
    }

    /// <summary>A check that finds the connection valid does not undo a CloseAll that happened while it ran.</summary>
    [Test]
    public async Task Register_ClosedWhileTheFirstCheckRuns_IsRevoked()
    {
        var (registry, resolver) = Create();
        var checkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        resolver.Resolve = async _ =>
        {
            checkStarted.SetResult();
            await releaseCheck.Task;
            return Grant.Empty;
        };
        var connection = new FakeConnection();

        var registering = registry.RegisterAsync(LiveControl(), connection);
        await checkStarted.Task;

        registry.CloseAll();
        releaseCheck.SetResult();
        var (handle, result) = await registering;

        await Assert.That(result).IsEqualTo(RefreshResult.Revoked);
        await Assert.That(handle.IsRevoked).IsTrue();
        await Assert.That(handle.Grant).IsNull();
        await Assert.That(connection.Closed).IsEqualTo(1);
        await Assert.That(registry.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Dispose_StopsTrackingWithoutClosing()
    {
        var (registry, _) = Create();
        var connection = new FakeConnection();
        var (handle, _) = await registry.RegisterAsync(LiveControl(), connection);

        handle.Dispose();

        await Assert.That(registry.Count).IsEqualTo(0);
        await Assert.That(connection.Closed).IsEqualTo(0);
    }
}
