using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Extensions;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Results;
using OpenShock.Common.Services.RedisPubSub;
using OpenShock.Common.Utils;
using OpenShock.Common.Validation;

namespace OpenShock.API.Services.PublicShares;

/// <inheritdoc />
public sealed class PublicShareService : IPublicShareService
{
    private readonly OpenShockContext _db;
    private readonly IRedisPubService _redisPubService;

    /// <summary>
    /// DI Constructor
    /// </summary>
    /// <param name="db"></param>
    /// <param name="redisPubService"></param>
    public PublicShareService(OpenShockContext db, IRedisPubService redisPubService)
    {
        _db = db;
        _redisPubService = redisPubService;
    }

    /// <inheritdoc />
    public async Task<Union3<PreparedSlug, SlugInvalid, SlugTaken>> PrepareSlugAsync(Guid ownerId, string? requested, Guid? publicShareId, CancellationToken cancellationToken = default)
    {
        if (requested is null) return new PreparedSlug(null);

        var slug = requested.ToLowerInvariant();
        if (!SlugValidator.IsValid(slug)) return new SlugInvalid();

        var now = DateTime.UtcNow;
        await _db.PublicShares
            // The share being edited is left out. If it expired a moment ago, clearing its slug here would not be
            // undone by the save that follows, because the slug it keeps is unchanged as far as EF Core can tell.
            .Where(x => x.OwnerId == ownerId && x.Slug == slug && x.Id != publicShareId && x.ExpiresAt != null && x.ExpiresAt <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Slug, (string?)null), cancellationToken);

        var taken = await _db.PublicShares.AnyAsync(x => x.OwnerId == ownerId && x.Slug == slug && x.Id != publicShareId, cancellationToken);
        if (taken) return new SlugTaken();

        return new PreparedSlug(slug);
    }

    /// <inheritdoc />
    public async Task<Union4<PublicShare, NotFound, SlugInvalid, SlugTaken>> EditAsync(Guid ownerId, Guid publicShareId, string name, string? requestedSlug, DateTime? expiresOn, CancellationToken cancellationToken = default)
    {
        var share = await FindLiveAsync(ownerId, publicShareId, cancellationToken);
        if (share is null) return new NotFound();

        var slugResult = await PrepareSlugAsync(ownerId, requestedSlug, publicShareId, cancellationToken);
        if (slugResult is not PreparedSlug slug)
        {
            return slugResult switch
            {
                SlugInvalid invalid => invalid,
                SlugTaken slugTaken => slugTaken,
                PreparedSlug => throw new UnreachableException()
            };
        }

        share.Name = name;
        share.Slug = slug.Value;
        share.ExpiresAt = expiresOn is null ? null : DateTime.SpecifyKind(expiresOn.Value, DateTimeKind.Utc);

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException e) when (e.IsUniqueViolation())
        {
            return new SlugTaken();
        }

        // When the share ends may have moved, and open connections to it hold the old time.
        await _redisPubService.SendAuthorityChanged(AuthorityChange.PublicShare(publicShareId));

        return share;
    }

    /// <inheritdoc />
    public async Task<PublicShare?> SetPasswordAsync(Guid ownerId, Guid publicShareId, string? password, CancellationToken cancellationToken = default)
    {
        var share = await FindLiveAsync(ownerId, publicShareId, cancellationToken);
        if (share is null) return null;

        if (password is null)
        {
            // The stamp stays, so connections that got in with the old password are not closed.
            share.PasswordHash = null;
            await _db.SaveChangesAsync(cancellationToken);
            return share;
        }

        share.PasswordHash = HashingUtils.HashPassword(password);
        share.PasswordStamp = Guid.CreateVersion7();
        await _db.SaveChangesAsync(cancellationToken);

        await _redisPubService.SendAuthorityChanged(AuthorityChange.PublicShare(publicShareId));

        return share;
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(Guid publicShareId, User user, CancellationToken cancellationToken = default)
    {
        var deleted = await _db.PublicShares
            .Where(x => x.Id == publicShareId && (x.ExpiresAt == null || x.ExpiresAt > DateTime.UtcNow))
            .WhereIsUserOrPrivileged(x => x.Owner, user)
            .ExecuteDeleteAsync(cancellationToken);
        if (deleted <= 0) return false;

        await _redisPubService.SendAuthorityChanged(AuthorityChange.PublicShare(publicShareId));

        return true;
    }

    private Task<PublicShare?> FindLiveAsync(Guid ownerId, Guid publicShareId, CancellationToken cancellationToken) =>
        _db.PublicShares.FirstOrDefaultAsync(x => x.OwnerId == ownerId && x.Id == publicShareId && (x.ExpiresAt == null || x.ExpiresAt > DateTime.UtcNow), cancellationToken);
}
