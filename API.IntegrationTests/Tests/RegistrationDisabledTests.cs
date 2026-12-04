using System.Net;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.IntegrationTests.Shared;
using static OpenShock.API.IntegrationTests.Helpers.PendingSignupHelper;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// Verifies that both account-creation endpoints, the signup form and the OAuth signup finalize, refuse with
/// 403 <c>Signup.RegistrationDisabled</c> when registration is disabled.
/// </summary>
public sealed class RegistrationDisabledTests
{
    [ClassDataSource<RegistrationDisabledWebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required RegistrationDisabledWebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task V2Signup_RegistrationDisabled_Returns403WithProblemType()
    {
        var email = UniqueNames.Email("disabled-v2");
        using var client = WebApplicationFactory.CreateClient();

        // Refused before Turnstile is even looked at.
        var response = await client.PostAsync("/2/account/signup", TestHelper.JsonContent(new
        {
            username = UniqueNames.Username("disabledv2"),
            password = Password,
            email,
            turnstileResponse = "invalid-token"
        }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);

        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        await Assert.That(problem).IsNotNull();
        await Assert.That(problem!.Type).IsEqualTo("Signup.RegistrationDisabled");
        await Assert.That(await FindByEmailAsync(WebApplicationFactory, email)).IsEmpty();
    }

    // A provider-verified address would otherwise create the account and sign in on the spot.
    [Test]
    public async Task OAuthSignupFinalize_RegistrationDisabled_Returns403WithProblemType_AndCreatesNoAccount()
    {
        const string provider = "discord";
        var email = UniqueNames.Email("disabled-oauth");
        var flowCookie = OAuthFlowCookieHelper.Mint(WebApplicationFactory, provider, Guid.NewGuid().ToString("N"), email, emailVerified: true);

        using var client = WebApplicationFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/1/oauth/{provider}/signup-finalize")
        {
            Content = TestHelper.JsonContent(new { email, username = UniqueNames.Username("disabledoauth") })
        };
        request.Headers.Add("Cookie", flowCookie);
        var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        await Assert.That(problem!.Type).IsEqualTo("Signup.RegistrationDisabled");
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNull();
        await Assert.That(await FindByEmailAsync(WebApplicationFactory, email)).IsEmpty();
    }
}
