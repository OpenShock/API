using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenShock.Common.ConnectionAuthority;

namespace OpenShock.Common.Tests.ConnectionAuthority;

public sealed class AuthorityChangeReaderTests
{
    /// <summary>An in-memory log (a list). It can simulate what happens to the real one: being trimmed, lost, or unreachable.</summary>
    private sealed class FakeLog : IAuthorityChangeLog
    {
        private readonly List<LogEntry> _entries = [];
        private long _next = 1;

        public bool Unreachable { get; set; }

        public Task AppendAsync(AuthorityChange change)
        {
            _entries.Add(new LogEntry(new LogPosition(_next++, 0), change));
            return Task.CompletedTask;
        }

        public void AppendUnreadable() => _entries.Add(new LogEntry(new LogPosition(_next++, 0), Change: null, Unreadable: true));

        public Task<LogPosition> MarkAsync()
        {
            ThrowIfUnreachable();
            var position = new LogPosition(_next++, 0);
            _entries.Add(new LogEntry(position, Change: null));
            return Task.FromResult(position);
        }

        public Task<LogPosition?> OldestAsync()
        {
            ThrowIfUnreachable();
            return Task.FromResult<LogPosition?>(_entries.Count == 0 ? null : _entries[0].Position);
        }

        /// <summary>Runs once, just before the next read. Used to change the log between two reads.</summary>
        public Action? BeforeNextRead { get; set; }

        public Task<IReadOnlyList<LogEntry>> ReadAfterAsync(LogPosition position, int count)
        {
            ThrowIfUnreachable();

            var beforeRead = BeforeNextRead;
            BeforeNextRead = null;
            beforeRead?.Invoke();

            return Task.FromResult<IReadOnlyList<LogEntry>>(_entries.Where(e => e.Position.CompareTo(position) > 0).Take(count).ToArray());
        }

        public void TrimTo(int keep) => _entries.RemoveRange(0, Math.Max(0, _entries.Count - keep));

        public void Lose() => _entries.Clear();

        private void ThrowIfUnreachable()
        {
            if (Unreachable) throw new InvalidOperationException("redis is down");
        }
    }

    private sealed class CountingResolver : IGrantResolver
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<ConnectionSubject> _checked = new();

        public int Calls;

        /// <summary>The number of checks made for the connection behind <paramref name="handle"/>.</summary>
        public int CallsFor(ConnectionHandle handle) => _checked.Count(subject => subject == handle.Subject);

