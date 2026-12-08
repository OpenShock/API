using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// Tracks the long-lived connections open on this instance (SignalR, live control and hub sockets) and keeps each
/// one's permissions up to date, closing it when it loses access.
/// </summary>
/// <remarks>
/// <para>
/// A long-lived connection is authenticated once, when it opens. Without this class it would keep working after
/// its session, API token, account, hub or public share was changed or removed.
/// </para>
/// <para>Terms used throughout this namespace:</para>
/// <list type="bullet">
/// <item><b>Subject</b>: what a connection depends on (<see cref="ConnectionSubject"/>).</item>
/// <item><b>Grant</b>: the connection's current permissions (<see cref="Grant"/>).</item>
/// <item><b>Change</b>: a notice that a user, session, API token, hub or public share changed
/// (<see cref="AuthorityChange"/>). It carries only the id, never the new state.</item>
/// <item><b>Check</b>: reading a connection's grant again through <see cref="IGrantResolver"/> (a database
/// query, plus a Redis read for sessions).</item>
/// <item><b>Stale</b>: a change arrived for the connection and no successful check has started since. A stale
/// grant reads as null, so the connection can do nothing until it is checked.</item>
/// <item><b>Revoke</b>: mark the connection as ended and close it. This is permanent; the client has to
/// reconnect.</item>
/// </list>
/// <para>A connection is checked in three situations:</para>
/// <list type="bullet">
/// <item>When it registers. It authenticated before it was tracked, so a change in between would otherwise be
/// missed.</item>
/// <item>When a change arrives that affects it (<see cref="Signal"/>), or when changes may have been missed
/// (<see cref="SignalAll"/>). Changes arrive through <see cref="AuthorityChangeReader"/>.</item>
/// <item>Periodically (<see cref="Sweep"/>). This is the backstop for a change that was never announced, and it
/// also notices grants that expired. It covers idle connections too.</item>
/// </list>
/// <para>
/// When the lookup itself fails (database or Redis error), the outcome depends on whether the connection still
/// has a grant it can keep. See <see cref="CheckOnceAsync"/>.
/// </para>
/// <para>
/// Each instance has its own registry and tracks only its own connections. A change is compared against every
/// tracked connection, which is acceptable because changes are rare.
/// </para>
/// </remarks>
public sealed class ConnectionAuthorityRegistry
{
    /// <summary>
    /// The maximum number of checks running at once. Many connections can become due together (they opened
    /// together, or one change affects them all), and this stops them from using every database connection.
    /// </summary>
    private const int MaxConcurrentChecks = 32;

    /// <summary>How many times a failing lookup is tried for a stale or expired grant before the connection is closed.</summary>
    private const int MaxStaleCheckAttempts = 4;

    private readonly ConcurrentDictionary<ConnectionHandle, byte> _handles = new();
    private readonly SemaphoreSlim _checkGate = new(MaxConcurrentChecks, MaxConcurrentChecks);
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<ConnectionAuthorityOptions> _options;
    private readonly ILogger<ConnectionAuthorityRegistry> _logger;

    public ConnectionAuthorityRegistry(IServiceScopeFactory scopeFactory, IOptions<ConnectionAuthorityOptions> options, ILogger<ConnectionAuthorityRegistry> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options;
        _logger = logger;
    }

    /// <summary>
    /// The wait before the first retry of a failed lookup for a stale or expired grant. It doubles for each further
    /// retry, so the defaults give 0.5 s, 1 s and 2 s. Tests set it to zero.
    /// </summary>
    internal TimeSpan StaleCheckRetryDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>See <see cref="ConnectionAuthorityOptions.Interval"/>.</summary>
    public TimeSpan Interval => _options.Value.Interval;

    /// <summary>See <see cref="ConnectionAuthorityOptions.LiveControlInterval"/>.</summary>
    public TimeSpan LiveControlInterval => _options.Value.LiveControlInterval;

    /// <summary>See <see cref="ConnectionAuthorityOptions.CatchUpInterval"/>.</summary>
    public TimeSpan CatchUpInterval => _options.Value.CatchUpInterval;

