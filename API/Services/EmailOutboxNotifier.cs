using OpenShock.Common.Services.RedisPubSub;

namespace OpenShock.API.Services;

public static class EmailOutboxNotifier
{
    /// <summary>
    /// Best-effort nudge to the email outbox delivery job that a message was enqueued. Deliberately
    /// swallows failures: the outbox row is already committed, so a dropped notification only delays
    /// delivery to the next scheduled delivery sweep, and a transient Redis hiccup must not fail a request
    /// whose work already succeeded.
    /// </summary>
    public static async Task NotifyEmailOutboxAsync(this IRedisPubService redisPubService, ILogger logger)
    {
        try
        {
            await redisPubService.SendEmailOutboxPending();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to notify the email outbox delivery job; delivery will fall back to the scheduled sweep");
        }
    }
}
