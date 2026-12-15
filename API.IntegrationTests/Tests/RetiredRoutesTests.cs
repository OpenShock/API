using System.Net;
using OpenShock.API.IntegrationTests.Helpers;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// Routes old clients may still call answer 410 Gone, so they are told the route moved instead of a bare 404.
/// </summary>
public sealed class RetiredRoutesTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    [Arguments("POST", "/1/account/signup")]
    [Arguments("POST", "/1/account/login")]
    [Arguments("POST", "/1/account/reset")]
    [Arguments("POST", "/2/account/reset-password")]
    [Arguments("POST", "/1/account/recover/0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b/somesecret")]
    [Arguments("HEAD", "/1/account/recover/0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b/somesecret")]
    [Arguments("GET", "/1/account/password-reset/0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b/somesecret")]
    [Arguments("POST", "/1/account/password-reset/0190a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b/somesecret/complete")]
    public async Task RetiredRoute_Returns410Gone(string method, string path)
    {
        using var client = WebApplicationFactory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST") request.Content = TestHelper.JsonContent(new { });

        var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Gone);
    }
}
