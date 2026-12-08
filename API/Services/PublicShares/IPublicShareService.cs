using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Results;

namespace OpenShock.API.Services.PublicShares;

/// <summary>
/// Edits and deletes public shares. A write that can end open connections to the share (edit, delete, setting or
/// changing the password) announces the change, so those connections are checked again.
/// </summary>
public interface IPublicShareService
{
    /// <summary>
    /// Normalizes and validates a requested slug and makes sure no other live public share of the owner holds it.
    /// Expired public shares release their slug so it can be reused.
    /// </summary>
    /// <param name="ownerId">The owner the slug has to be unique for.</param>
    /// <param name="requested">The slug as it was asked for, null for none.</param>
    /// <param name="publicShareId">The public share the slug is for, which may already hold it. Null for a new one.</param>
    /// <param name="cancellationToken"></param>
    /// <returns>The slug to store, or why the requested one cannot be used.</returns>
    Task<Union3<PreparedSlug, SlugInvalid, SlugTaken>> PrepareSlugAsync(Guid ownerId, string? requested, Guid? publicShareId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Change the name, slug and expiry of a public share of <paramref name="ownerId"/> that has not expired.
    /// </summary>
    /// <returns>The updated public share, or why it was not updated.</returns>
    Task<Union4<PublicShare, NotFound, SlugInvalid, SlugTaken>> EditAsync(Guid ownerId, Guid publicShareId, string name, string? requestedSlug, DateTime? expiresOn, CancellationToken cancellationToken = default);

    /// <summary>
    /// Set, change or remove the password of a public share of <paramref name="ownerId"/> that has not expired.
    /// Setting or changing it closes the connections that got in before; removing it does not.
    /// </summary>
    /// <returns>The updated public share, or null when there is none.</returns>
    Task<PublicShare?> SetPasswordAsync(Guid ownerId, Guid publicShareId, string? password, CancellationToken cancellationToken = default);

    /// <summary>
    /// Delete a public share that has not expired, if <paramref name="user"/> owns it or is privileged.
    /// </summary>
    /// <returns>False when there was none to delete.</returns>
    Task<bool> DeleteAsync(Guid publicShareId, User user, CancellationToken cancellationToken = default);
}

/// <summary>A slug that passed <see cref="IPublicShareService.PrepareSlugAsync"/>.</summary>
/// <param name="Value">The normalized slug to store. Null when none was requested.</param>
public sealed record PreparedSlug(string? Value);

/// <summary>The requested slug is not a valid slug.</summary>
public sealed class SlugInvalid;

/// <summary>Another live public share of the same owner already has the requested slug.</summary>
public sealed class SlugTaken;
