using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenShock.Common.Errors;
using OpenShock.Common.Validation;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Shares.Links;

public sealed partial class ShareLinksController
{
    /// <summary>
    /// Normalizes and validates a requested slug and makes sure no other live public share of the owner holds it.
    /// Expired public shares release their slug so it can be reused.
    /// </summary>
    private async Task<(string? Slug, OpenShockProblem? Problem)> PrepareSlug(string? requested, Guid? publicShareId, CancellationToken cancellationToken)
    {
        if (requested is null) return (null, null);

        var slug = requested.ToLowerInvariant();
        if (!SlugValidator.IsValid(slug)) return (null, PublicShareError.SlugInvalid);

        var now = DateTime.UtcNow;
        await _db.PublicShares
            .Where(x => x.OwnerId == CurrentUser.Id && x.Slug == slug && x.ExpiresAt != null && x.ExpiresAt <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Slug, (string?)null), cancellationToken);

        var taken = await _db.PublicShares.AnyAsync(x => x.OwnerId == CurrentUser.Id && x.Slug == slug && x.Id != publicShareId, cancellationToken);
        return taken ? (null, PublicShareError.SlugTaken) : (slug, null);
    }

    private static bool IsSlugConflict(DbUpdateException e) =>
        e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
}
