namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// Makes time a reason for connections to look at what they may do again, see
/// <see cref="ConnectionAuthorityRegistry.Sweep"/>.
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
        // Often enough that a due connection is not left waiting for long, without spinning on a short interval.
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
            // Shutting down.
        }
    }
}
