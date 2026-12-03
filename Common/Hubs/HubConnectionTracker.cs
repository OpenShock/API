using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.AspNetCore.SignalR;
using OpenShock.Common.Authentication;
using OpenShock.Common.Constants;
using OpenShock.Common.Extensions;
using OpenShock.Common.Utils;

namespace OpenShock.Common.Hubs;

/// <summary>
/// The authenticated hub connections open on this instance, by what they authenticated with. Lets a
/// revocation that arrives over Redis close the affected connections right away, instead of each connection
/// finding out the next time it asks the database (see <see cref="RevalidateAuthenticationHubFilter"/>).
/// </summary>
/// <remarks>
/// Local to the process: every instance tracks its own connections and reacts to the same Redis message.
/// Lookups scan all connections, which is fine for how rarely sessions and tokens are revoked.
/// </remarks>
public sealed class HubConnectionTracker
{
    private readonly ConcurrentDictionary<string, TrackedHubConnection> _connections = new();

    public TrackedHubConnection? Get(string connectionId)
        => _connections.GetValueOrDefault(connectionId);

    /// <summary>Starts tracking a connection. Anonymous connections hold nothing that can be revoked and are skipped.</summary>
    /// <returns>The tracked connection, or null when it was skipped.</returns>
    public TrackedHubConnection? Track(HubCallerContext context)
    {
        var user = context.User;
        if (user is null) return null;

        Guid? userId = Guid.TryParse(context.UserIdentifier, out var parsedUserId) ? parsedUserId : null;

        if (user.HasOpenShockApiTokenIdentity())
        {
            if (!user.TryGetClaimValueAsGuid(OpenShockAuthClaims.ApiTokenId, out var tokenId)) return null;

            return _connections[context.ConnectionId] = new TrackedHubConnection(context, userId, sessionId: null, tokenId);
        }

        if (user.TryGetOpenShockUserIdentity() is not null
            && context.GetHttpContext() is { } httpContext
            && httpContext.TryGetUserSessionToken(out var sessionToken))
        {
            return _connections[context.ConnectionId] = new TrackedHubConnection(context, userId, GetSessionId(sessionToken), apiTokenId: null);
        }

        return null;
    }

    /// <summary>
    /// Starts tracking a public share connection, or marks an already tracked (logged in) one as such, so it is
    /// closed when the share's access changes.
    /// </summary>
    /// <param name="passwordStamp">The share's password stamp the visitor got in with, null when it had no password.</param>
    public TrackedHubConnection TrackPublicShare(HubCallerContext context, Guid publicShareId, Guid? passwordStamp)
    {
        var tracked = _connections.GetOrAdd(context.ConnectionId, _ => new TrackedHubConnection(context, userId: null, sessionId: null, apiTokenId: null));
        tracked.AttachPublicShare(publicShareId, passwordStamp);
        // A logged in connection was already checked, but not against the share: the next call has to.
        tracked.Invalidate();
        return tracked;
    }

    public void Untrack(string connectionId) => _connections.TryRemove(connectionId, out _);

    /// <summary>Closes the connections to this public share.</summary>
    /// <returns>How many connections were closed.</returns>
    public int AbortPublicShare(Guid publicShareId) => Abort(c => c.PublicShareId == publicShareId);

    /// <summary>Closes the connections that authenticated with this session.</summary>
    /// <param name="sessionId">The id the session is stored under, see <see cref="GetSessionId"/>.</param>
    /// <returns>How many connections were closed.</returns>
    public int AbortSession(string sessionId) => Abort(c => c.SessionId == sessionId);

    /// <summary>Closes every connection of this user, whatever it authenticated with.</summary>
    /// <returns>How many connections were closed.</returns>
    public int AbortUser(Guid userId) => Abort(c => c.UserId == userId);

    /// <summary>Closes the connections that authenticated with this API token.</summary>
    /// <returns>How many connections were closed.</returns>
    public int AbortApiToken(Guid tokenId) => Abort(c => c.ApiTokenId == tokenId);

    public bool HasApiTokenConnections(Guid tokenId)
    {
        foreach (var connection in _connections.Values)
        {
            if (connection.ApiTokenId == tokenId) return true;
        }

        return false;
    }

    /// <summary>
    /// Makes the connections using this API token read it from the database again on their next call, so a
    /// change to its permissions, pause state or limits applies from then on.
    /// </summary>
    public void InvalidateApiToken(Guid tokenId)
    {
        foreach (var connection in _connections.Values)
        {
            if (connection.ApiTokenId == tokenId) connection.Invalidate();
        }
    }

    /// <summary>The id a session is stored under in Redis: the hash of its token (old tokens are stored as they are).</summary>
    public static string GetSessionId(string sessionToken)
        => sessionToken.Length == AuthConstants.GeneratedTokenLength ? HashingUtils.HashToken(sessionToken) : sessionToken;

    private int Abort(Func<TrackedHubConnection, bool> predicate)
    {
        var aborted = 0;
        foreach (var (connectionId, connection) in _connections)
        {
            if (!predicate(connection)) continue;

            // Dropped here as well as on disconnect, so a message that arrives twice finds nothing.
            _connections.TryRemove(connectionId, out _);
            connection.Context.Abort();
            aborted++;
        }

        return aborted;
    }
}

public sealed class TrackedHubConnection
{
    private readonly Lock _lock = new();

    // 0 means "not validated": Stopwatch timestamps are never 0 in practice, and a false "not validated"
    // only costs one extra check.
    private long _lastValidated;

    // Bumped by every invalidation, so a check that read the database before one cannot be recorded after it.
    private long _generation;

    public TrackedHubConnection(HubCallerContext context, Guid? userId, string? sessionId, Guid? apiTokenId)
    {
        Context = context;
        UserId = userId;
        SessionId = sessionId;
        ApiTokenId = apiTokenId;
    }

    public HubCallerContext Context { get; }
    public Guid? UserId { get; }
    public string? SessionId { get; }
    public Guid? ApiTokenId { get; }

    /// <summary>The public share this connection controls, null for other hubs.</summary>
    public Guid? PublicShareId { get; private set; }

    /// <summary>The share's password stamp when this connection was let in, null when it had no password.</summary>
    public Guid? PasswordStamp { get; private set; }

    public void AttachPublicShare(Guid publicShareId, Guid? passwordStamp)
    {
        PublicShareId = publicShareId;
        PasswordStamp = passwordStamp;
    }

    /// <summary>Taken before a check reads the database, and handed to <see cref="TryMarkValidated"/> after.</summary>
    public long Generation
    {
        get { lock (_lock) return _generation; }
    }

    public bool WasValidatedWithin(TimeSpan interval)
    {
        lock (_lock)
        {
            return _lastValidated != 0 && Stopwatch.GetElapsedTime(_lastValidated) < interval;
        }
    }

    /// <summary>Records a successful check, unless the connection was invalidated since it started.</summary>
    /// <param name="generation">The <see cref="Generation"/> from before the check read the database.</param>
    /// <returns>False when the check is stale and what it read must not be used.</returns>
    public bool TryMarkValidated(long generation)
    {
        lock (_lock)
        {
            if (generation != _generation) return false;

            _lastValidated = Stopwatch.GetTimestamp();
            return true;
        }
    }

    public void Invalidate()
    {
        lock (_lock)
        {
            _generation++;
            _lastValidated = 0;
        }
    }
}
