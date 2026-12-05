using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// The long-lived connections open on this instance and what each may currently do.
/// </summary>
/// <remarks>
/// A connection is authenticated once, when it opens, and then lives for as long as the client likes. This is
/// what keeps it from outliving the session, token, share or account it depends on. Three things make a
/// connection check again, and they all end in the same <see cref="ConnectionHandle.RefreshAsync"/>:
/// <list type="bullet">
/// <item>registering, which closes the gap between authenticating and being reachable by a change;</item>
/// <item>a change announced over Redis, see <see cref="Signal"/> and <see cref="AuthorityChangeReader"/>, or the
/// chance that one was missed for good, see <see cref="SignalAll"/>;</item>
/// <item>time, for a change whose announcement was lost or a grant that simply expired, see
/// <see cref="Sweep"/>. This covers every connection, idle or not, so none stays open for much longer than
/// <see cref="Interval"/> after what it depends on is gone.</item>
/// </list>
/// A check that fails (database or Redis trouble) does not close a connection by itself. What it leaves behind
/// depends on why it ran. After an announced change the connection has no usable
/// <see cref="ConnectionHandle.Grant"/> until a check succeeds, so a pause or a revocation that was announced
/// takes effect on everything the connection asks for even while it cannot be looked up. What is pushed to it
/// (its user's control logs and device updates, a public share's updates) does not ask the grant and still
/// arrives, so that state is only put up with for <see cref="CloseAfterChangeUnchecked"/>: after it the
/// connection is closed. After a check that ran only because time passed, the connection keeps what it had and
/// stays. Either way the check is tried again at every sweep.
/// <para>
/// Local to the process: every instance tracks its own connections and reacts to the same Redis messages.
/// A change is matched against every connection, which is fine for how rarely authority changes.
/// </para>
/// </remarks>
public sealed class ConnectionAuthorityRegistry
{
    /// <summary>
    /// How many connections may be checked at once. Connections that opened together come due together, and a
    /// change to one account or hub can reach many; this keeps either from taking every database connection.
    /// </summary>
    private const int MaxConcurrentChecks = 32;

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

    /// <summary>What elapsed time is measured with. Only replaced in tests.</summary>
    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>How long a successful check stays good before time alone is a reason to check again.</summary>
    public TimeSpan Interval => _options.Value.Interval;

    /// <summary><see cref="Interval"/> for live control connections, which are checked more often.</summary>
    public TimeSpan LiveControlInterval => _options.Value.LiveControlInterval;

    /// <summary>How often the log of announced changes is read without being told to, see <see cref="AuthorityChangeSubscriber"/>.</summary>
    public TimeSpan CatchUpInterval => _options.Value.CatchUpInterval;

    /// <summary>How long the log of announced changes may be out of reach before <see cref="CloseAll"/>.</summary>
    public TimeSpan CloseAfterLogUnreachable => _options.Value.CloseAfterLogUnreachable;

    /// <summary>How long a change announced for a connection may go unchecked, while checking fails, before the connection is closed.</summary>
    public TimeSpan CloseAfterChangeUnchecked => _options.Value.CloseAfterChangeUnchecked;

    public int Count => _handles.Count;

    /// <summary>
    /// Start tracking a connection without checking it yet, for one whose first use will. Changes reach it from
    /// here on.
    /// </summary>
    public ConnectionHandle Track(ConnectionSubject subject, IAuthorizedConnection connection)
    {
        var handle = new ConnectionHandle(this, subject, connection);
        _handles[handle] = 0;
        return handle;
    }

    /// <summary>
    /// Start tracking a connection and check it once. The connection was authenticated before it was tracked,
    /// so a change announced in between found nothing to act on; this check sees it.
    /// </summary>
    /// <returns>
    /// The handle, and how that first check went. On <see cref="RefreshResult.Revoked"/> the connection was already
    /// closed and is no longer tracked.
    /// </returns>
    public async Task<(ConnectionHandle Handle, RefreshResult Result)> RegisterAsync(ConnectionSubject subject, IAuthorizedConnection connection)
    {
        var handle = Track(subject, connection);
        var result = await handle.RefreshAsync();
        return (handle, result);
    }

