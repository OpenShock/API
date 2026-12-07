namespace OpenShock.Common.ConnectionAuthority;

/// <summary>The outcome of checking a connection.</summary>
public enum RefreshResult
{
    /// <summary>The connection may stay open, and <see cref="ConnectionHandle.Grant"/> is up to date.</summary>
    Valid,

    /// <summary>The connection was closed. <see cref="ConnectionHandle.RevokeReason"/> says why.</summary>
    Revoked,

    /// <summary>
    /// The lookup failed (database or Redis error) while the grant was neither stale nor expired. The connection
    /// stays open with the grant it had and is checked again at the next sweep.
    /// </summary>
    Failed
}

/// <summary>Why a connection was revoked.</summary>
public enum RevokeReason
{
    /// <summary>A check found that the connection no longer has access.</summary>
    AccessLost,

    /// <summary>
    /// The server could not find out whether the connection still has access: its grant could not be read, or this
    /// instance can no longer receive changes. The client may reconnect with the same credentials.
    /// </summary>
    CouldNotVerify
}

/// <summary>
/// One tracked connection: its subject, its current grant, and the logic that keeps the grant up to date.
/// The terms used here are defined on <see cref="ConnectionAuthorityRegistry"/>.
/// </summary>
/// <remarks>
/// <para>
/// Only a check changes the grant, and at most one check runs per connection at a time. A request that arrives
/// while a check is running makes the check run once more afterwards, so the last check always starts after the
/// last request.
/// </para>
/// <para>
/// Staleness is tracked with two numbers. <c>_version</c> goes up every time the subject is replaced or a change
/// arrives for it. <c>_checkedVersion</c> is the version at which the last successful check started. While the
/// two differ, the grant is stale: <see cref="Grant"/> returns null and <see cref="WasCheckedWithin"/> returns
/// false. A check that started before a change therefore cannot make the grant look up to date.
/// </para>
/// <para>
/// If the lookup keeps failing while the grant is stale or expired, the connection is closed. See
/// <see cref="ConnectionAuthorityRegistry.CheckOnceAsync"/>.
/// </para>
/// </remarks>
public sealed class ConnectionHandle : IDisposable
{
    private readonly ConnectionAuthorityRegistry _registry;
    private readonly IAuthorizedConnection _connection;

    private readonly Lock _lock = new();

    /// <summary>The check that is running now, or null when none is.</summary>
    private Task<RefreshResult>? _running;

    /// <summary>Set when a check was requested while one was running. The running check then runs once more.</summary>
    private bool _rerun;

    private volatile ConnectionSubject _subject;
    private volatile bool _revoked;
    private RevokeReason _revokeReason;
    private Grant? _grant;

    /// <summary>Goes up every time the subject is replaced or a change arrives for it.</summary>
    private long _version;

    /// <summary>The value of <see cref="_version"/> when the last successful check started.</summary>
    private long _checkedVersion;

    /// <summary>The timestamp of the last successful check. 0 means there has not been one.</summary>
    private long _lastChecked;

    internal ConnectionHandle(ConnectionAuthorityRegistry registry, ConnectionSubject subject, IAuthorizedConnection connection)
    {
        _registry = registry;
        _subject = subject;
        _connection = connection;
    }

    public ConnectionSubject Subject => _subject;

    /// <summary>
    /// The permissions from the last successful check. Null when there is nothing safe to use: before the first
    /// check, after the connection is revoked, or while the grant is stale.
    /// </summary>
    public Grant? Grant
    {
        get
        {
            lock (_lock)
            {
                return _revoked || _version != _checkedVersion ? null : _grant;
            }
        }
    }

    /// <summary>True once the connection has been revoked. It is set before the connection is closed and never reset.</summary>
    public bool IsRevoked => _revoked;

    /// <summary>Why the connection was revoked. Null while it is not revoked.</summary>
    public RevokeReason? RevokeReason
    {
        get
        {
            lock (_lock)
            {
                return _revoked ? _revokeReason : null;
            }
        }
    }

    /// <summary>
    /// Replaces the subject, for a connection that starts depending on more after it was registered (a SignalR
    /// connection joining a public share). The grant is stale until a check of the new subject succeeds.
    /// </summary>
    public void UpdateSubject(ConnectionSubject subject)
    {
        lock (_lock)
        {
            _subject = subject;
            _version++;
        }
    }

    /// <summary>
    /// True when the grant is not stale and the last successful check was less than <paramref name="maxAge"/> ago.
    /// </summary>
    public bool WasCheckedWithin(TimeSpan maxAge)
    {
        lock (_lock)
        {
            return _lastChecked != 0 && _version == _checkedVersion && TimeProvider.System.GetElapsedTime(_lastChecked) < maxAge;
        }
    }

