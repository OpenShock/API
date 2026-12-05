using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using OpenShock.Common.Authentication;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Extensions;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.Common.Hubs;

/// <summary>
/// Puts SignalR hub connections under the <see cref="ConnectionAuthorityRegistry"/>: describes what each one
/// depends on and keeps its <see cref="ConnectionHandle"/> on the connection.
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
    /// The connection's handle, also after it was revoked or untracked, so a call still queued on a closed
    /// connection can be told apart from one on a connection that was never tracked.
    /// </summary>
    public static ConnectionHandle? Get(HubCallerContext context)
        => context.Items.TryGetValue(HandleKey, out var handle) ? handle as ConnectionHandle : null;

    /// <summary>Whether the connection authenticated with something that can be revoked.</summary>
    public static bool IsAuthenticated(HubCallerContext context)
        => context.User is { } user && (user.HasOpenShockApiTokenIdentity() || user.TryGetOpenShockUserIdentity() is not null);

    /// <summary>
    /// Starts tracking a connection by what it authenticated with. Anonymous connections hold nothing that can be
    /// revoked and are skipped.
    /// </summary>
    /// <returns>The handle, not yet checked, or null when the connection was skipped.</returns>
    public ConnectionHandle? Track(HubCallerContext context)
    {
        var user = context.User;
        if (user is null) return null;

        Guid? userId = user.TryGetClaimValueAsGuid(ClaimTypes.NameIdentifier, out var parsedUserId) ? parsedUserId : null;
        var httpContext = context.GetHttpContext();

        ConnectionSubject subject;
        TokenGrant? connectedWith = null;
        var usesToken = false;

        if (user.HasOpenShockApiTokenIdentity())
        {
            if (!user.TryGetClaimValueAsGuid(OpenShockAuthClaims.ApiTokenId, out var tokenId)) return null;

            usesToken = true;
            if (httpContext?.GetItemByType<ApiToken>() is { } token) connectedWith = TokenGrant.From(token);
            subject = new ConnectionSubject { Kind = ConnectionKind.SignalR, UserId = userId, ApiTokenId = tokenId };
        }
        else if (user.TryGetOpenShockUserIdentity() is not null
                 && httpContext is not null
                 && httpContext.TryGetUserSessionToken(out var sessionToken))
        {
            subject = new ConnectionSubject
            {
                Kind = ConnectionKind.SignalR,
                UserId = userId,
                SessionToken = sessionToken,
                SessionId = SessionIds.FromToken(sessionToken)
            };
        }
        else
        {
            return null;
        }

        var handle = _registry.Track(subject, new SignalRConnection(context, usesToken, connectedWith));
        context.Items[HandleKey] = handle;
        return handle;
    }

    /// <summary>
    /// Makes the connection depend on a public share as well, so it is closed when the share's access changes.
    /// Tracks the connection if it was not (a guest). Its next call checks the share, covering a change made since
    /// the caller read it.
    /// </summary>
    /// <param name="context">The connection.</param>
    /// <param name="publicShareId">The share the connection controls.</param>
    /// <param name="publicShareOwnerId">The share's owner, whose deactivation closes the connection too.</param>
    /// <param name="passwordStamp">The share's password stamp the visitor got in with, null when it had no password.</param>
    public void AttachPublicShare(HubCallerContext context, Guid publicShareId, Guid publicShareOwnerId, Guid? passwordStamp)
    {
        var handle = Get(context);
        if (handle is null)
        {
            var subject = new ConnectionSubject
            {
                Kind = ConnectionKind.SignalR,
                PublicShareId = publicShareId,
                PublicShareOwnerId = publicShareOwnerId,
                PublicSharePasswordStamp = passwordStamp
            };

            context.Items[HandleKey] = _registry.Track(subject, new SignalRConnection(context, usesToken: false, connectedWith: null));
            return;
        }

        handle.UpdateSubject(handle.Subject with
        {
            PublicShareId = publicShareId,
            PublicShareOwnerId = publicShareOwnerId,
            PublicSharePasswordStamp = passwordStamp
        });
    }

    /// <summary>Stops tracking the connection. Its handle stays readable through <see cref="Get"/>.</summary>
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
        /// A hub connection keeps the token it opened with for all its calls, so it can only go on while that
        /// token still grants the same. Any change closes it, and the client reconnects with the token as it is now.
        /// </summary>
        public bool TryApplyGrant(Grant grant)
        {
            if (!_usesToken) return true;
            return _connectedWith is not null && grant.Token is { } current && current.GrantsTheSameAs(_connectedWith);
        }

        /// <summary>Aborting also discards the calls the connection still had queued.</summary>
        public Task CloseAsync()
        {
            _context.Abort();
            return Task.CompletedTask;
        }
    }
}
