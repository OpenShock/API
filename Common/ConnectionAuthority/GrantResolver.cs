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

        // A hub connection serves several endpoints and checks the token's permissions on each call, so none is
        // asked for here.
        var grant = Grant.Empty;
        if (subject.Credential is { } credential)
        {
            grant = await ResolveCredential(credential, requiredPermission: null, now, cancellationToken);
            if (grant is null) return null;
        }

        if (subject.PublicShare is not { } access) return grant;

        // A public share connection may go on while the share exists, has not expired, its owner is active and
        // its password was not set or changed since the visitor got in.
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
        // Live control is one endpoint behind one permission, so losing it ends the connection.
        var grant = await ResolveCredential(subject.Credential, PermissionType.Shockers_Use, DateTime.UtcNow, cancellationToken);
        if (grant is null) return null;

        var userId = subject.Credential.UserId;

        // Someone controlling a shared hub loses it when the owner is deactivated.
        if (subject.DeviceOwnerId != userId && !await _db.Users.AnyAsync(u => u.Id == subject.DeviceOwnerId && u.UserDeactivation == null, cancellationToken))
            return null;

        // Losing every share leaves the connection open with nothing to control: a share can come back, and
        // the client is told per frame that the shocker is not there.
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
    /// A hub may stay connected while it exists, still has the token it connected with and its owner is active,
    /// the same as what lets it connect.
    /// </summary>
    private async Task<Grant?> ResolveHubSocket(HubSocketSubject subject, CancellationToken cancellationToken)
    {
        var valid = await _db.Devices.AnyAsync(x => x.Id == subject.DeviceId && x.Token == subject.HubToken && x.Owner.UserDeactivation == null, cancellationToken);
        return valid ? Grant.Empty : null;
    }

    /// <summary>What the thing a connection authenticated with still grants, or null when it may no longer be used.</summary>
    /// <param name="credential">What the connection authenticated with.</param>
    /// <param name="requiredPermission">A permission an API token must still have for the connection to go on.</param>
    /// <param name="now">The time to hold a token's expiry against.</param>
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
        if (token is null || (token.ValidUntil is { } validUntil && validUntil < now)) return null;
        if (requiredPermission is { } permission && !token.Permissions.IsAllowed(permission)) return null;

        return new Grant { Token = TokenGrant.From(token), ExpiresAt = token.ValidUntil };
    }

    private async Task<Grant?> ResolveSession(SessionCredential credential, CancellationToken cancellationToken)
    {
        // Sessions are deleted on logout, on deactivation and on a password reset.
        var session = await _sessionService.GetSessionByTokenAsync(credential.SessionToken);
        if (session is null || session.UserId != credential.UserId) return null;

        // That deletion happens in Redis after the database commit and can fail, leaving the session behind.
        // The account itself is the authority, as it is when a session authenticates a request.
        var active = await _db.Users.AnyAsync(u => u.Id == session.UserId && u.ActivatedAt != null && u.UserDeactivation == null, cancellationToken);
        if (!active) return null;

        // Reaching its lifetime ends a session without anyone deleting it, so the grant ends with it. That can
        // happen while the account was being looked up, and then there is nothing left to grant.
        if (session.Expires?.UtcDateTime is not { } expiresAt) return Grant.Empty;
        return expiresAt > DateTime.UtcNow ? new Grant { ExpiresAt = expiresAt } : null;
    }

    private static DateTime? Earliest(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a < b ? a : b;
}
