using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// The long-lived connections open on this instance and what each may currently do.
/// </summary>
/// <remarks>
/// A connection is authenticated once, when it opens, and then lives for as long as the client likes. This is
/// what keeps it from outliving the session, token, share or account it depends on. Three things make a
/// connection look again, and they all end in the same <see cref="ConnectionHandle.RefreshAsync"/>:
/// <list type="bullet">
/// <item>registering, which closes the gap between authenticating and being reachable by a change;</item>
/// <item>a change announced over Redis, see <see cref="Signal"/>, or the chance that one was missed, see
/// <see cref="SignalAll"/>;</item>
/// <item>time, for a change whose announcement was lost or a grant that simply expired, see
/// <see cref="ConnectionAuthoritySweeper"/> and <see cref="ConnectionHandle.EnsureFreshAsync"/>.</item>
/// </list>
/// Local to the process: every instance tracks its own connections and reacts to the same Redis messages.
/// A change is matched against every connection, which is fine for how rarely authority changes.
/// </remarks>
public sealed class ConnectionAuthorityRegistry
{
    private readonly ConcurrentDictionary<ConnectionHandle, byte> _handles = new();
    /// <summary>
    /// How many connections may be looked at at once. Connections that opened together come due together, and a
    /// change to one account or hub can reach many; this keeps either from taking every database connection.
    /// </summary>
    private const int MaxConcurrentLooks = 32;

    private readonly SemaphoreSlim _lookGate = new(MaxConcurrentLooks, MaxConcurrentLooks);
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<ConnectionAuthorityOptions> _options;
    private readonly ILogger<ConnectionAuthorityRegistry> _logger;

    public ConnectionAuthorityRegistry(IServiceScopeFactory scopeFactory, IOptions<ConnectionAuthorityOptions> options, ILogger<ConnectionAuthorityRegistry> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options;
        _logger = logger;
    }

    /// <summary>How long a successful look stays good before time alone is a reason to look again.</summary>
    public TimeSpan Interval => _options.Value.Interval;

    public int Count => _handles.Count;

    /// <summary>
    /// Start tracking a connection without looking at it yet, for one whose first use will. Changes reach it from
    /// here on.
    /// </summary>
    public ConnectionHandle Track(ConnectionSubject subject, IAuthorizedConnection connection)
    {
        var handle = new ConnectionHandle(this, subject, connection);
        _handles[handle] = 0;
        return handle;
    }

    /// <summary>
    /// Start tracking a connection and look at it once. The connection was authenticated before it was tracked,
    /// so a change announced in between found nothing to act on; this look sees it.
    /// </summary>
    /// <returns>
    /// The handle, and how that first look went. On <see cref="RefreshResult.Revoked"/> the connection was already
    /// closed and is no longer tracked.
    /// </returns>
    public async Task<(ConnectionHandle Handle, RefreshResult Result)> RegisterAsync(ConnectionSubject subject, IAuthorizedConnection connection)
    {
        var handle = Track(subject, connection);
        var result = await handle.RefreshAsync();
        return (handle, result);
    }

    /// <summary>
    /// Something changed: every connection it can affect looks again. Returns at once, so it is safe to call from
    /// a Redis callback.
    /// </summary>
    public void Signal(AuthorityChange change)
    {
        foreach (var handle in _handles.Keys)
        {
            if (handle.Subject.IsAffectedBy(change)) handle.RequestRefresh();
        }
    }

    /// <summary>
    /// Changes may have been announced while this instance could not hear them (its Redis connection was down), so
    /// no connection's last look can be trusted. Connections that are checked periodically look again now; hub
    /// connections look again on their next call, as they would once their interval had passed.
    /// </summary>
    public void SignalAll()
    {
        foreach (var handle in _handles.Keys)
        {
            handle.Invalidate();
            if (handle.Subject.Kind != ConnectionKind.SignalR) handle.RequestRefreshIfIdle();
        }
    }

    /// <summary>
    /// Time as a reason to look again: connections that are checked periodically and are due, and any connection
    /// whose grant has reached its expiry.
    /// </summary>
    public void Sweep(DateTime now)
    {
        var interval = Interval;
        foreach (var handle in _handles.Keys)
        {
            var expired = handle.Grant is { } grant && grant.IsExpired(now);
            var due = handle.Subject.Kind != ConnectionKind.SignalR && !handle.WasValidatedWithin(interval);

            if (expired || due) handle.RequestRefreshIfIdle();
        }
    }

    internal void Remove(ConnectionHandle handle) => _handles.TryRemove(handle, out _);

    internal async Task<RefreshResult> ResolveOnceAsync(ConnectionHandle handle)
    {
        if (handle.IsRevoked) return RefreshResult.Revoked;

        Grant? grant;
        await _lookGate.WaitAsync();
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var resolver = scope.ServiceProvider.GetRequiredService<IGrantResolver>();
            grant = await resolver.ResolveAsync(handle.Subject, CancellationToken.None);
        }
        catch (Exception e)
        {
            // A transient failure must not drop a legitimate connection. It keeps what it had and is looked at
            // again on the next reason to.
            _logger.LogWarning(e, "Error while checking what a {Kind} connection may do", handle.Subject.Kind);
            return RefreshResult.Failed;
        }
        finally
        {
            _lookGate.Release();
        }

        if (grant is not null && handle.Accept(grant)) return RefreshResult.Valid;

        await RevokeAsync(handle);
        return RefreshResult.Revoked;
    }

    private async Task RevokeAsync(ConnectionHandle handle)
    {
        if (!handle.MarkRevoked()) return;
        Remove(handle);

        var subject = handle.Subject;
        _logger.LogInformation(
            "Closing {Kind} connection of user [{UserId}] (hub [{DeviceId}], public share [{PublicShareId}]): it may no longer go on",
            subject.Kind, subject.UserId, subject.DeviceId, subject.PublicShareId);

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

public sealed class ConnectionAuthorityOptions
{
    /// <summary>
    /// How long a connection's last successful check stays good. Changes normally reach a connection at once
    /// through Redis; this bounds how long one can go on when that message was lost.
    /// </summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(1);
}
