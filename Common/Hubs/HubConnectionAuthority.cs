using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using OpenShock.Common.Authentication;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Extensions;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.Common.Hubs;

/// <summary>
/// Registers SignalR hub connections with the <see cref="ConnectionAuthorityRegistry"/>. It builds the subject for
/// each connection and stores the connection's <see cref="ConnectionHandle"/> in the connection's items.
/// </summary>
public sealed class HubConnectionAuthority
{
    private static readonly object HandleKey = new();

    private readonly ConnectionAuthorityRegistry _registry;

    public HubConnectionAuthority(ConnectionAuthorityRegistry registry)
    {
        _registry = registry;
    }

    public TimeSpan Interval => _registry.Interval;

    /// <summary>
    /// Returns the connection's handle, or null if the connection was never tracked. The handle stays available
    /// after the connection was revoked or untracked, so the hub filter can recognise a queued call on a closed
    /// connection.
    /// </summary>
    public static ConnectionHandle? Get(HubCallerContext context)
        => context.Items.TryGetValue(HandleKey, out var handle) ? handle as ConnectionHandle : null;

    /// <summary>True when the connection authenticated with a session or an API token.</summary>
    public static bool IsAuthenticated(HubCallerContext context)
    {
        var user = context.User;
        return user is not null && (user.HasOpenShockApiTokenIdentity() || user.TryGetOpenShockUserIdentity() is not null);
    }

    /// <summary>
    /// Starts tracking a connection, using the session or API token it authenticated with as its subject. Anonymous
    /// connections have no access that could be revoked and are not tracked.
    /// </summary>
    /// <returns>The handle, which has not been checked yet. Null for an anonymous connection.</returns>
    public ConnectionHandle? Track(HubCallerContext context)
    {
        var user = context.User;
        if (user is null) return null;

        // No user id claim, so no subject can be built. If the connection is authenticated anyway, it stays
        // untracked and the hub filter refuses its first call.
        if (!user.TryGetClaimValueAsGuid(ClaimTypes.NameIdentifier, out var userId)) return null;
        var httpContext = context.GetHttpContext();

        ConnectionCredential credential;
        TokenGrant? connectedWith = null;

        if (user.HasOpenShockApiTokenIdentity())
        {
            if (!user.TryGetClaimValueAsGuid(OpenShockAuthClaims.ApiTokenId, out var tokenId)) return null;

            var token = httpContext?.GetItemByType<ApiToken>();
            if (token is not null) connectedWith = TokenGrant.From(token);
            credential = new ApiTokenCredential(userId, tokenId);
        }
        else if (user.TryGetOpenShockUserIdentity() is not null
                 && httpContext is not null
                 && httpContext.TryGetUserSessionToken(out var sessionToken))
        {
            credential = new SessionCredential(userId, sessionToken);
        }
        else
        {
            return null;
        }

        var handle = _registry.Track(
            new SignalRSubject(credential),
            new SignalRConnection(context, usesToken: credential is ApiTokenCredential, connectedWith));
        context.Items[HandleKey] = handle;
        return handle;
    }

    /// <summary>
    /// Adds a public share to the connection's subject, so the connection is closed when the share is deleted, expires
    /// or gets a new password. A guest connection is not tracked yet and is tracked here. The grant becomes stale,
    /// so the connection's next hub call checks the share. That check covers any change made after the caller read
    /// the share.
    /// </summary>
    /// <param name="context">The connection.</param>
    /// <param name="publicShareId">The share the connection controls.</param>
    /// <param name="publicShareOwnerId">The share's owner. The connection is closed when the owner is deactivated.</param>
    /// <param name="passwordStamp">The share's password stamp when the visitor entered. Null when the share had no password.</param>
    public void AttachPublicShare(HubCallerContext context, Guid publicShareId, Guid publicShareOwnerId, Guid? passwordStamp)
    {
        var access = new PublicShareAccess(publicShareId, publicShareOwnerId, passwordStamp);

        var handle = Get(context);
        if (handle is null)
        {
            context.Items[HandleKey] = _registry.Track(
                new SignalRSubject(Credential: null, access),
                new SignalRConnection(context, usesToken: false, connectedWith: null));
            return;
        }

        // The cast is safe: only this class tracks hub connections, and it always uses a SignalRSubject.
        handle.UpdateSubject((SignalRSubject)handle.Subject with { PublicShare = access });
    }

    /// <summary>Stops tracking the connection. Its handle can still be read with <see cref="Get"/>.</summary>
    public static void Untrack(HubCallerContext context) => Get(context)?.Dispose();

    private sealed class SignalRConnection : IAuthorizedConnection
    {
        private readonly HubCallerContext _context;
        private readonly bool _usesToken;
        private readonly TokenGrant? _connectedWith;

        public SignalRConnection(HubCallerContext context, bool usesToken, TokenGrant? connectedWith)
        {
            _context = context;
            _usesToken = usesToken;
            _connectedWith = connectedWith;
        }

        /// <summary>
        /// Accepts the grant only if the API token still has the pause state, permissions and limits it had when the
        /// connection opened. A hub connection copies those from the token once and uses them for every call, so after
        /// any change to the token the connection is closed and the client reconnects with the current values.
        /// Connections that use a session accept every grant.
        /// </summary>
        public bool TryApplyGrant(Grant grant)
        {
            if (!_usesToken) return true;
            return _connectedWith is not null && grant.Token is not null && grant.Token.GrantsTheSameAs(_connectedWith);
        }

        /// <summary>Aborts the connection. This also discards the hub calls it still had queued.</summary>
        public Task CloseAsync(RevokeReason reason)
        {
            // Abort carries no reason to the client. A call still queued on the connection gets one from the hub filter.
            _context.Abort();
            return Task.CompletedTask;
        }
    }
}