    /// <summary>See <see cref="ConnectionAuthorityOptions.CloseAfterLogUnreachable"/>.</summary>
    public TimeSpan CloseAfterLogUnreachable => _options.Value.CloseAfterLogUnreachable;

    /// <summary>The number of connections tracked on this instance.</summary>
    public int Count => _handles.Count;

    /// <summary>
    /// Starts tracking a connection without checking it. Use this when the connection's first use checks it
    /// anyway. Changes reach the connection from this call on.
    /// </summary>
    public ConnectionHandle Track(ConnectionSubject subject, IAuthorizedConnection connection)
    {
        var handle = new ConnectionHandle(this, subject, connection);
        _handles[handle] = 0;
        return handle;
    }

    /// <summary>
    /// Starts tracking a connection and checks it once. The check is needed because the connection authenticated
    /// before it was tracked, and a change in between did not reach it.
    /// </summary>
    /// <returns>
    /// The handle and the result of the first check. On <see cref="RefreshResult.Revoked"/> the connection has
    /// already been closed and is no longer tracked.
    /// </returns>
    public async Task<(ConnectionHandle Handle, RefreshResult Result)> RegisterAsync(ConnectionSubject subject, IAuthorizedConnection connection)
    {
        var handle = Track(subject, connection);
        var result = await handle.RefreshAsync();
        return (handle, result);
    }

    /// <summary>
    /// Handles a change: every connection it affects becomes stale and is checked. Returns immediately without
    /// waiting for the checks, so it is safe to call from a Redis callback.
    /// </summary>
    public void Signal(AuthorityChange change) => SignalWhere(subject => subject.IsAffectedBy(change));

    /// <summary>
    /// Makes every connection stale and checks it. Used when this instance may have missed changes and cannot
    /// tell which.
    /// </summary>
    public void SignalAll() => SignalWhere(_ => true);

    /// <summary>
    /// Makes every connection that <paramref name="affected"/> selects stale and checks it. Like
    /// <see cref="Signal"/>, for when there is no specific change to match against.
    /// </summary>
    public void SignalWhere(Func<ConnectionSubject, bool> affected)
    {
        foreach (var handle in _handles.Keys)
        {
            if (!affected(handle.Subject)) continue;

            handle.Invalidate();
            handle.RequestRefresh();
        }
    }

    /// <summary>
    /// The periodic pass over all connections. It checks a connection when its grant has expired, when its grant
    /// is stale, or when its last successful check is older than its interval.
    /// </summary>
    public void Sweep(DateTime now)
    {
        var interval = Interval;
        var liveControlInterval = LiveControlInterval;
        foreach (var handle in _handles.Keys)
        {
            var grant = handle.Grant;
            var expired = grant is not null && grant.IsExpired(now);
            var maxAge = handle.Subject is LiveControlSubject ? liveControlInterval : interval;

            if (expired || !handle.WasCheckedWithin(maxAge)) handle.RequestRefreshIfIdle();
        }
    }

    internal void Remove(ConnectionHandle handle) => _handles.TryRemove(handle, out _);

