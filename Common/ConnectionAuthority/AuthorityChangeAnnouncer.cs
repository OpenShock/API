using System.Collections.Concurrent;

namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// Writes changes to the <see cref="IAuthorityChangeLog"/>. If Redis cannot be reached, it keeps the change in
/// memory and retries until the write succeeds.
/// </summary>
/// <remarks>
/// <para>
/// The caller has already saved the change to the database, so announcing must not make its request fail or
/// wait. <see cref="AnnounceAsync"/> therefore never throws.
/// </para>
/// <para>
/// Retried changes can end up in the log in a different order. That is harmless, because a change only says
/// which connections to check again.
/// </para>
/// <para>
/// Changes still waiting at shutdown get one more attempt. If that fails, or the process is killed, they are
/// lost. The affected connections are then caught by the periodic check, see
/// <see cref="ConnectionAuthorityOptions.Interval"/>.
/// </para>
/// </remarks>
public sealed class AuthorityChangeAnnouncer : IAsyncDisposable
{
    /// <summary>
    /// The most changes kept in memory. When this many are waiting, Redis has been down for a long time, and further
    /// changes are dropped and left to the periodic check.
    /// </summary>
    private const int MaxWaiting = 10_000;

    private readonly IAuthorityChangeLog _log;
    private readonly ILogger<AuthorityChangeAnnouncer> _logger;

    private readonly ConcurrentQueue<AuthorityChange> _waiting = new();
    private int _retrying;

    /// <summary>
    /// Allows one caller at a time to write the waiting changes. With two writers, one could remove a change from
    /// <see cref="_waiting"/> that the other had not written yet. Adding to the queue does not need this.
    /// </summary>
    private readonly SemaphoreSlim _logging = new(1, 1);

    public AuthorityChangeAnnouncer(IAuthorityChangeLog log, ILogger<AuthorityChangeAnnouncer> logger)
    {
        _log = log;
        _logger = logger;
    }

    /// <summary>The wait between attempts to write the waiting changes.</summary>
    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The number of changes waiting to be written.</summary>
    internal int Waiting => _waiting.Count;

    /// <summary>True while the background retry loop is running.</summary>
    internal bool IsRetrying => Volatile.Read(ref _retrying) != 0;

    /// <summary>
    /// Writes the change to the log. On failure, queues it and starts the retry loop if it is not running. Never throws.
    /// </summary>
    public async Task AnnounceAsync(AuthorityChange change)
    {
        try
        {
            await _log.AppendAsync(change);
        }
        catch (Exception e)
        {
            if (_waiting.Count >= MaxWaiting)
            {
                _logger.LogError(e, "Failed to announce a change in authority ({Change}) and too many are waiting already; open connections find out at their next periodic check", change);
                return;
            }

            _logger.LogWarning(e, "Failed to announce a change in authority ({Change}); trying again until it can be", change);
            _waiting.Enqueue(change);

            if (Interlocked.CompareExchange(ref _retrying, 1, 0) == 0) _ = Task.Run(RetryAsync);
        }
    }

    private async Task RetryAsync()
    {
        while (true)
        {
            await Task.Delay(RetryDelay);

            try
            {
                await LogWaitingAsync();
            }
            catch (Exception e)
            {
                _logger.LogDebug(e, "Still cannot announce {Count} change(s) in authority", _waiting.Count);
                continue;
            }

            // A change may have been queued after the last write. Its caller saw _retrying still set and did not start
            // a loop, so check the queue once more after clearing the flag.
            Volatile.Write(ref _retrying, 0);
            if (_waiting.IsEmpty || Interlocked.CompareExchange(ref _retrying, 1, 0) != 0) return;
        }
    }

    /// <summary>
    /// Writes the waiting changes, oldest first, until the queue is empty or a write throws. A change is removed
    /// from the queue only after it was written, so a failed one stays for the next attempt.
    /// </summary>
    private async Task LogWaitingAsync()
    {
        await _logging.WaitAsync();
        try
        {
            // Peek, write, then dequeue. Only this method dequeues and new changes are added at the other end, so the
            // change dequeued is the one that was just written.
            while (_waiting.TryPeek(out var change))
            {
                await _log.AppendAsync(change);
                _waiting.TryDequeue(out _);
            }
        }
        finally
        {
            _logging.Release();
        }
    }

    /// <summary>
    /// Makes a last attempt to write the waiting changes at shutdown. If the retry loop is in the middle of an
    /// attempt, this waits for it first.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await LogWaitingAsync();
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Shutting down with {Count} change(s) in authority that could not be announced; open connections find out at their next periodic check", _waiting.Count);
        }
    }
}
