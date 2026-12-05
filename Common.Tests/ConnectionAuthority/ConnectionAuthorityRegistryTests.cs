using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenShock.Common.ConnectionAuthority;

namespace OpenShock.Common.Tests.ConnectionAuthority;

public sealed class ConnectionAuthorityRegistryTests
{
    private sealed class FakeResolver : IGrantResolver
    {
        /// <summary>What the next look returns. Replace to simulate a change in the database.</summary>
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
        public Grant? LastApplied;

        /// <summary>When closing is done. Replace for a connection whose other end takes its time.</summary>
        public Task Closing { get; set; } = Task.CompletedTask;

        public bool TryApplyGrant(Grant grant)
        {
            LastApplied = grant;
            return AcceptGrants;
        }

        public Task CloseAsync()
        {
            Interlocked.Increment(ref Closed);
            return Closing;
        }
    }

    /// <summary>Elapsed time that only passes when a test says so.</summary>
    private sealed class ManualTime : TimeProvider
    {
        private long _timestamp = TimeSpan.TicksPerHour;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _timestamp, by.Ticks);
    }

    private static (ConnectionAuthorityRegistry Registry, FakeResolver Resolver) Create(TimeSpan? interval = null, TimeSpan? liveControlInterval = null, TimeSpan? closeAfterChangeUnchecked = null, TimeProvider? time = null)
    {
        var resolver = new FakeResolver();
        var services = new ServiceCollection();
        services.AddScoped<IGrantResolver>(_ => resolver);
        var provider = services.BuildServiceProvider();

        var options = Microsoft.Extensions.Options.Options.Create(new ConnectionAuthorityOptions
        {
            Interval = interval ?? TimeSpan.FromMinutes(1),
            LiveControlInterval = liveControlInterval ?? interval ?? TimeSpan.FromMinutes(1),
            CloseAfterChangeUnchecked = closeAfterChangeUnchecked ?? TimeSpan.FromHours(1)
        });
        var registry = new ConnectionAuthorityRegistry(provider.GetRequiredService<IServiceScopeFactory>(), options, NullLogger<ConnectionAuthorityRegistry>.Instance)
        {
            Time = time ?? TimeProvider.System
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

    /// <summary>Signals only start a look; this waits for it (and any rerun) to finish.</summary>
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
    /// The case the per-connection ordering exists for: a look that read the old state is still running when the
    /// change is announced. It must not have the last word.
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

        // The change is committed and announced while the first look still holds what it read before.
        registry.Signal(AuthorityChange.Device(deviceId));
        releaseStaleRead.SetResult();
        await first;

        await Assert.That(reads).IsEqualTo(2);
        await Assert.That(handle.Grant).IsSameReferenceAs(current);
    }

    /// <summary>
    /// The change is counted before its check is requested, and the running check can finish in between. Whoever
    /// waits for that check must not be told the connection is good on what it read before the change.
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

        // Checked a moment ago, but what that granted has ended since. The lookup cannot be made right now.
        resolver.Resolve = _ => throw new InvalidOperationException("database is down");
        await Assert.That(await handle.EnsureFreshAsync(TimeSpan.FromMinutes(1))).IsEqualTo(RefreshResult.Failed);
        await Assert.That(resolver.Calls).IsEqualTo(callsAfterRegister + 1);

        // And once it can, the token is found expired.
        resolver.Resolve = _ => Task.FromResult<Grant?>(null);
        await Assert.That(await handle.EnsureFreshAsync(TimeSpan.FromMinutes(1))).IsEqualTo(RefreshResult.Revoked);
        await Assert.That(connection.Closed).IsEqualTo(1);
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
    /// A connection gets its second subject while a check of the first is still running. That check must not make
    /// the new subject count as checked: whoever waits for it gets the answer of a check of the new subject.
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

        // The check of the old subject is still running, and says nothing about the new one.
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

    [Test]
    public async Task Signal_CheckFails_NothingIsGrantedUntilACheckSucceeds()
    {
        var (registry, resolver) = Create();
        var tokenId = Guid.NewGuid();
        var connection = new FakeConnection();
        var (handle, _) = await registry.RegisterAsync(LiveControl(tokenId: tokenId), connection);

        resolver.Resolve = _ => throw new InvalidOperationException("database is down");
        registry.Signal(AuthorityChange.ApiToken(tokenId));
        await Settle(handle);

        await Assert.That(handle.IsRevoked).IsFalse();
        await Assert.That(connection.Closed).IsEqualTo(0);
        await Assert.That(handle.Grant).IsNull();
        await Assert.That(handle.WasCheckedWithin(TimeSpan.FromMinutes(1))).IsFalse();
        await Assert.That(await handle.EnsureFreshAsync(TimeSpan.FromMinutes(1))).IsEqualTo(RefreshResult.Failed);

        // The database is back, and the token is indeed gone. Nothing announces it a second time.
        resolver.Resolve = _ => Task.FromResult<Grant?>(null);
        registry.Sweep(DateTime.UtcNow);
        await Settle(handle);

        await Assert.That(handle.IsRevoked).IsTrue();
        await Assert.That(connection.Closed).IsEqualTo(1);
    }

    [Test]
    public async Task Signal_CheckFails_ThenSucceeds_GrantsAgain()
    {
        var (registry, resolver) = Create();
        var tokenId = Guid.NewGuid();
        var (handle, _) = await registry.RegisterAsync(LiveControl(tokenId: tokenId), new FakeConnection());

        resolver.Resolve = _ => throw new InvalidOperationException("database is down");
        registry.Signal(AuthorityChange.ApiToken(tokenId));
        await Settle(handle);
        await Assert.That(handle.Grant).IsNull();

        var paused = new Grant { ExpiresAt = DateTime.UtcNow.AddHours(1) };
        resolver.Resolve = _ => Task.FromResult<Grant?>(paused);
        registry.Sweep(DateTime.UtcNow);
        await Settle(handle);

        await Assert.That(handle.Grant).IsSameReferenceAs(paused);
        await Assert.That(handle.WasCheckedWithin(TimeSpan.FromMinutes(1))).IsTrue();
    }

    /// <summary>
    /// Such a connection may do nothing, but is still sent what is pushed to its user or public share. That is not
    /// put up with for longer than the limit.
    /// </summary>
    [Test]
    public async Task Sweep_ChangeStillUncheckedAfterTheLimit_Closes()
    {
        var time = new ManualTime();
        var (registry, resolver) = Create(closeAfterChangeUnchecked: TimeSpan.FromSeconds(15), time: time);
        var tokenId = Guid.NewGuid();
        var connection = new FakeConnection();
        var (handle, _) = await registry.RegisterAsync(SignalR(tokenId), connection);
        var other = new FakeConnection();
        await registry.RegisterAsync(SignalR(), other);

        resolver.Resolve = _ => throw new InvalidOperationException("database is down");
        registry.Signal(AuthorityChange.ApiToken(tokenId));
        await Settle(handle);

        // Within the limit it stays, and is checked again.
        time.Advance(TimeSpan.FromSeconds(14));
        var callsBefore = resolver.Calls;
        registry.Sweep(DateTime.UtcNow);
        await Settle(handle);
        await Assert.That(resolver.Calls).IsEqualTo(callsBefore + 1);
        await Assert.That(connection.Closed).IsEqualTo(0);

        time.Advance(TimeSpan.FromSeconds(1));
        registry.Sweep(DateTime.UtcNow);

        await Assert.That(handle.IsRevoked).IsTrue();
        await Assert.That(connection.Closed).IsEqualTo(1);
        await Assert.That(other.Closed).IsEqualTo(0);
        await Assert.That(registry.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Sweep_ChangeCheckedWithinTheLimit_Stays()
    {
        var time = new ManualTime();
        var (registry, resolver) = Create(closeAfterChangeUnchecked: TimeSpan.FromSeconds(15), time: time);
        var tokenId = Guid.NewGuid();
        var connection = new FakeConnection();
        var (handle, _) = await registry.RegisterAsync(SignalR(tokenId), connection);

        resolver.Resolve = _ => throw new InvalidOperationException("database is down");
        registry.Signal(AuthorityChange.ApiToken(tokenId));
        await Settle(handle);

        time.Advance(TimeSpan.FromSeconds(14));
        resolver.Resolve = _ => Task.FromResult<Grant?>(Grant.Empty);
        registry.Sweep(DateTime.UtcNow);
        await Settle(handle);

        time.Advance(TimeSpan.FromMinutes(1));
        registry.Sweep(DateTime.UtcNow);

        await Assert.That(connection.Closed).IsEqualTo(0);
        await Assert.That(handle.Grant).IsNotNull();
    }

    /// <summary>
    /// The limit is acted on as things are when the connection would be closed. A check that got through after
    /// the limit, but before the sweep came by, has settled the change.
    /// </summary>
    [Test]
    public async Task Sweep_ChangeCheckedAfterTheLimitButBeforeTheSweep_Stays()
    {
        var time = new ManualTime();
        var (registry, resolver) = Create(closeAfterChangeUnchecked: TimeSpan.FromSeconds(15), time: time);
        var tokenId = Guid.NewGuid();
        var connection = new FakeConnection();
        var (handle, _) = await registry.RegisterAsync(SignalR(tokenId), connection);

        resolver.Resolve = _ => throw new InvalidOperationException("database is down");
        registry.Signal(AuthorityChange.ApiToken(tokenId));
        await Settle(handle);

        time.Advance(TimeSpan.FromSeconds(20));
        resolver.Resolve = _ => Task.FromResult<Grant?>(Grant.Empty);
        await Assert.That(await handle.RefreshAsync()).IsEqualTo(RefreshResult.Valid);

        registry.Sweep(DateTime.UtcNow);

        await Assert.That(handle.IsRevoked).IsFalse();
        await Assert.That(connection.Closed).IsEqualTo(0);
        await Assert.That(registry.Count).IsEqualTo(1);
    }

    /// <summary>
    /// A change announced while an older check runs is not covered by it. When that check succeeds, the newer
    /// change has still waited since it was announced, not since the check finished.
    /// </summary>
    [Test]
    public async Task Sweep_ChangeAnnouncedDuringACheckThatSucceeds_KeepsItsOwnLimit()
    {
        var time = new ManualTime();
        var (registry, resolver) = Create(closeAfterChangeUnchecked: TimeSpan.FromSeconds(15), time: time);
        var tokenId = Guid.NewGuid();
        var connection = new FakeConnection();
        var (handle, _) = await registry.RegisterAsync(SignalR(tokenId), connection);

        // The check of the first change takes a while and then succeeds. Every check after it fails.
        var firstCheckStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        resolver.Resolve = async _ =>
        {
            if (Interlocked.Increment(ref checks) > 1) throw new InvalidOperationException("database is down");

            firstCheckStarted.SetResult();
            await releaseFirstCheck.Task;
            return Grant.Empty;
        };

        registry.Signal(AuthorityChange.ApiToken(tokenId));
        await firstCheckStarted.Task;

        // The second change, 5 seconds in. The first check finishes at 14 seconds, and the one for the second
        // change that follows it fails.
        time.Advance(TimeSpan.FromSeconds(5));
        registry.Signal(AuthorityChange.ApiToken(tokenId));
        time.Advance(TimeSpan.FromSeconds(9));
        releaseFirstCheck.SetResult();
        await Settle(handle);
        await Assert.That(handle.Grant).IsNull();

        // At 19 seconds the second change has gone unchecked for 14.
        time.Advance(TimeSpan.FromSeconds(5));
        registry.Sweep(DateTime.UtcNow);
        await Settle(handle);
        await Assert.That(connection.Closed).IsEqualTo(0);

        // At 20 seconds for 15, though the first check succeeded only 6 seconds ago.
        time.Advance(TimeSpan.FromSeconds(1));
        registry.Sweep(DateTime.UtcNow);

        await Assert.That(handle.IsRevoked).IsTrue();
        await Assert.That(connection.Closed).IsEqualTo(1);
    }

    /// <summary>An outage alone drops nobody: without a change announced for it, a connection keeps what it had.</summary>
    [Test]
    public async Task Sweep_CheckFailsWithNoChangeAnnounced_NeverCloses()
    {
        var (registry, resolver) = Create(interval: TimeSpan.Zero, closeAfterChangeUnchecked: TimeSpan.Zero);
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

    /// <summary>A check that has not had its turn yet is not a check that failed.</summary>
    [Test]
    public async Task Sweep_ChangeNotCheckedYet_DoesNotClose()
    {
        var (registry, resolver) = Create(closeAfterChangeUnchecked: TimeSpan.Zero);
        var tokenId = Guid.NewGuid();
        var connection = new FakeConnection();
        var (handle, _) = await registry.RegisterAsync(SignalR(tokenId), connection);

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        resolver.Resolve = async _ =>
        {
            await release.Task;
            return Grant.Empty;
        };
        registry.Signal(AuthorityChange.ApiToken(tokenId));
        registry.Sweep(DateTime.UtcNow);

        await Assert.That(connection.Closed).IsEqualTo(0);

        release.SetResult();
        await Settle(handle);
        await Assert.That(handle.Grant).IsNotNull();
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

        // Not yet: nothing to do for a connection that was just checked.
        registry.Sweep(expiresAt.AddMinutes(-1));
        await Settle(handle);
        await Assert.That(handle.IsRevoked).IsFalse();

        // The token reached its expiry, which nothing announces.
        resolver.Resolve = _ => Task.FromResult<Grant?>(null);
        registry.Sweep(expiresAt.AddSeconds(1));
        await Settle(handle);

        await Assert.That(handle.IsRevoked).IsTrue();
        await Assert.That(connection.Closed).IsEqualTo(1);
    }

    /// <summary>After a Redis outage, when any change may have gone unheard.</summary>
    [Test]
    public async Task SignalAll_ChecksEveryConnection()
    {
        var (registry, resolver) = Create();
        var liveControlConnection = new FakeConnection();
        var signalRConnection = new FakeConnection();
        var (liveControl, _) = await registry.RegisterAsync(LiveControl(), liveControlConnection);
        var (signalR, _) = await registry.RegisterAsync(SignalR(), signalRConnection);

        // Revoked while nothing could be heard.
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
    /// A check that started during the outage may have read before a change nobody heard. It must not count as
    /// the check the reconnect asks for.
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
        await Assert.That(registry.Count).IsEqualTo(0);
    }

    /// <summary>A check that finds the connection good does not undo a close that happened while it ran.</summary>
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