    /// <summary>
    /// Runs one check: reads the connection's grant and stores it, or revokes the connection if it has no access.
    /// </summary>
    /// <remarks>
    /// <para>What happens when the lookup throws depends on whether the connection has a grant it can keep:</para>
    /// <list type="bullet">
    /// <item><b>The grant is current</b> (the check ran only because time passed): the connection keeps its
    /// grant and the result is <see cref="RefreshResult.Failed"/>. An outage on its own therefore closes nothing.
    /// The next sweep tries again.</item>
    /// <item><b>The grant is stale or expired</b>: the lookup is retried a few times. If it still fails, the
    /// connection is revoked with <see cref="RevokeReason.CouldNotVerify"/>. We cannot tell whether it still
    /// has access, and leaving it open would keep sending it pushed messages (control logs, device updates,
    /// public share updates). The client can reconnect once lookups work.</item>
    /// </list>
    /// </remarks>
    internal async Task<RefreshResult> CheckOnceAsync(ConnectionHandle handle)
    {
        for (var attempt = 1; ; attempt++)
        {
            if (handle.IsRevoked) return RefreshResult.Revoked;

            var (subject, version) = handle.BeginCheck();

            Grant? grant = null;
            Exception? failure = null;
            await _checkGate.WaitAsync();
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var resolver = scope.ServiceProvider.GetRequiredService<IGrantResolver>();
                grant = await resolver.ResolveAsync(subject, CancellationToken.None);
            }
            catch (Exception e)
            {
                failure = e;
            }
            finally
            {
                _checkGate.Release();
            }

            if (failure is null)
            {
                if (grant is not null && handle.Accept(grant, version)) return RefreshResult.Valid;

                await RevokeAsync(handle, RevokeReason.AccessLost);
                return RefreshResult.Revoked;
            }

            // Asked now and not when the lookup started: a change can have arrived, or the grant can have expired,
            // while the lookup was running.
            if (!handle.IsStaleOrExpired())
            {
                _logger.LogWarning(failure, "Failed to check {Subject}; it keeps its current grant", subject);
                return RefreshResult.Failed;
            }

            if (attempt >= MaxStaleCheckAttempts)
            {
                if (handle.MarkRevokedIfSubjectIs(subject, RevokeReason.CouldNotVerify))
                {
                    _logger.LogWarning(failure, "Closing {Subject}: its grant is stale or expired and a new one could not be read after {Attempts} attempts", subject, attempt);
                    await CloseRevokedAsync(handle);
                    return RefreshResult.Revoked;
                }

                if (handle.IsRevoked) return RefreshResult.Revoked;

                // The subject was replaced while this lookup ran. The failures were for the old subject, so the
                // new one gets its own attempts.
                attempt = 0;
                continue;
            }

            _logger.LogDebug(failure, "Failed to check {Subject}, whose grant is stale or expired (attempt {Attempt}); retrying", subject, attempt);

            // Waited outside the gate, so a retrying connection does not hold up the checks of others.
            await Task.Delay(StaleCheckRetryDelay * (1 << (attempt - 1)));
        }
    }

    /// <summary>
    /// Revokes every connection. Used when this instance can no longer receive changes, so it cannot know which
    /// connections should end. It says nothing about any single connection: a client that reconnects is checked
    /// as usual.
    /// </summary>
    /// <remarks>
    /// Returns as soon as every connection is marked revoked and its close has started. It does not wait for the
    /// closes to finish, because a close can take as long as the remote end wants.
    /// </remarks>
    public void CloseAll()
    {
        var handles = _handles.Keys.ToArray();
        if (handles.Length == 0) return;

        _logger.LogWarning("Closing all {Count} open connection(s): this instance can no longer receive authority changes", handles.Length);

        // RevokeAsync never throws, so the tasks can be left unobserved.
        foreach (var handle in handles) _ = RevokeAsync(handle, RevokeReason.CouldNotVerify, log: false);
    }

    /// <summary>Marks the connection revoked and closes it. Does nothing if it is already revoked. Never throws.</summary>
    private Task RevokeAsync(ConnectionHandle handle, RevokeReason reason, bool log = true)
    {
        if (!handle.MarkRevoked(reason)) return Task.CompletedTask;

        if (log) _logger.LogInformation("Closing {Subject}: it no longer has access", handle.Subject);

        return CloseRevokedAsync(handle);
    }

    /// <summary>Stops tracking a connection that was just marked revoked and closes it. Never throws.</summary>
    private async Task CloseRevokedAsync(ConnectionHandle handle)
    {
        Remove(handle);

        try
        {
            await handle.CloseConnectionAsync();
        }
        catch (Exception e)
        {
            // The connection may already be closing by itself. It is marked revoked either way, so it can do nothing.
            _logger.LogDebug(e, "Error while closing a revoked connection");
        }
    }
}
