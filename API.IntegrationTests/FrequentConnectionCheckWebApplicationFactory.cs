namespace OpenShock.API.IntegrationTests;

/// <summary>
/// A <see cref="WebApplicationFactory"/> whose host runs the periodic connection check every second. Used by tests
/// of a change that was never announced, which would otherwise wait for the full interval. It shares the
/// database and Redis with the other hosts, so a test only needs to open the connection under test against it.
/// </summary>
public sealed class FrequentConnectionCheckWebApplicationFactory : WebApplicationFactory
{
    public override TimeSpan ConnectionCheckInterval => TimeSpan.FromSeconds(1);
}
