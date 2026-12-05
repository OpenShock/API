using System.Collections.Frozen;
using Microsoft.EntityFrameworkCore;
using OpenShock.Common.DeviceControl;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Services.Session;

namespace OpenShock.Common.ConnectionAuthority;

/// <inheritdoc />
public sealed class GrantResolver : IGrantResolver
{
    private readonly OpenShockContext _db;
    private readonly ISessionService _sessionService;

    public GrantResolver(OpenShockContext db, ISessionService sessionService)
    {
        _db = db;
        _sessionService = sessionService;
    }

    /// <inheritdoc />
    public async Task<Grant?> ResolveAsync(ConnectionSubject subject, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;

        if (subject.Kind == ConnectionKind.HubSocket)
            return await IsHubStillValid(subject, cancellationToken) ? Grant.Empty : null;

        // Who the connection authenticated as.
        TokenGrant? tokenGrant = null;
        DateTime? expiresAt = null;

        if (subject.ApiTokenId is { } tokenId)
        {
            var token = await _db.ApiTokens
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == tokenId && x.User.UserDeactivation == null, cancellationToken);
            if (token is null || (token.ValidUntil is { } validUntil && validUntil < now)) return null;

            // Live control is one endpoint behind one permission, so losing it ends the connection. A hub
            // connection serves several and checks the permission on each call.
            if (subject.Kind == ConnectionKind.LiveControl && !token.Permissions.IsAllowed(PermissionType.Shockers_Use)) return null;

            tokenGrant = TokenGrant.From(token);
            expiresAt = token.ValidUntil;
        }
        else if (subject.SessionToken is { } sessionToken)
        {
            // Sessions are deleted on logout, on deactivation and on a password reset.
            var session = await _sessionService.GetSessionByTokenAsync(sessionToken);
            if (session is null || session.UserId != subject.UserId) return null;

            // That deletion happens in Redis after the database commit and can fail, leaving the session behind.
            // The account itself is the authority, as it is when a session authenticates a request.
            var active = await _db.Users.AnyAsync(u => u.Id == session.UserId && u.ActivatedAt != null && u.UserDeactivation == null, cancellationToken);
            if (!active) return null;
        }
        else if (subject.Kind == ConnectionKind.LiveControl)
        {
            // Live control is never anonymous.
            return null;
        }

        // What it is connected to.
        if (subject.PublicShareId is { } publicShareId)
        {
            // A public share connection may go on while the share exists, has not expired, its owner is active and
            // its password was not set or changed since the visitor got in.
            var passwordStamp = subject.PublicSharePasswordStamp;
            var share = await _db.PublicShares
                .Where(x =>
                    x.Id == publicShareId &&
                    (x.ExpiresAt == null || x.ExpiresAt > now) &&
                    x.Owner.UserDeactivation == null &&
                    x.PasswordStamp == passwordStamp)
                .Select(x => new { x.ExpiresAt })
                .FirstOrDefaultAsync(cancellationToken);
            if (share is null) return null;

            expiresAt = Earliest(expiresAt, share.ExpiresAt);
        }

        FrozenDictionary<Guid, ShockerGrant>? shockers = null;
        if (subject.Kind == ConnectionKind.LiveControl)
        {
            if (subject is not { DeviceId: { } deviceId, DeviceOwnerId: { } ownerId, UserId: { } userId }) return null;

            // Someone controlling a shared hub loses it when the owner is deactivated.
            if (ownerId != userId && !await _db.Users.AnyAsync(u => u.Id == ownerId && u.UserDeactivation == null, cancellationToken))
                return null;

            // Losing every share leaves the connection open with nothing to control: a share can come back, and
            // the client is told per frame that the shocker is not there.
            var controllable = await _db.Shockers
                .AsNoTracking()
                .Where(x => x.DeviceId == deviceId)
                .ControllableBy(userId)
                .ToArrayAsync(cancellationToken);

            shockers = controllable.ToFrozenDictionary(
                x => x.ShockerId,
                x => new ShockerGrant(x.Paused, SharePermsAndLimits.Intersect(x.ShockerPermsAndLimits, x.PermsAndLimits)));
        }

        return new Grant { Token = tokenGrant, Shockers = shockers, ExpiresAt = expiresAt };
    }

    /// <summary>
    /// A hub may stay connected while it exists, still has the token it connected with and its owner is active,
    /// the same as what lets it connect.
    /// </summary>
    private Task<bool> IsHubStillValid(ConnectionSubject subject, CancellationToken cancellationToken)
    {
        if (subject is not { DeviceId: { } deviceId, HubToken: { } hubToken }) return Task.FromResult(false);

        return _db.Devices.AnyAsync(x => x.Id == deviceId && x.Token == hubToken && x.Owner.UserDeactivation == null, cancellationToken);
    }

    private static DateTime? Earliest(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a < b ? a : b;
}
