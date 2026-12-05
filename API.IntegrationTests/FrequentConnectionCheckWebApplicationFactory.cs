namespace OpenShock.API.IntegrationTests;

/// <summary>
/// Variant of <see cref="WebApplicationFactory"/> whose host checks open connections every second, for the tests
/// of a change that was never announced: those would otherwise have to wait out the interval. It shares the
/// database and Redis with the other hosts, so only the connection under test has to be opened against it.
/// </summary>
public sealed class FrequentConnectionCheckWebApplicationFactory : WebApplicationFactory
{
    public override TimeSpan ConnectionCheckInterval => TimeSpan.FromSeconds(1);
}
