using System.Diagnostics;

namespace OpenShock.Common.ConnectionAuthority;

public enum RefreshResult
{
    /// <summary>The connection may go on; its <see cref="ConnectionHandle.Grant"/> is current.</summary>
    Valid,

    /// <summary>The connection may not go on and was closed.</summary>
    Revoked,

    /// <summary>The check itself failed (database or Redis trouble). The connection stays open and is checked again later.</summary>
    Failed
}

/// <summary>
/// One registered connection: what it depends on, what it may currently do, and the means to check again.
/// </summary>
/// <remarks>
/// Checking is the only way the grant changes, and only one check runs at a time per connection. A request that
/// arrives while one is running makes it run once more when it finishes, so the last check always started after
/// the last request.
/// <para>
/// A reason to check again (an announced change, a new subject) is counted, and a check only settles the reasons
/// that existed when it started. So a check that fails, or one that was already running, cannot make the
/// connection look checked: until a later check succeeds it has no usable <see cref="Grant"/> and is not
/// <see cref="WasCheckedWithin">fresh</see>.
/// </para>
/// </remarks>
public sealed class ConnectionHandle : IDisposable
{
    private readonly ConnectionAuthorityRegistry _registry;
    private readonly IAuthorizedConnection _connection;

    private readonly Lock _lock = new();
    private Task<RefreshResult>? _running;
    private bool _rerun;

    private volatile ConnectionSubject _subject;
    private volatile bool _revoked;
    private Grant? _grant;

    /// <summary>How many reasons to check again there have been.</summary>
    private long _changes;

    /// <summary><see cref="_changes"/> as it was when the last successful check started.</summary>
    private long _checkedChanges;

    // 0 means "never checked": Stopwatch timestamps are never 0 in practice.
    private long _lastChecked;

    internal ConnectionHandle(ConnectionAuthorityRegistry registry, ConnectionSubject subject, IAuthorizedConnection connection)
    {
        _registry = registry;
        _subject = subject;
        _connection = connection;
    }

    public ConnectionSubject Subject => _subject;

    /// <summary>
    /// What the connection may do, as of the last successful check. Null until the first one, once the connection
    /// is revoked, and while a change announced since has not been checked successfully: what was allowed before
    /// that change can no longer be relied on.
    /// </summary>
    public Grant? Grant
    {
        get
        {
            lock (_lock)
            {
                return _revoked || _changes != _checkedChanges ? null : _grant;
            }
        }
    }

    /// <summary>The connection may no longer go on. Set before it is closed, and never unset.</summary>
    public bool IsRevoked => _revoked;

    /// <summary>
    /// Replace what the connection depends on, for a connection that learns more after it was registered. It
    /// counts as unchecked until a check of the new subject succeeds.
    /// </summary>
    public void UpdateSubject(ConnectionSubject subject)
    {
        lock (_lock)
        {
            _subject = subject;
            _changes++;
        }
    }

    /// <summary>Whether a check that covers every change so far succeeded less than <paramref name="maxAge"/> ago.</summary>
    public bool WasCheckedWithin(TimeSpan maxAge)
    {
        lock (_lock)
        {
            return _lastChecked != 0 && _changes == _checkedChanges && Stopwatch.GetElapsedTime(_lastChecked) < maxAge;
        }
    }

    /// <summary>Check again unless <see cref="WasCheckedWithin"/> says the last check is still good.</summary>
    public Task<RefreshResult> EnsureFreshAsync(TimeSpan maxAge)
    {
        if (_revoked) return Task.FromResult(RefreshResult.Revoked);
        if (WasCheckedWithin(maxAge)) return Task.FromResult(RefreshResult.Valid);
        return RefreshAsync();
    }

    /// <summary>
    /// Look up what the connection may do now, and close it if that is nothing. If a check is already running, this
    /// waits for one that started after this call.
    /// </summary>
    public Task<RefreshResult> RefreshAsync()
    {
        lock (_lock)
        {
            if (_revoked) return Task.FromResult(RefreshResult.Revoked);

            if (_running is not null)
            {
                _rerun = true;
                return _running;
            }

            return _running = RunAsync();
        }
    }

    /// <summary>Like <see cref="RefreshAsync"/>, for a caller that cannot wait. Never throws.</summary>
    public void RequestRefresh() => _ = RefreshAsync();

    /// <summary>
    /// Something the connection depends on changed, or may have: what it was granted before counts for nothing
    /// until a check that starts from here on succeeds.
    /// </summary>
    internal void Invalidate()
    {
        lock (_lock)
        {
            _changes++;
        }
    }

    /// <summary>Completes once no check is running, for a caller that requested one without waiting for it.</summary>
    internal Task WhenIdleAsync()
    {
        lock (_lock)
        {
            return _running ?? Task.CompletedTask;
        }
    }

    /// <summary>Check again unless a check is already running: for a reason that one already covers.</summary>
    internal void RequestRefreshIfIdle()
    {
        lock (_lock)
        {
            if (_revoked || _running is not null) return;
            _running = RunAsync();
        }
    }

    private async Task<RefreshResult> RunAsync()
    {
        // Leave the caller's lock before doing anything, so _running is assigned before this can finish.
        await Task.Yield();

        while (true)
        {
            var result = await _registry.CheckOnceAsync(this);

            lock (_lock)
            {
                if (_rerun && !_revoked)
                {
                    _rerun = false;
                    continue;
                }

                _running = null;
                return result;
            }
        }
    }

    /// <summary>What a check that starts now has to look up, and which changes it will have covered.</summary>
    internal (ConnectionSubject Subject, long Changes) BeginCheck()
    {
        lock (_lock)
        {
            return (_subject, _changes);
        }
    }

    /// <param name="grant">What the check found.</param>
    /// <param name="changes">The changes the check covers, from <see cref="BeginCheck"/>.</param>
    internal bool Accept(Grant grant, long changes)
    {
        if (!_connection.TryApplyGrant(grant)) return false;

        lock (_lock)
        {
            _grant = grant;
            _checkedChanges = changes;
            _lastChecked = Stopwatch.GetTimestamp();
        }

        return true;
    }

    /// <returns>True for the one caller that has to close the connection.</returns>
    internal bool MarkRevoked()
    {
        lock (_lock)
        {
            if (_revoked) return false;
            _revoked = true;
            return true;
        }
    }

    internal Task CloseConnectionAsync() => _connection.CloseAsync();

    /// <summary>Stop tracking the connection. Does not close it.</summary>
    public void Dispose() => _registry.Remove(this);
}
