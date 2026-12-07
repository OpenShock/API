namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// The background service that runs <see cref="ConnectionAuthorityRegistry.Sweep"/> on a timer.
/// </summary>
public sealed class ConnectionAuthoritySweeper : BackgroundService
{
    private static readonly TimeSpan MaxPeriod = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MinPeriod = TimeSpan.FromMilliseconds(250);

    private readonly ConnectionAuthorityRegistry _registry;
    private readonly ILogger<ConnectionAuthoritySweeper> _logger;

    public ConnectionAuthoritySweeper(ConnectionAuthorityRegistry registry, ILogger<ConnectionAuthoritySweeper> logger)
    {
        _registry = registry;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Half of the shorter check interval, limited to the range MinPeriod to MaxPeriod. A due connection then waits
        // at most half an interval, and a very short interval does not make this loop spin.
        var period = TimeSpan.FromTicks(Math.Clamp(Math.Min(_registry.Interval.Ticks, _registry.LiveControlInterval.Ticks) / 2, MinPeriod.Ticks, MaxPeriod.Ticks));
        using var timer = new PeriodicTimer(period);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    _registry.Sweep(DateTime.UtcNow);
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Error while sweeping connections");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The service is shutting down.
        }
    }
}
