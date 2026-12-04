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
    /// <param name="context">The connection.</param>
    /// <param name="publicShareId">The share the connection controls.</param>
    /// <param name="publicShareOwnerId">The share's owner, whose deactivation closes the connection too.</param>
    /// <param name="passwordStamp">The share's password stamp the visitor got in with, null when it had no password.</param>
    public TrackedHubConnection TrackPublicShare(HubCallerContext context, Guid publicShareId, Guid publicShareOwnerId, Guid? passwordStamp)
    {
        var tracked = _connections.GetOrAdd(context.ConnectionId, _ => new TrackedHubConnection(context, userId: null, sessionId: null, apiTokenId: null));
        tracked.AttachPublicShare(publicShareId, publicShareOwnerId, passwordStamp);
        // A logged in connection was already checked, but not against the share: the next call has to.
        tracked.ResetValidation();
        // Kept on the connection too, so a call that arrives after a revocation untracked it can be told apart
        // from an anonymous connection that was never tracked.
        context.Items[PublicShareConnectionKey] = tracked;
        return tracked;
    }

    /// <summary>The public share connection as it was tracked, also after it was untracked.</summary>
    public static TrackedHubConnection? GetPublicShareConnection(HubCallerContext context)
        => context.Items.TryGetValue(PublicShareConnectionKey, out var tracked) ? tracked as TrackedHubConnection : null;

    private static readonly object PublicShareConnectionKey = new();

    public void Untrack(string connectionId) => _connections.TryRemove(connectionId, out _);

    /// <summary>Closes the connections to this public share.</summary>
    /// <returns>How many connections were closed.</returns>
    public int AbortPublicShare(Guid publicShareId) => Abort(c => c.PublicShareId == publicShareId);

    /// <summary>Closes the connections that authenticated with this session.</summary>
    /// <param name="sessionId">The id the session is stored under, see <see cref="GetSessionId"/>.</param>
    /// <returns>How many connections were closed.</returns>
    public int AbortSession(string sessionId) => Abort(c => c.SessionId == sessionId);

    /// <summary>Closes every connection of this user, whatever it authenticated with, and the connections to their public shares.</summary>
    /// <returns>How many connections were closed.</returns>
    public int AbortUser(Guid userId) => Abort(c => c.UserId == userId || c.PublicShareOwnerId == userId);

    /// <summary>Closes the connections that authenticated with this API token.</summary>
    /// <returns>How many connections were closed.</returns>
    public int AbortApiToken(Guid tokenId) => Abort(c => c.ApiTokenId == tokenId);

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
    // 0 means "not validated": Stopwatch timestamps are never 0 in practice.
    private long _lastValidated;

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

    /// <summary>The owner of <see cref="PublicShareId"/>.</summary>
    public Guid? PublicShareOwnerId { get; private set; }

    /// <summary>The share's password stamp when this connection was let in, null when it had no password.</summary>
    public Guid? PasswordStamp { get; private set; }

    public void AttachPublicShare(Guid publicShareId, Guid publicShareOwnerId, Guid? passwordStamp)
    {
        PublicShareId = publicShareId;
        PublicShareOwnerId = publicShareOwnerId;
        PasswordStamp = passwordStamp;
    }

    public bool WasValidatedWithin(TimeSpan interval)
    {
        var lastValidated = Interlocked.Read(ref _lastValidated);
        return lastValidated != 0 && Stopwatch.GetElapsedTime(lastValidated) < interval;
    }

    public void MarkValidated() => Interlocked.Exchange(ref _lastValidated, Stopwatch.GetTimestamp());

    /// <summary>Makes the next call check the connection again.</summary>
    public void ResetValidation() => Interlocked.Exchange(ref _lastValidated, 0);
}