        public Task<Grant?> ResolveAsync(ConnectionSubject subject, CancellationToken cancellationToken)
        {
            _checked.Enqueue(subject);
            Interlocked.Increment(ref Calls);
            return Task.FromResult<Grant?>(Grant.Empty);
        }
    }

    private sealed class FakeConnection : IAuthorizedConnection
    {
        public int Closed;

        /// <summary>The task <c>CloseAsync</c> returns. Replace it to simulate a remote end that is slow to close.</summary>
        public Task Closing { get; init; } = Task.CompletedTask;

        public Task CloseAsync(RevokeReason reason)
        {
            Interlocked.Increment(ref Closed);
            return Closing;
        }
    }

    private sealed record Setup(FakeLog Log, AuthorityChangeReader Reader, ConnectionAuthorityRegistry Registry, CountingResolver Resolver)
    {
        /// <summary>Registers a connection that depends on <paramref name="tokenId"/>. It has been checked once.</summary>
        public async Task<ConnectionHandle> Connect(Guid tokenId)
        {
            var (handle, _) = await Registry.RegisterAsync(new SignalRSubject(new ApiTokenCredential(Guid.NewGuid(), tokenId)), new FakeConnection());
            return handle;
        }

        /// <summary>Reads the log and waits for the checks it started to finish.</summary>
        public async Task<int> CatchUp(params ConnectionHandle[] handles)
        {
            var before = Resolver.Calls;
            await Reader.CatchUpAsync();
            foreach (var handle in handles) await handle.WhenIdleAsync();
            return Resolver.Calls - before;
        }
    }

    private static async Task<Setup> Create(TimeSpan? closeAfterLogUnreachable = null)
    {
        var resolver = new CountingResolver();
        var services = new ServiceCollection();
        services.AddScoped<IGrantResolver>(_ => resolver);
        var provider = services.BuildServiceProvider();

        var registry = new ConnectionAuthorityRegistry(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Options.Options.Create(new ConnectionAuthorityOptions { CloseAfterLogUnreachable = closeAfterLogUnreachable ?? TimeSpan.FromHours(1) }),
            NullLogger<ConnectionAuthorityRegistry>.Instance)
        {
            StaleCheckRetryDelay = TimeSpan.Zero
        };

        var log = new FakeLog();
        var reader = new AuthorityChangeReader(log, registry, NullLogger<AuthorityChangeReader>.Instance);
        await reader.StartAsync();

        return new Setup(log, reader, registry, resolver);
    }

    [Test]
    public async Task CatchUp_SignalsWhatWasAnnouncedSinceTheLastTime_Once()
    {
        var setup = await Create();
        var tokenId = Guid.NewGuid();
        var affected = await setup.Connect(tokenId);
        var other = await setup.Connect(Guid.NewGuid());

        await setup.Log.AppendAsync(AuthorityChange.ApiToken(tokenId));

        // Each connection was already checked once when it registered, so one more check means a count of two.
        await Assert.That(await setup.CatchUp(affected, other)).IsEqualTo(1);
        await Assert.That(setup.Resolver.CallsFor(affected)).IsEqualTo(2);
        await Assert.That(setup.Resolver.CallsFor(other)).IsEqualTo(1);

        await Assert.That(await setup.CatchUp(affected, other)).IsEqualTo(0);
    }

    [Test]
    public async Task Start_SkipsWhatWasAnnouncedBefore()
    {
        var setup = await Create();
        var tokenId = Guid.NewGuid();

        // This change was announced before the reader started. A connection that registers afterwards does not
        // need it, because registering checks the connection.
        await setup.Log.AppendAsync(AuthorityChange.ApiToken(tokenId));
        var reader = new AuthorityChangeReader(setup.Log, setup.Registry, NullLogger<AuthorityChangeReader>.Instance);
        await reader.StartAsync();
        var handle = await setup.Connect(tokenId);
        var before = setup.Resolver.Calls;

        await reader.CatchUpAsync();
        await handle.WhenIdleAsync();

        await Assert.That(setup.Resolver.Calls).IsEqualTo(before);
    }

    /// <summary>The main purpose of the log: a change announced while this instance was disconnected is still read.</summary>
    [Test]
    public async Task CatchUp_AfterTheLogWasUnreachable_ReadsWhatWasAnnouncedMeanwhile()
    {
        var setup = await Create();
        var tokenId = Guid.NewGuid();
        var handle = await setup.Connect(tokenId);

        setup.Log.Unreachable = true;
        await Assert.That(async () => await setup.Reader.CatchUpAsync()).ThrowsException();

        setup.Log.Unreachable = false;
        await setup.Log.AppendAsync(AuthorityChange.ApiToken(tokenId));

        await Assert.That(await setup.CatchUp(handle)).IsEqualTo(1);
    }

    [Test]
    public async Task CatchUp_LogUnreachableForTooLong_ClosesEveryConnection()
    {
        var setup = await Create(closeAfterLogUnreachable: TimeSpan.FromMilliseconds(50));
        var handle = await setup.Connect(Guid.NewGuid());
        setup.Log.Unreachable = true;

        // Not closed yet: the log has been unreachable for less than the limit.
        await Assert.That(async () => await setup.Reader.CatchUpAsync()).ThrowsException();
        await Assert.That(handle.IsRevoked).IsFalse();

        await Task.Delay(100);
        await Assert.That(async () => await setup.Reader.CatchUpAsync()).ThrowsException();

        await Assert.That(handle.IsRevoked).IsTrue();
        await Assert.That(setup.Registry.Count).IsEqualTo(0);

        // A connection opened while the log is still unreachable is closed at the next failed read.
        var later = await setup.Connect(Guid.NewGuid());
        await Assert.That(async () => await setup.Reader.CatchUpAsync()).ThrowsException();
        await Assert.That(later.IsRevoked).IsTrue();
    }

    /// <summary>
    /// A connection whose remote end stopped reading can take arbitrarily long to close. Reading the log must not
    /// wait for that, or connections opened later would never receive a change.
    /// </summary>
    [Test]
    public async Task CatchUp_LogUnreachableForTooLong_DoesNotWaitForAConnectionToClose()
    {
        var setup = await Create(closeAfterLogUnreachable: TimeSpan.Zero);
        var neverClosed = new TaskCompletionSource();
        var stalled = new FakeConnection { Closing = neverClosed.Task };
        var (handle, _) = await setup.Registry.RegisterAsync(new SignalRSubject(new ApiTokenCredential(Guid.NewGuid(), Guid.NewGuid())), stalled);
        setup.Log.Unreachable = true;

        await Assert.That(async () => await setup.Reader.CatchUpAsync().WaitAsync(TimeSpan.FromSeconds(10))).Throws<InvalidOperationException>();

        await Assert.That(handle.IsRevoked).IsTrue();
        await Assert.That(stalled.Closed).IsEqualTo(1);

        // Once the log is reachable again, reading continues.
        setup.Log.Unreachable = false;
        var tokenId = Guid.NewGuid();
        var later = await setup.Connect(tokenId);
        await setup.Log.AppendAsync(AuthorityChange.ApiToken(tokenId));
        await Assert.That(await setup.CatchUp(later)).IsEqualTo(1);
    }

    [Test]
    public async Task CatchUp_LogBackInTime_ClosesNothing_AndTheWaitStartsOver()
    {
        var setup = await Create(closeAfterLogUnreachable: TimeSpan.FromMilliseconds(50));
        var handle = await setup.Connect(Guid.NewGuid());

        setup.Log.Unreachable = true;
        await Assert.That(async () => await setup.Reader.CatchUpAsync()).ThrowsException();
        setup.Log.Unreachable = false;
        await setup.Reader.CatchUpAsync();

        // A second outage much later is timed from its own start, not from the start of the first one.
        await Task.Delay(100);
        setup.Log.Unreachable = true;
        await Assert.That(async () => await setup.Reader.CatchUpAsync()).ThrowsException();

        await Assert.That(handle.IsRevoked).IsFalse();
    }

    [Test]
    public async Task CatchUp_ReadsMoreThanOneBatch()
    {
        var setup = await Create();
        var tokenId = Guid.NewGuid();
        var handle = await setup.Connect(tokenId);

        for (var i = 0; i < 600; i++) await setup.Log.AppendAsync(AuthorityChange.Device(Guid.NewGuid()));
        await setup.Log.AppendAsync(AuthorityChange.ApiToken(tokenId));

        await Assert.That(await setup.CatchUp(handle)).IsEqualTo(1);
    }

    [Test]
    public async Task CatchUp_TrimmedPastWhereItReadTo_ChecksEveryConnectionAndCarriesOn()
    {
        var setup = await Create();
        var tokenId = Guid.NewGuid();
        var affected = await setup.Connect(tokenId);
        var other = await setup.Connect(Guid.NewGuid());

        // Enough entries were appended to trim the entry this instance read last. Changes may have been trimmed with it.
        for (var i = 0; i < 5; i++) await setup.Log.AppendAsync(AuthorityChange.Device(Guid.NewGuid()));
        setup.Log.TrimTo(2);

        await Assert.That(await setup.CatchUp(affected, other)).IsEqualTo(2);

        // Reading continues from the new marker.
        await setup.Log.AppendAsync(AuthorityChange.ApiToken(tokenId));
        await Assert.That(await setup.CatchUp(affected, other)).IsEqualTo(1);
    }

    /// <summary>The log is trimmed on every append, which can happen in the middle of a read.</summary>
    [Test]
    public async Task CatchUp_TrimmedWhileReading_ChecksEveryConnection()
    {
        var setup = await Create();
        var tokenId = Guid.NewGuid();
        var affected = await setup.Connect(tokenId);
        var other = await setup.Connect(Guid.NewGuid());

        // The change for this connection is trimmed just before the read. The read returns only the remaining
        // entries, with no sign that one is missing.
        await setup.Log.AppendAsync(AuthorityChange.ApiToken(tokenId));
        for (var i = 0; i < 4; i++) await setup.Log.AppendAsync(AuthorityChange.Device(Guid.NewGuid()));
        setup.Log.BeforeNextRead = () => setup.Log.TrimTo(2);

        await Assert.That(await setup.CatchUp(affected, other)).IsEqualTo(2);
        await Assert.That(setup.Resolver.CallsFor(affected)).IsEqualTo(2);

        // Reading continues from the new marker.
        await setup.Log.AppendAsync(AuthorityChange.ApiToken(tokenId));
        await Assert.That(await setup.CatchUp(affected, other)).IsEqualTo(1);
    }

    [Test]
    public async Task CatchUp_LogLost_ChecksEveryConnection()
    {
        var setup = await Create();
        var first = await setup.Connect(Guid.NewGuid());
        var second = await setup.Connect(Guid.NewGuid());

        // Simulates Redis restarting without its data.
        setup.Log.Lose();

        await Assert.That(await setup.CatchUp(first, second)).IsEqualTo(2);
        await Assert.That(await setup.CatchUp(first, second)).IsEqualTo(0);
    }

    [Test]
    public async Task CatchUp_UnreadableEntry_ChecksEveryConnection()
    {
        var setup = await Create();
        var first = await setup.Connect(Guid.NewGuid());
        var second = await setup.Connect(Guid.NewGuid());

        setup.Log.AppendUnreadable();

        await Assert.That(await setup.CatchUp(first, second)).IsEqualTo(2);
        await Assert.That(await setup.CatchUp(first, second)).IsEqualTo(0);
    }

    [Test]
    public async Task LogPosition_ParsesAndOrdersStreamIds()
    {
        await Assert.That(LogPosition.TryParse("1796499315377-2", out var position)).IsTrue();
        await Assert.That(position).IsEqualTo(new LogPosition(1796499315377, 2));
        await Assert.That(position.ToString()).IsEqualTo("1796499315377-2");

        await Assert.That(new LogPosition(5, 0).CompareTo(new LogPosition(4, 9))).IsGreaterThan(0);
        await Assert.That(new LogPosition(5, 1).CompareTo(new LogPosition(5, 2))).IsLessThan(0);

        await Assert.That(LogPosition.TryParse("not-an-id", out _)).IsFalse();
        await Assert.That(LogPosition.TryParse(null, out _)).IsFalse();
    }
}
