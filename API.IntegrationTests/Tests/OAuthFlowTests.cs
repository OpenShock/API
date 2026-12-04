using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.API.OAuth;
using OpenShock.Common.Constants;
using OpenShock.Common.OpenShockDb;
using static OpenShock.API.IntegrationTests.Helpers.PendingSignupHelper;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// The OAuth endpoints around a signup that is not completed yet: what a provider sign-in leaves behind
/// when the provider did not verify the address, and what the identity that started it can and cannot do.
/// </summary>
/// <remarks>
/// There is no provider to talk to in tests. What the provider round trip leaves behind is the flow cookie,
/// a ticket holding the provider's claims and the properties the flow was started with, so the tests mint
/// that cookie the way the callback would and drive the real endpoints from there.
/// </remarks>
public sealed class OAuthFlowTests
{
    private const string Provider = "discord";

    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    // --- handoff ---

    [Test]
    public async Task Handoff_IdentityNobodyKnows_GoesToTheSignupForm()
    {
        using var client = CreateClient();
        var response = await HandoffAsync(client, MintFlowCookie(NewExternalId()));

        await AssertSentBackToSignupAsync(response, pending: false);
        await Assert.That(SetsCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsFalse();
    }

    // Over HTTPS the flow cookie only counts under its __Host- name, which a browser accepts from this
    // host alone. Under the plain name it is what a sibling subdomain could have planted.
    [Test]
    public async Task Handoff_FlowCookieWithoutHostPrefix_IsIgnored()
    {
        var externalId = NewExternalId();
        var email = TestHelper.UniqueEmail("oauth-handoff-planted");
        await CreatePendingOAuthSignupAsync(email, "oauthhandoffplanted", externalId);
        var planted = MintFlowCookie(externalId).Replace(OAuthConstants.FlowSecureCookieName + "=", OAuthConstants.FlowCookieName + "=");

        using var client = CreateClient();
        var response = await HandoffAsync(client, planted);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Redirect);
        await Assert.That(response.Headers.Location!.ToString()).Contains("oauthFlowNotStarted");
        await Assert.That(SetsCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsFalse();
        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(0);
    }

    // The identity that started a signup, coming back: it holds the signup's credential, so this browser
    // holds the signup from now on. It is still not signed in, the address was never shown to be theirs.
    [Test]
    public async Task Handoff_IdentityWithAPendingSignup_HoldsTheSignup_MailsACode_AndIsNotSignedIn()
    {
        var externalId = NewExternalId();
        var email = TestHelper.UniqueEmail("oauth-handoff-pending");
        var pendingId = await CreatePendingOAuthSignupAsync(email, "oauthhandoffpending", externalId);

        using var client = CreateClient();
        var response = await HandoffAsync(client, MintFlowCookie(externalId));

        await AssertSentBackToSignupAsync(response, pending: true);
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNull();
        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(1);

        // The cookie it handed out completes the signup with the mailed code, and links the identity.
        var cookie = ReadSetCookie(response, AuthConstants.SignupBrowserSecureCookieName);
        var code = await MailCodeAsync(WebApplicationFactory, pendingId);
        await Assert.That((await PostActivateAsync(client, code, cookie)).StatusCode).IsEqualTo(HttpStatusCode.OK);

        var signIn = await HandoffAsync(client, MintFlowCookie(externalId));
        await Assert.That(signIn.StatusCode).IsEqualTo(HttpStatusCode.Redirect);
        await Assert.That(signIn.Headers.Location!.AbsolutePath).IsEqualTo("/home");
        await Assert.That(SetsCookie(signIn, AuthConstants.UserSessionCookieName)).IsTrue();
    }

    [Test]
    public async Task Handoff_AnotherIdentity_DoesNotGetToHoldSomeoneElsesSignup()
    {
        var email = TestHelper.UniqueEmail("oauth-handoff-otherid");
        await CreatePendingOAuthSignupAsync(email, "oauthhandoffotherid", NewExternalId());

        using var client = CreateClient();
        var response = await HandoffAsync(client, MintFlowCookie(NewExternalId(), email: email, emailVerified: false));

        await AssertSentBackToSignupAsync(response, pending: false);
        await Assert.That(SetsCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsFalse();
        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(0);
    }

    // --- signup-finalize ---

    [Test]
    public async Task SignupFinalize_EmailTheProviderDidNotVerify_StartsAPendingSignup_WithoutAnAccountOrSession()
    {
        var externalId = NewExternalId();
        var email = TestHelper.UniqueEmail("oauth-finalize-unverified");

        using var client = CreateClient();
        var response = await FinalizeAsync(client, MintFlowCookie(externalId, email: TestHelper.UniqueEmail("oauth-finalize-provider"), emailVerified: true), email, TestHelper.UniqueUsername("oauthfinunver"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(SetsCookie(response, AuthConstants.UserSessionCookieName)).IsFalse();
        await Assert.That(SetsCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsTrue();

        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNull();
        var pending = (await FindByEmailAsync(WebApplicationFactory, email)).Single();
        await Assert.That(pending.OAuthProviderKey).IsEqualTo(Provider);
        await Assert.That(pending.OAuthExternalId).IsEqualTo(externalId);
        await Assert.That(pending.PasswordHash).IsNull();
        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(1);

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        await Assert.That(body.RootElement.GetProperty("isVerified").GetBoolean()).IsFalse();
        await Assert.That(body.RootElement.GetProperty("accountId").GetGuid()).IsEqualTo(pending.Id);
    }

    [Test]
    public async Task SignupFinalize_EmailTheProviderVerified_CreatesTheAccount_AndSignsIn()
    {
        var externalId = NewExternalId();
        var email = TestHelper.UniqueEmail("oauth-finalize-verified");

        using var client = CreateClient();
        var response = await FinalizeAsync(client, MintFlowCookie(externalId, email: email, emailVerified: true), email, TestHelper.UniqueUsername("oauthfinver"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(SetsCookie(response, AuthConstants.UserSessionCookieName)).IsTrue();

        var user = await FindUserByEmailAsync(WebApplicationFactory, email);
        await Assert.That(user!.ActivatedAt).IsNotNull();
        await Assert.That(await FindByEmailAsync(WebApplicationFactory, email)).IsEmpty();
        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(0);
    }

    // Sign up with an inbox of your own, read the code, then start over on someone else's address: the
    // code that was mailed belongs to the first signup, which no longer exists.
    [Test]
    public async Task SignupFinalize_PendingSignup_NewEmail_ReplacesIt_AndTheOldCodeNoLongerWorks()
    {
        var externalId = NewExternalId();
        var oldEmail = TestHelper.UniqueEmail("oauth-finalize-move");
        var username = TestHelper.UniqueUsername("oauthfinmove");
        var oldPendingId = await CreatePendingOAuthSignupAsync(oldEmail, username, externalId, uniqueUsername: false);
        var oldCode = await MailCodeAsync(WebApplicationFactory, oldPendingId);
        var victimEmail = TestHelper.UniqueEmail("oauth-finalize-victim");

        using var client = CreateClient();
        var response = await FinalizeAsync(client, MintFlowCookie(externalId), victimEmail, username);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(SetsCookie(response, AuthConstants.UserSessionCookieName)).IsFalse();

        await Assert.That(await FindAsync(WebApplicationFactory, oldPendingId)).IsNull();
        var moved = (await FindByEmailAsync(WebApplicationFactory, victimEmail)).Single();
        await Assert.That(moved.Id).IsNotEqualTo(oldPendingId);
        // The new address has to be mailed a code of its own before anything is accepted.
        await Assert.That(moved.CodeSentAt).IsNull();

        // Neither the cookie of the old signup...
        var withOldCookie = await PostActivateAsync(client, oldCode, MintSignupBrowserCookie(WebApplicationFactory, oldPendingId));
        await Assert.That(withOldCookie.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);

        // ...nor the cookie of the new one makes the old code work.
        var withNewCookie = await PostActivateAsync(client, oldCode, ReadSetCookie(response, AuthConstants.SignupBrowserSecureCookieName));
        await Assert.That(withNewCookie.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);

        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, victimEmail)).IsNull();
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, oldEmail)).IsNull();
    }

    // Another identity cannot take the name a signup was just started with.
    [Test]
    public async Task SignupFinalize_UsernameOfAnotherPendingSignupStartedWithinTheHour_Returns409()
    {
        var username = TestHelper.UniqueUsername("oauthfinreserved");
        await CreatePendingOAuthSignupAsync(TestHelper.UniqueEmail("oauth-finalize-reserved"), username, NewExternalId(), uniqueUsername: false);
        var email = TestHelper.UniqueEmail("oauth-finalize-reserved-other");

        using var client = CreateClient();
        var response = await FinalizeAsync(client, MintFlowCookie(NewExternalId(), email: email, emailVerified: true), email, username);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNull();
    }

    [Test]
    public async Task SignupFinalize_PendingSignup_EmailTheProviderVerified_ReplacesItWithAnAccount()
    {
        var externalId = NewExternalId();
        var pendingId = await CreatePendingOAuthSignupAsync(TestHelper.UniqueEmail("oauth-finalize-replace"), "oauthfinreplace", externalId);
        var email = TestHelper.UniqueEmail("oauth-finalize-replace-verified");

        using var client = CreateClient();
        var response = await FinalizeAsync(client, MintFlowCookie(externalId, email: email, emailVerified: true), email, TestHelper.UniqueUsername("oauthfinrepl"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(SetsCookie(response, AuthConstants.UserSessionCookieName)).IsTrue();

        var user = await FindUserByEmailAsync(WebApplicationFactory, email);
        await Assert.That(user!.ActivatedAt).IsNotNull();
        await Assert.That(await FindAsync(WebApplicationFactory, pendingId)).IsNull();
    }

    [Test]
    public async Task SignupFinalize_PendingSignup_UsernameTaken_KeepsThePendingSignup()
    {
        var externalId = NewExternalId();
        var pendingId = await CreatePendingOAuthSignupAsync(TestHelper.UniqueEmail("oauth-finalize-keep"), "oauthfinkeep", externalId);
        var takenUsername = TestHelper.UniqueUsername("oauthfintaken");
        await TestHelper.CreateUserInDb(WebApplicationFactory, takenUsername, TestHelper.UniqueEmail("oauth-finalize-taken"), "TakenPassword123#");
        var email = TestHelper.UniqueEmail("oauth-finalize-keep-verified");

        using var client = CreateClient();
        var response = await FinalizeAsync(client, MintFlowCookie(externalId, email: email, emailVerified: true), email, takenUsername);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(await FindAsync(WebApplicationFactory, pendingId)).IsNotNull();

        // The flow is still open, so the signup can be retried with another username.
        var retry = await FinalizeAsync(client, MintFlowCookie(externalId, email: email, emailVerified: true), email, TestHelper.UniqueUsername("oauthfinretry"));
        await Assert.That(retry.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await FindAsync(WebApplicationFactory, pendingId)).IsNull();
    }

    [Test]
    public async Task SignupFinalize_IdentityOfAnAccount_Returns409()
    {
        var externalId = NewExternalId();
        var email = TestHelper.UniqueEmail("oauth-finalize-linked");
        using var client = CreateClient();
        var created = await FinalizeAsync(client, MintFlowCookie(externalId, email: email, emailVerified: true), email, TestHelper.UniqueUsername("oauthfinlinked"));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var response = await FinalizeAsync(client, MintFlowCookie(externalId), TestHelper.UniqueEmail("oauth-finalize-linked-new"), TestHelper.UniqueUsername("oauthfinlinked2"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
    }

    // An account from before accounts were created activated, left for an admin to look at. A session for
    // it would be deleted by the next request, so the sign-in says why instead of appearing to work.
    [Test]
    public async Task Handoff_IdentityOfAnAccountLeftUnactivated_IsNotSignedIn_AndIsToldWhy()
    {
        var externalId = NewExternalId();
        var userId = await TestHelper.CreateUserInDb(WebApplicationFactory, TestHelper.UniqueUsername("oauthunactivated"), TestHelper.UniqueEmail("oauth-unactivated"), Password, activated: false);
        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            db.UserOAuthConnections.Add(new UserOAuthConnection { UserId = userId, ProviderKey = Provider, ExternalId = externalId, DisplayName = "External" });
            await db.SaveChangesAsync();
        }

        using var client = CreateClient();
        var response = await HandoffAsync(client, MintFlowCookie(externalId));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Redirect);
        await Assert.That(response.Headers.Location!.ToString()).Contains("accountNotActivated");
        await Assert.That(SetsCookie(response, AuthConstants.UserSessionCookieName)).IsFalse();
    }

    // --- the reported takeover, end to end ---

    // Someone signs up through a provider, typing an address that is not theirs. Nothing they did may
    // end up on the account the owner of that address later creates.
    [Test]
    public async Task SignupSomeoneElseStartedOnMyAddress_NeverBecomesMyAccount_AndDoesNotKeepMeFromSigningUp()
    {
        var attackerExternalId = NewExternalId();
        var victimEmail = TestHelper.UniqueEmail("oauth-takeover-victim");

        // The attacker signs up through the provider, typing the victim's address.
        using var client = CreateClient();
        var attackerSignup = await FinalizeAsync(client, MintFlowCookie(attackerExternalId, email: TestHelper.UniqueEmail("oauth-takeover-attacker"), emailVerified: true), victimEmail, TestHelper.UniqueUsername("oauthtakeover"));
        await Assert.That(attackerSignup.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var attackerPending = (await FindByEmailAsync(WebApplicationFactory, victimEmail)).Single();

        // The victim gets that mail. The code in it does nothing in their browser...
        var attackerCode = await MailCodeAsync(WebApplicationFactory, attackerPending.Id);
        await Assert.That((await PostActivateAsync(client, attackerCode, cookie: null)).StatusCode).IsEqualTo(HttpStatusCode.BadRequest);

        // ...and the address is still free for them to sign up with, which they do, and complete.
        var victimSignup = await PostSignupAsync(client, victimEmail, TestHelper.UniqueUsername("oauthvictim"), "VictimPassword123#");
        await Assert.That(victimSignup.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var victimPending = (await FindByEmailAsync(WebApplicationFactory, victimEmail)).Single(p => p.Id != attackerPending.Id);
        var victimCode = await MailCodeAsync(WebApplicationFactory, victimPending.Id);
        var activated = await PostActivateAsync(client, victimCode, ReadSetCookie(victimSignup, AuthConstants.SignupBrowserSecureCookieName));
        await Assert.That(activated.StatusCode).IsEqualTo(HttpStatusCode.OK);

        // The account is the victim's signup, with no identity linked to it.
        var account = await FindUserByEmailAsync(WebApplicationFactory, victimEmail);
        await Assert.That(account!.Id).IsEqualTo(victimPending.Id);
        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            await Assert.That(await db.UserOAuthConnections.AsNoTracking().AnyAsync(c => c.UserId == account.Id)).IsFalse();
        }

        // The attacker's signup is gone: signing in with their identity reaches nothing...
        await Assert.That(await FindAsync(WebApplicationFactory, attackerPending.Id)).IsNull();
        var handoff = await HandoffAsync(client, MintFlowCookie(attackerExternalId));
        await AssertSentBackToSignupAsync(handoff, pending: false);

        // ...their code does nothing even in their own browser...
        var late = await PostActivateAsync(client, attackerCode, MintSignupBrowserCookie(WebApplicationFactory, attackerPending.Id));
        await Assert.That(late.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);

        // ...and the address cannot be signed up with again.
        var again = await FinalizeAsync(client, MintFlowCookie(attackerExternalId), victimEmail, TestHelper.UniqueUsername("oauthtakeover2"));
        await Assert.That(again.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
    }

    // --- helpers ---

    private HttpClient CreateClient() => WebApplicationFactory.CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false,
        HandleCookies = false
    });

    private static string NewExternalId() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// The flow cookie as the provider callback leaves it: the provider's claims, plus the properties the
    /// flow was started with.
    /// </summary>
    private string MintFlowCookie(string externalId, string? email = null, bool emailVerified = false, OAuthFlow flow = OAuthFlow.LoginOrCreate)
    {
        var options = WebApplicationFactory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(OAuthConstants.FlowScheme);

        List<Claim> claims =
        [
            new(ClaimTypes.NameIdentifier, externalId),
            new(ClaimTypes.Name, "external-" + externalId[..8])
        ];
        if (email is not null) claims.Add(new Claim(ClaimTypes.Email, email));
        if (emailVerified) claims.Add(new Claim(OAuthConstants.ClaimEmailVerified, "true"));

        var properties = new AuthenticationProperties
        {
            IssuedUtc = DateTimeOffset.UtcNow,
            ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(10)
        };
        properties.Items[".AuthScheme"] = Provider;
        OAuthUtil.SetOAuthFlow(properties, flow);

        var ticket = new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Provider)), properties, OAuthConstants.FlowScheme);

        return $"{options.Cookie.Name}={options.TicketDataFormat.Protect(ticket)}";
    }

    private static Task<HttpResponseMessage> HandoffAsync(HttpClient client, string flowCookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/1/oauth/{Provider}/handoff");
        request.Headers.Add("Cookie", flowCookie);
        return client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> FinalizeAsync(HttpClient client, string flowCookie, string email, string username)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/1/oauth/{Provider}/signup-finalize")
        {
            Content = TestHelper.JsonContent(new { email, username })
        };
        request.Headers.Add("Cookie", flowCookie);
        return client.SendAsync(request);
    }

    /// <summary>Not signed in, and sent to the signup form: there is no usable account for this identity.</summary>
    private static async Task AssertSentBackToSignupAsync(HttpResponseMessage response, bool pending)
    {
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Redirect);
        await Assert.That(response.Headers.Location!.AbsolutePath).IsEqualTo($"/oauth/{Provider}/create");
        await Assert.That(response.Headers.Location.Query).IsEqualTo(pending ? "?pending=1" : "");
        await Assert.That(SetsCookie(response, AuthConstants.UserSessionCookieName)).IsFalse();
    }

    /// <summary>A signup started through the provider with an address it did not verify, with no mail queued yet.</summary>
    private Task<Guid> CreatePendingOAuthSignupAsync(string email, string username, string externalId, bool uniqueUsername = true)
        => CreateInDbAsync(WebApplicationFactory, email, uniqueUsername ? TestHelper.UniqueUsername(username) : username, password: null, oauthProvider: Provider, oauthExternalId: externalId);

    private async Task<int> CountOutboxAsync(string email)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        return await db.EmailOutbox.AsNoTracking().CountAsync(m => m.Recipient == email);
    }
}
