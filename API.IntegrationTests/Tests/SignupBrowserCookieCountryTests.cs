using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.Constants;
using static OpenShock.API.IntegrationTests.Helpers.PendingSignupHelper;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// The signup browser cookie only lets a browser enter the code when it comes back from the country the
/// signup was made in.
/// </summary>
// One at a time: every test moves the single fake location all requests of this host resolve to. The key is
// the one the LCG assignment suites use, because they share this host and read the same fake location.
[NotInParallel("gateway_assignment")]
public sealed class SignupBrowserCookieCountryTests
{
    [ClassDataSource<GeoLocatedWebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required GeoLocatedWebApplicationFactory WebApplicationFactory { get; init; }

    [After(Test)]
    public void ResetCountry() => WebApplicationFactory.ClientCountryCode = null;

    [Test]
    public async Task Activate_FromTheCountryOfTheSignup_CreatesTheAccount()
    {
        WebApplicationFactory.ClientCountryCode = "NO";
        var (email, code, cookie) = await SignUpAndGetCodeAsync("countrysame");

        var response = await PostActivateAsync(code, cookie);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNotNull();
    }

    [Test]
    public async Task Activate_FromAnotherCountry_IgnoresTheCookie()
    {
        WebApplicationFactory.ClientCountryCode = "NO";
        var (email, code, cookie) = await SignUpAndGetCodeAsync("countryother");

        WebApplicationFactory.ClientCountryCode = "DE";
        var response = await PostActivateAsync(code, cookie);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNull();
        // Only ignored, not removed: it works again from where the signup was made.
        await Assert.That(DeletesCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsFalse();

        // The signup itself is untouched, and signing in with its password holds it from here as well.
        WebApplicationFactory.ClientCountryCode = "DE";
        using var client = CreateClient();
        var login = await PostLoginAsync(client, email, Password);
        var abroad = await PostActivateAsync(code, ReadSetCookie(login, AuthConstants.SignupBrowserSecureCookieName));
        await Assert.That(abroad.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task Activate_WhenTheCountryCannotBeResolved_StillAcceptsTheCookie()
    {
        WebApplicationFactory.ClientCountryCode = "NO";
        var (email, code, cookie) = await SignUpAndGetCodeAsync("countryunknown");

        WebApplicationFactory.ClientCountryCode = null;
        var response = await PostActivateAsync(code, cookie);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNotNull();
    }

    [Test]
    public async Task Activate_CookieFromASignupOfUnknownCountry_IsAcceptedAnywhere()
    {
        var pendingId = await CreateInDbAsync(WebApplicationFactory, TestHelper.UniqueEmail("country-none"), TestHelper.UniqueUsername("countrynone"));
        var code = await MailCodeAsync(WebApplicationFactory, pendingId);

        WebApplicationFactory.ClientCountryCode = "DE";
        var response = await PostActivateAsync(code, MintSignupBrowserCookie(WebApplicationFactory, pendingId));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    private HttpClient CreateClient() => WebApplicationFactory.CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false,
        HandleCookies = false
    });

    /// <summary>Signs up through the API, and stands in for the Cron job that mails the activation code.</summary>
    private async Task<(string Email, string Code, string Cookie)> SignUpAndGetCodeAsync(string prefix)
    {
        var email = TestHelper.UniqueEmail(prefix);

        using var client = CreateClient();
        var response = await PostSignupAsync(client, email, TestHelper.UniqueUsername(prefix));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var cookie = ReadSetCookie(response, AuthConstants.SignupBrowserSecureCookieName);
        var pending = (await FindByEmailAsync(WebApplicationFactory, email)).Single();

        return (email, await MailCodeAsync(WebApplicationFactory, pending.Id), cookie);
    }

    private async Task<HttpResponseMessage> PostActivateAsync(string code, string cookie)
    {
        using var client = CreateClient();
        return await PendingSignupHelper.PostActivateAsync(client, code, cookie);
    }
}