    /// <summary>
    /// Checks the connection unless the last check is recent enough (see <see cref="WasCheckedWithin"/>) and the
    /// grant has not expired. An expiry has to be tested here because no change is announced when a token,
    /// session or public share expires.
    /// </summary>
    public Task<RefreshResult> EnsureFreshAsync(TimeSpan maxAge)
    {
        // Decided under one lock. Tested in separate steps, a change arriving between them could make a stale
        // grant pass as fresh.
        lock (_lock)
        {
            if (_revoked) return Task.FromResult(RefreshResult.Revoked);

            var fresh = _lastChecked != 0
                        && _version == _checkedVersion
                        && TimeProvider.System.GetElapsedTime(_lastChecked) < maxAge
                        && _grant is { } grant
                        && !grant.IsExpired(DateTime.UtcNow);
            if (fresh) return Task.FromResult(RefreshResult.Valid);
        }

        return RefreshAsync();
    }

    /// <summary>
    /// Reads the connection's grant again and closes the connection if it no longer has access. If a check is
    /// already running, the returned task completes after a check that started later than this call.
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

    /// <summary>Starts <see cref="RefreshAsync"/> without waiting for it. Never throws.</summary>
    public void RequestRefresh() => _ = RefreshAsync();

    /// <summary>Marks the grant stale: something the connection depends on changed, or may have.</summary>
    internal void Invalidate()
    {
        lock (_lock)
        {
            _version++;
        }
    }

    /// <summary>Completes when no check is running. For tests that start a check without awaiting it.</summary>
    internal Task WhenIdleAsync()
    {
        lock (_lock)
        {
            return _running ?? Task.CompletedTask;
        }
    }

    /// <summary>
    /// Starts a check unless one is already running. Used by the sweep, whose reason to check (time passed, or
    /// the grant expired) is already covered by a check that is running.
    /// </summary>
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
        // Yield first, so the caller has stored this task in _running before the code below can clear it.
        await Task.Yield();

        while (true)
        {
            var result = await _registry.CheckOnceAsync(this);

            lock (_lock)
            {
                // The registry revoked the connection while the check ran (CloseAll). Report that, whatever the
                // check found.
                if (_revoked)
                {
                    _running = null;
                    return RefreshResult.Revoked;
                }

                // The check succeeded, but a change arrived after it started, so the grant is still stale.
                // Check again instead of telling the caller the connection is valid.
                var outdated = result == RefreshResult.Valid && _version != _checkedVersion;

                if (_rerun || outdated)
                {
                    _rerun = false;
                    continue;
                }

                _running = null;
                return result;
            }
        }
    }

    /// <summary>Returns what a check that starts now has to look up.</summary>
    /// <returns>The subject and the version the check will cover.</returns>
    internal (ConnectionSubject Subject, long Version) BeginCheck()
    {
        lock (_lock)
        {
            return (_subject, _version);
        }
    }

    /// <summary>
    /// True when the grant is stale or has expired. The connection then has no grant it could keep if a lookup
    /// fails, so the lookup must succeed.
    /// </summary>
    internal bool IsStaleOrExpired()
    {
        lock (_lock)
        {
            return _version != _checkedVersion || _grant?.IsExpired(DateTime.UtcNow) == true;
        }
    }

    /// <summary>Stores the grant a check read.</summary>
    /// <param name="grant">The grant the check read.</param>
    /// <param name="version">The version the check covers, from <see cref="BeginCheck"/>.</param>
    /// <returns>False when the connection cannot continue under this grant and has to be closed.</returns>
    internal bool Accept(Grant grant, long version)
    {
        if (!_connection.TryApplyGrant(grant)) return false;

        lock (_lock)
        {
            _grant = grant;
            _checkedVersion = version;
            _lastChecked = TimeProvider.System.GetTimestamp();
        }

        return true;
    }

    /// <summary>Marks the connection revoked.</summary>
    /// <returns>True for the first caller only. That caller has to close the connection.</returns>
    internal bool MarkRevoked(RevokeReason reason)
    {
        lock (_lock)
        {
            if (_revoked) return false;
            _revokeReason = reason;
            _revoked = true;
            return true;
        }
    }

    /// <summary>
    /// Marks the connection revoked, but only if its subject is still <paramref name="checkedSubject"/>. A lookup
    /// that failed for a subject that has since been replaced says nothing about the new one.
    /// </summary>
    /// <returns>
    /// True when the caller has to close the connection. False when it is already revoked, or when the subject was
    /// replaced; tell the two apart with <see cref="IsRevoked"/>.
    /// </returns>
    internal bool MarkRevokedIfSubjectIs(ConnectionSubject checkedSubject, RevokeReason reason)
    {
        lock (_lock)
        {
            if (_revoked || !ReferenceEquals(_subject, checkedSubject)) return false;
            _revokeReason = reason;
            _revoked = true;
            return true;
        }
    }

    internal Task CloseConnectionAsync() => _connection.CloseAsync(_revokeReason);

    /// <summary>Stops tracking the connection. Does not close it.</summary>
    public void Dispose() => _registry.Remove(this);
}
