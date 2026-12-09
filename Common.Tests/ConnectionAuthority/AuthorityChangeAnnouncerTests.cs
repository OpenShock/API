using Microsoft.Extensions.Logging.Abstractions;
using OpenShock.Common.ConnectionAuthority;

namespace OpenShock.Common.Tests.ConnectionAuthority;

public sealed class AuthorityChangeAnnouncerTests
{
    private sealed class FlakyLog : IAuthorityChangeLog
    {
        private readonly List<AuthorityChange> _appended = [];

        public volatile bool Unreachable;

        public AuthorityChange[] Appended
        {
            get
            {
                lock (_appended) return [.. _appended];
            }
        }

        /// <summary>Runs after a change was added to the log, before <c>AppendAsync</c> returns to its caller.</summary>
        public Func<Task>? AfterAppend { get; set; }

        public async Task AppendAsync(AuthorityChange change)
        {
            if (Unreachable) throw new InvalidOperationException("redis is down");
            lock (_appended) _appended.Add(change);
            var afterAppend = AfterAppend;
            if (afterAppend is not null) await afterAppend();
        }

        public Task<LogPosition> MarkAsync() => throw new NotSupportedException();
        public Task<LogPosition?> OldestAsync() => throw new NotSupportedException();
        public Task<IReadOnlyList<LogEntry>> ReadAfterAsync(LogPosition position, int count) => throw new NotSupportedException();
    }

    private static AuthorityChangeAnnouncer Create(FlakyLog log) =>
        new(log, NullLogger<AuthorityChangeAnnouncer>.Instance) { RetryDelay = TimeSpan.FromMilliseconds(20) };

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
    }

    [Test]
    public async Task Announce_LogsTheChange()
    {
        var log = new FlakyLog();
        var announcer = Create(log);
        var change = AuthorityChange.User(Guid.NewGuid());

        await announcer.AnnounceAsync(change);

        await Assert.That(log.Appended).IsEquivalentTo(new[] { change });
        await Assert.That(announcer.Waiting).IsEqualTo(0);
    }

    [Test]
    public async Task Announce_LogUnreachable_DoesNotThrow_AndLogsItOnceItCanBe()
    {
        var log = new FlakyLog { Unreachable = true };
        var announcer = Create(log);
        var first = AuthorityChange.User(Guid.NewGuid());
        var second = AuthorityChange.ApiToken(Guid.NewGuid());

        await announcer.AnnounceAsync(first);
        await announcer.AnnounceAsync(second);

        await Assert.That(log.Appended.Length).IsEqualTo(0);
        await Assert.That(announcer.Waiting).IsEqualTo(2);

        log.Unreachable = false;
        await Until(() => announcer.Waiting == 0);

        await Assert.That(log.Appended).IsEquivalentTo(new[] { first, second });
    }

    [Test]
    public async Task Announce_AfterItCaughtUp_StillRetriesTheNextFailure()
    {
        var log = new FlakyLog { Unreachable = true };
        var announcer = Create(log);

        await announcer.AnnounceAsync(AuthorityChange.Device(Guid.NewGuid()));
        log.Unreachable = false;
        await Until(() => announcer.Waiting == 0 && !announcer.IsRetrying);
        await Assert.That(announcer.IsRetrying).IsFalse();

        // Redis goes down a second time, after the first retry loop has finished.
        log.Unreachable = true;
        var later = AuthorityChange.PublicShare(Guid.NewGuid());
        await announcer.AnnounceAsync(later);
        log.Unreachable = false;
        await Until(() => announcer.Waiting == 0);

        await Assert.That(log.Appended).Contains(later);
        await Assert.That(log.Appended.Length).IsEqualTo(2);
    }

    [Test]
    public async Task Dispose_TriesWhatIsStillWaitingOnceMore()
    {
        var log = new FlakyLog { Unreachable = true };
        var announcer = new AuthorityChangeAnnouncer(log, NullLogger<AuthorityChangeAnnouncer>.Instance) { RetryDelay = TimeSpan.FromHours(1) };
        var change = AuthorityChange.User(Guid.NewGuid());
        await announcer.AnnounceAsync(change);

        log.Unreachable = false;
        await announcer.DisposeAsync();

        await Assert.That(log.Appended).IsEquivalentTo(new[] { change });
    }

    /// <summary>
    /// Shutdown and the retry loop both write the waiting changes. If they ran at the same time, one could remove a
    /// change from the queue that the other had not written yet, and that change would be lost.
    /// </summary>
    [Test]
    public async Task Dispose_WhileTheRetryIsLogging_LogsEveryWaitingChangeOnce()
    {
        var log = new FlakyLog { Unreachable = true };
        var announcer = Create(log);
        var first = AuthorityChange.User(Guid.NewGuid());
        var second = AuthorityChange.ApiToken(Guid.NewGuid());
        await announcer.AnnounceAsync(first);
        await announcer.AnnounceAsync(second);

        // The retry loop writes the first change to the log. It is then held before it removes the change from the queue.
        var retryAppended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = 0;
        log.AfterAppend = async () =>
        {
            if (Interlocked.Exchange(ref held, 1) != 0) return;

            retryAppended.SetResult();
            await releaseRetry.Task;
        };
        log.Unreachable = false;
        await retryAppended.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var disposing = announcer.DisposeAsync().AsTask();
        await Task.Delay(50);
        await Assert.That(disposing.IsCompleted).IsFalse();

        releaseRetry.SetResult();
        await disposing.WaitAsync(TimeSpan.FromSeconds(10));
        await Until(() => announcer.Waiting == 0);

        await Assert.That(log.Appended).IsEquivalentTo(new[] { first, second }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Dispose_LogStillUnreachable_DoesNotThrow()
    {
        var log = new FlakyLog { Unreachable = true };
        var announcer = new AuthorityChangeAnnouncer(log, NullLogger<AuthorityChangeAnnouncer>.Instance) { RetryDelay = TimeSpan.FromHours(1) };
        await announcer.AnnounceAsync(AuthorityChange.User(Guid.NewGuid()));

        await announcer.DisposeAsync();

        await Assert.That(log.Appended.Length).IsEqualTo(0);
    }
}
