using System.Diagnostics;

namespace OpenShock.Common.ConnectionAuthority;

public enum RefreshResult
{
    /// <summary>The connection may go on; its <see cref="ConnectionHandle.Grant"/> is current.</summary>
    Valid,

    /// <summary>The connection may not go on and was closed.</summary>
    Revoked,

    /// <summary>The check itself failed (database or Redis trouble). Nothing changed; it is tried again later.</summary>
    Failed
}

/// <summary>
/// One registered connection: what it depends on, what it may currently do, and the means to look again.
/// </summary>
/// <remarks>
/// Looking again is the only way the grant changes, and only one look runs at a time per connection. A request
/// that arrives while one is running makes it run once more when it finishes, so the last look always started
/// after the last request. That is what keeps an older read from replacing a newer one.
/// </remarks>
public sealed class ConnectionHandle : IDisposable
{
    private readonly ConnectionAuthorityRegistry _registry;
    private readonly IAuthorizedConnection _connection;

    private readonly Lock _lock = new();
    private Task<RefreshResult>? _running;
    private bool _rerun;

    private volatile ConnectionSubject _subject;
    private volatile Grant? _grant;
    private volatile bool _revoked;

    // 0 means "never validated": Stopwatch timestamps are never 0 in practice.
    private long _lastValidated;

    internal ConnectionHandle(ConnectionAuthorityRegistry registry, ConnectionSubject subject, IAuthorizedConnection connection)
    {
        _registry = registry;
        _subject = subject;
        _connection = connection;
    }

    public ConnectionSubject Subject => _subject;

    /// <summary>What the connection may do, as of the last successful look. Null until the first one.</summary>
    public Grant? Grant => _grant;

    /// <summary>The connection may no longer go on. Set before it is closed, and never unset.</summary>
    public bool IsRevoked => _revoked;

    /// <summary>
    /// Replace what the connection depends on, for a connection that learns more after it was registered. The next
    /// <see cref="EnsureFreshAsync"/> looks again whatever was checked before.
    /// </summary>
    public void UpdateSubject(ConnectionSubject subject)
    {
        _subject = subject;
        Interlocked.Exchange(ref _lastValidated, 0);
    }

    /// <summary>Forget the last look, so the next <see cref="EnsureFreshAsync"/> or sweep looks again.</summary>
    public void Invalidate() => Interlocked.Exchange(ref _lastValidated, 0);

    public bool WasValidatedWithin(TimeSpan interval)
    {
        var lastValidated = Interlocked.Read(ref _lastValidated);
        return lastValidated != 0 && Stopwatch.GetElapsedTime(lastValidated) < interval;
    }

    /// <summary>Look again unless the last successful look is younger than <paramref name="maxAge"/>.</summary>
    public Task<RefreshResult> EnsureFreshAsync(TimeSpan maxAge)
    {
        if (_revoked) return Task.FromResult(RefreshResult.Revoked);
        if (WasValidatedWithin(maxAge)) return Task.FromResult(RefreshResult.Valid);
        return RefreshAsync();
    }

    /// <summary>
    /// Look up what the connection may do now, and close it if that is nothing. If a look is already running, this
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

    /// <summary>Completes once no look is running, for a caller that requested one without waiting for it.</summary>
    public Task WhenIdleAsync()
    {
        lock (_lock)
        {
            return _running ?? Task.CompletedTask;
        }
    }

    /// <summary>Look again unless a look is already running: for a reason that one already covers.</summary>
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
            var result = await _registry.ResolveOnceAsync(this);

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

    internal bool Accept(Grant grant)
    {
        if (!_connection.TryApplyGrant(grant)) return false;

        _grant = grant;
        Interlocked.Exchange(ref _lastValidated, Stopwatch.GetTimestamp());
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
