using Microsoft.EntityFrameworkCore;
using OpenShock.Common.Constants;
using OpenShock.Common.OpenShockDb;
using OpenShock.Cron.Attributes;

namespace OpenShock.Cron.Jobs;

/// <summary>
/// Deletes pending signups that were not completed within <see cref="Duration.PendingSignupLifetime"/>.
/// They stop being accepted at that age anyway; this only clears them out, together with the password
/// hash or OAuth identity each one carries.
/// </summary>
[CronJob("30 * * * *")] // Every hour
public sealed class DeleteExpiredPendingSignupsJob
{
    private readonly OpenShockContext _db;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<DeleteExpiredPendingSignupsJob> _logger;

    /// <summary>
    /// DI constructor
    /// </summary>
    /// <param name="db"/>
    /// <param name="lifetime">Its stopping token cancels the job when the server shuts down.</param>
    /// <param name="logger"/>
    public DeleteExpiredPendingSignupsJob(OpenShockContext db, IHostApplicationLifetime lifetime, ILogger<DeleteExpiredPendingSignupsJob> logger)
    {
        _db = db;
        _lifetime = lifetime;
        _logger = logger;
    }

    public async Task<int> Execute()
    {
        var cancellationToken = _lifetime.ApplicationStopping;
        var createdBefore = DateTime.UtcNow - Duration.PendingSignupLifetime;

        var nDeleted = await _db.PendingSignups
            .Where(p => p.CreatedAt < createdBefore)
            .ExecuteDeleteAsync(cancellationToken);

        _logger.LogInformation("Deleted {DeletedCount} pending signups started before {CreatedBefore}", nDeleted, createdBefore);

        return nDeleted;
    }
}