    /// <summary>
    /// Something changed: every connection it can affect loses what it was granted and checks again. Returns at
    /// once, so it is safe to call from a Redis callback.
    /// </summary>
    public void Signal(AuthorityChange change) => SignalWhere(subject => subject.IsAffectedBy(change));

    /// <summary>
    /// Changes may have been announced that this instance cannot learn of anymore, so every connection is treated
    /// as if one had been announced for it.
    /// </summary>
    public void SignalAll() => SignalWhere(_ => true);

    /// <summary>
    /// Like <see cref="Signal"/>, for a change that cannot be named: every connection <paramref name="affected"/>
    /// picks is treated as if one had been announced for it.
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
    /// Time as a reason to check again: connections whose last good check is older than their interval or did
    /// not cover a change announced since, and connections whose grant has reached its expiry. And time as a
    /// limit: a connection whose announced change could not be checked for <see cref="CloseAfterChangeUnchecked"/>
    /// is closed.
    /// </summary>
    public void Sweep(DateTime now)
    {
        var interval = Interval;
        var liveControlInterval = LiveControlInterval;
        var closeAfterChangeUnchecked = CloseAfterChangeUnchecked;
        foreach (var handle in _handles.Keys)
        {
            if (handle.MarkRevokedIfUncheckedFor(closeAfterChangeUnchecked))
            {
                _logger.LogWarning("Closing {Subject}: a change was announced for it and what it may do now could not be looked up", handle.Subject);

                // Never throws, and closing is not worth holding the other connections up for.
                _ = CloseRevokedAsync(handle);
                continue;
            }

            var expired = handle.Grant is { } grant && grant.IsExpired(now);
            var maxAge = handle.Subject is LiveControlSubject ? liveControlInterval : interval;

            if (expired || !handle.WasCheckedWithin(maxAge)) handle.RequestRefreshIfIdle();
        }
    }

    internal void Remove(ConnectionHandle handle) => _handles.TryRemove(handle, out _);

    internal async Task<RefreshResult> CheckOnceAsync(ConnectionHandle handle)
    {
        if (handle.IsRevoked) return RefreshResult.Revoked;

        var (subject, changes) = handle.BeginCheck();

        Grant? grant;
        await _checkGate.WaitAsync();
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var resolver = scope.ServiceProvider.GetRequiredService<IGrantResolver>();
            grant = await resolver.ResolveAsync(subject, CancellationToken.None);
        }
        catch (Exception e)
        {
            // A transient failure must not drop a legitimate connection. It is checked again at the next sweep.
            _logger.LogWarning(e, "Error while checking what a {Subject} may do", subject);
            handle.CheckFailed(changes);
            return RefreshResult.Failed;
        }
        finally
        {
            _checkGate.Release();
        }

        if (grant is not null && handle.Accept(grant, changes)) return RefreshResult.Valid;

        await RevokeAsync(handle);
        return RefreshResult.Revoked;
    }

    /// <summary>
    /// Close every connection, whatever it may do: this instance can no longer learn of a change to it. Not a
    /// verdict on any of them; a client that connects again is checked as usual.
    /// </summary>
    /// <remarks>
    /// Returns once every connection is revoked and its close has started, without waiting for the closes: one
    /// can take as long as the other end likes, and the caller has a log to get back to reading.
    /// </remarks>
    public void CloseAll()
    {
        var handles = _handles.Keys.ToArray();
        if (handles.Length == 0) return;

        _logger.LogWarning("Closing all {Count} open connection(s): changes in authority can no longer be learned of", handles.Length);

        // Never throws.
        foreach (var handle in handles) _ = RevokeAsync(handle, log: false);
    }

    private Task RevokeAsync(ConnectionHandle handle, bool log = true)
    {
        if (!handle.MarkRevoked()) return Task.CompletedTask;

        if (log) _logger.LogInformation("Closing {Subject}: it may no longer go on", handle.Subject);

        return CloseRevokedAsync(handle);
    }

    /// <summary>For the one caller that revoked the handle. Never throws.</summary>
    private async Task CloseRevokedAsync(ConnectionHandle handle)
    {
        Remove(handle);

        try
        {
            await handle.CloseConnectionAsync();
        }
        catch (Exception e)
        {
            // It may already be closing on its own. The revoked flag stops everything either way.
            _logger.LogDebug(e, "Error while closing a revoked connection");
        }
    }
}
