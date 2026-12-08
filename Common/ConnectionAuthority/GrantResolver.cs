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
    public Task<Grant?> ResolveAsync(ConnectionSubject subject, CancellationToken cancellationToken) => subject switch
    {
        SignalRSubject signalR => ResolveSignalR(signalR, cancellationToken),
        LiveControlSubject liveControl => ResolveLiveControl(liveControl, cancellationToken),
        HubSocketSubject hubSocket => ResolveHubSocket(hubSocket, cancellationToken)
    };

    private async Task<Grant?> ResolveSignalR(SignalRSubject subject, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;

        // No permission is required here. A SignalR connection serves several hub methods, and each method checks
        // the token's permissions itself.
        var grant = Grant.Empty;
        if (subject.Credential is not null)
        {
            grant = await ResolveCredential(subject.Credential, requiredPermission: null, now, cancellationToken);
            if (grant is null) return null;
        }

        var access = subject.PublicShare;
        if (access is null) return grant;

        // The connection keeps access while the share exists, has not expired, its owner is active, and no
        // password was set or changed since the visitor entered (the password stamp still matches).
        var share = await _db.PublicShares
            .Where(x => x.Id == access.PublicShareId && x.PasswordStamp == access.PasswordStamp)
            .OpenToVisitors(now)
            .Select(x => new { x.ExpiresAt })
            .FirstOrDefaultAsync(cancellationToken);
        if (share is null) return null;

        return grant with { ExpiresAt = Earliest(grant.ExpiresAt, share.ExpiresAt) };
    }

    private async Task<Grant?> ResolveLiveControl(LiveControlSubject subject, CancellationToken cancellationToken)
    {
        // Live control is a single endpoint that needs shockers.use, so a token without it has no access at all.
        var grant = await ResolveCredential(subject.Credential, PermissionType.Shockers_Use, DateTime.UtcNow, cancellationToken);
        if (grant is null) return null;

        var userId = subject.Credential.UserId;

        // When the hub belongs to someone else and that owner is deactivated, the shared access ends.
        if (subject.DeviceOwnerId != userId)
        {
            var ownerIsActive = await _db.Users.AnyAsync(u => u.Id == subject.DeviceOwnerId && u.UserDeactivation == null, cancellationToken);
            if (!ownerIsActive) return null;
        }

        // A user with no shares left keeps the connection, with an empty shocker list. A share can be added
        // again, and until then each control frame is answered with "shocker not found".
        var controllable = await _db.Shockers
            .AsNoTracking()
            .Where(x => x.DeviceId == subject.DeviceId)
            .ControllableBy(userId)
            .ToArrayAsync(cancellationToken);

        return grant with
        {
            Shockers = controllable.ToFrozenDictionary(
                x => x.ShockerId,
                x => new ShockerGrant(x.Paused, SharePermsAndLimits.Intersect(x.ShockerPermsAndLimits, x.PermsAndLimits)))
        };
    }

    /// <summary>
    /// A hub may stay connected while it exists, its token is still the one it connected with, and its owner is
    /// active. These are the same conditions that let it connect.
    /// </summary>
    private async Task<Grant?> ResolveHubSocket(HubSocketSubject subject, CancellationToken cancellationToken)
    {
        var valid = await _db.Devices.AnyAsync(x => x.Id == subject.DeviceId && x.Token == subject.HubToken && x.Owner.UserDeactivation == null, cancellationToken);
        return valid ? Grant.Empty : null;
    }

    /// <summary>Reads the grant for a credential. Returns null when the credential is no longer valid.</summary>
    /// <param name="credential">What the connection authenticated with.</param>
    /// <param name="requiredPermission">If set, an API token without this permission is treated as invalid.</param>
    /// <param name="now">The time an API token's expiry is compared against.</param>
    /// <param name="cancellationToken"></param>
    private Task<Grant?> ResolveCredential(ConnectionCredential credential, PermissionType? requiredPermission, DateTime now, CancellationToken cancellationToken) => credential switch
    {
        ApiTokenCredential apiToken => ResolveApiToken(apiToken, requiredPermission, now, cancellationToken),
        SessionCredential session => ResolveSession(session, cancellationToken)
    };

    private async Task<Grant?> ResolveApiToken(ApiTokenCredential credential, PermissionType? requiredPermission, DateTime now, CancellationToken cancellationToken)
    {
        var token = await _db.ApiTokens
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == credential.TokenId && x.User.UserDeactivation == null, cancellationToken);
        if (token is null || (token.ValidUntil.HasValue && token.ValidUntil.Value < now)) return null;
        if (requiredPermission.HasValue && !token.Permissions.IsAllowed(requiredPermission.Value)) return null;

        return new Grant { Token = TokenGrant.From(token), ExpiresAt = token.ValidUntil };
    }

    private async Task<Grant?> ResolveSession(SessionCredential credential, CancellationToken cancellationToken)
    {
        // A missing session means it was deleted (logout, deactivation, password reset) or expired in Redis.
        var session = await _sessionService.GetSessionByTokenAsync(credential.SessionToken);
        if (session is null || session.UserId != credential.UserId) return null;

        // Also check the account in the database. Sessions are deleted from Redis after the database commit, and
        // that delete can fail, which leaves a session behind for a deactivated account. Request authentication
        // checks the account the same way.
        var active = await _db.Users.AnyAsync(u => u.Id == session.UserId && u.ActivatedAt != null && u.UserDeactivation == null, cancellationToken);
        if (!active) return null;

        // The grant expires when the session does, because nothing announces a session expiry. The session can
        // also expire during the account lookup above, in which case there is no access left.
        if (!session.Expires.HasValue) return Grant.Empty;

        var expiresAt = session.Expires.Value.UtcDateTime;
        return expiresAt > DateTime.UtcNow ? new Grant { ExpiresAt = expiresAt } : null;
    }

    private static DateTime? Earliest(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a < b ? a : b;
}
