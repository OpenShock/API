using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.Common.Constants;
using OpenShock.IntegrationTests.Shared;
using static OpenShock.API.IntegrationTests.Helpers.PendingSignupHelper;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// The signup browser cookie only lets a browser enter the code when it comes back from the country the
/// signup was made in.
/// </summary>
public sealed class SignupBrowserCookieCountryTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    [Test]
    public async Task Activate_FromAnotherCountry_IgnoresTheCookie()
    {
        var (email, code, cookie) = await SignUpAndGetCodeAsync("countryother", "NO");

        var response = await PostActivateAsync(code, cookie, "DE");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNull();
        // Only ignored, not removed: it works again from where the signup was made.
        await Assert.That(DeletesCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsFalse();

        // The signup itself is untouched, and signing in with its password holds it from here as well: a
        // cookie handed out in this country works in this country.
        using var client = CreateClient("DE");
        var login = await PostLoginAsync(client, email, Password);
        var abroad = await PostActivateAsync(code, ReadSetCookie(login, AuthConstants.SignupBrowserSecureCookieName), "DE");
        await Assert.That(abroad.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task Activate_WhenTheCountryCannotBeResolved_StillAcceptsTheCookie()
    {
        var (email, code, cookie) = await SignUpAndGetCodeAsync("countryunknown", "NO");

        var response = await PostActivateAsync(code, cookie, countryCode: null);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNotNull();
    }

    [Test]
    public async Task Activate_CookieFromASignupOfUnknownCountry_IsAcceptedAnywhere()
    {
        var pendingId = await CreateInDbAsync(WebApplicationFactory, UniqueNames.Email("country-none"), UniqueNames.Username("countrynone"));
        var code = await MailCodeAsync(WebApplicationFactory, pendingId);

        var response = await PostActivateAsync(code, MintSignupBrowserCookie(WebApplicationFactory, pendingId), "DE");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    /// <summary>A client whose requests resolve to <paramref name="countryCode"/>, or to no country when null.</summary>
    private HttpClient CreateClient(string? countryCode) => HeaderIpEnrichmentService.Place(
        WebApplicationFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false
        }),
        countryCode);

    /// <summary>Signs up through the API, and stands in for the Cron job that mails the activation code.</summary>
    private async Task<(string Email, string Code, string Cookie)> SignUpAndGetCodeAsync(string prefix, string countryCode)
    {
        var email = UniqueNames.Email(prefix);

        using var client = CreateClient(countryCode);
        var response = await PostSignupAsync(client, email, UniqueNames.Username(prefix));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var cookie = ReadSetCookie(response, AuthConstants.SignupBrowserSecureCookieName);
        var pending = (await FindByEmailAsync(WebApplicationFactory, email)).Single();

        return (email, await MailCodeAsync(WebApplicationFactory, pending.Id), cookie);
    }

    private async Task<HttpResponseMessage> PostActivateAsync(string code, string cookie, string? countryCode)
    {
        using var client = CreateClient(countryCode);
        return await PendingSignupHelper.PostActivateAsync(client, code, cookie);
    }
}
