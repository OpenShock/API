using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.Common.Hubs;

namespace OpenShock.API.IntegrationTests;

/// <summary>
/// Variant of <see cref="WebApplicationFactory"/> whose hub connections keep a check for long enough that a test
/// can rely on the next call not checking again.
/// </summary>
public sealed class SlowHubRevalidationWebApplicationFactory : WebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        builder.ConfigureTestServices(services =>
            services.Configure<HubRevalidationOptions>(options => options.Interval = TimeSpan.FromMinutes(5)));
    }
}
