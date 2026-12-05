using System.Collections.Concurrent;

namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// Gets a change in authority into the <see cref="IAuthorityChangeLog"/>, now or as soon as the log can be
/// reached again.
/// </summary>
/// <remarks>
/// The change itself is already saved when it is announced, so the caller is never made to fail or wait for
/// this. A change that cannot be logged is kept here and tried again until it can. The order they end up in does
/// not matter: a change only names what to look at again.
/// <para>
/// What is kept is tried once more when the service shuts down, and is lost if that fails too or the process
/// just ends. The connections it affects then find out at their next periodic check, see
/// <see cref="ConnectionAuthorityOptions.Interval"/>.
/// </para>
/// </remarks>
public sealed class AuthorityChangeAnnouncer : IAsyncDisposable
{
    /// <summary>More than this waiting means Redis has been gone for long; newer ones are left to the periodic check.</summary>
    private const int MaxWaiting = 10_000;

    private readonly IAuthorityChangeLog _log;
    private readonly ILogger<AuthorityChangeAnnouncer> _logger;

    private readonly ConcurrentQueue<AuthorityChange> _waiting = new();
    private int _retrying;

    /// <summary>
    /// Held by whoever takes changes out of <see cref="_waiting"/>. Anyone may add to it at any time, but with
    /// two taking from it at once, one would remove a change the other had not logged yet.
    /// </summary>
    private readonly SemaphoreSlim _logging = new(1, 1);

    public AuthorityChangeAnnouncer(IAuthorityChangeLog log, ILogger<AuthorityChangeAnnouncer> logger)
    {
        _log = log;
        _logger = logger;
    }

    /// <summary>How long to wait between attempts to log what is waiting.</summary>
    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How many changes are waiting to be logged.</summary>
    internal int Waiting => _waiting.Count;

    /// <summary>Whether something is running that tries what is waiting again.</summary>
    internal bool IsRetrying => Volatile.Read(ref _retrying) != 0;

    /// <summary>Never throws.</summary>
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

            // One may have been added between the last look and here; whoever added it saw this still running.
            Volatile.Write(ref _retrying, 0);
            if (_waiting.IsEmpty || Interlocked.CompareExchange(ref _retrying, 1, 0) != 0) return;
        }
    }

    /// <summary>
    /// Logs what is waiting, oldest first, until nothing is or one cannot be. A change leaves the queue only
    /// after it was logged, so one that could not be is still there for the next attempt.
    /// </summary>
    private async Task LogWaitingAsync()
    {
        await _logging.WaitAsync();
        try
        {
            // Only the holder removes, and additions go to the other end, so what is removed is what was logged.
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
    /// A last attempt at what is still waiting, when the service shuts down. Waits for the retry if that is in
    /// the middle of an attempt, and then tries whatever it left.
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
