using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.API.IntegrationTests.Helpers;
using OpenShock.API.Services.Signup;
using OpenShock.Common.Constants;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Utils;
using static OpenShock.API.IntegrationTests.Helpers.PendingSignupHelper;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// Signing up creates no account. It records a pending signup and mails a code, and the account only comes
/// to exist when that code is entered in a browser that holds the signup. These tests cover that: what a
/// signup leaves behind, who can complete it, and what the code and the cookie are each worth alone.
/// </summary>
/// <remarks>
/// The code is minted by the Cron delivery job when it sends the mail (covered in Cron.IntegrationTests),
/// so the tests stand in for it with <see cref="PendingSignupHelper.MailCodeAsync"/>.
/// </remarks>
public sealed class SignupActivationTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    // --- Signing up ---

    [Test]
    public async Task Signup_CreatesNoAccount_AndEnqueuesTheActivationCode()
    {
        var email = TestHelper.UniqueEmail("signup-pending");
        var username = TestHelper.UniqueUsername("signuppending");
        using var client = CreateClient();

        var response = await PostSignupAsync(client, email, username);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNull();

        var pending = (await FindByEmailAsync(WebApplicationFactory, email)).Single();
        await Assert.That(pending.Username).IsEqualTo(username);
        await Assert.That(pending.PasswordHash).IsNotNull();
        // No code is accepted until the delivery job has mailed one.
        await Assert.That(pending.CodeSentAt).IsNull();

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var row = await db.EmailOutbox.AsNoTracking().SingleAsync(m => m.Recipient == email);
        await Assert.That(row.Type).IsEqualTo(EmailType.AccountActivation);
        await Assert.That(row.Status).IsEqualTo(EmailStatus.Pending);
        await Assert.That(row.CoalesceKey).IsEqualTo(EmailOutboxCoalesceKeys.AccountActivation(pending.Id));
        await Assert.That(row.Payload[EmailOutboxPayloadKeys.PendingSignupId]).IsEqualTo(pending.Id.ToString());
    }

    [Test]
    public async Task Signup_SetsTheSignupBrowserCookie_BoundToTheApiHost()
    {
        using var client = CreateClient();
        var response = await PostSignupAsync(client, TestHelper.UniqueEmail("signup-browsercookie"), TestHelper.UniqueUsername("signupbrowsercookie"));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        // __Host- prefix, no Domain, HttpOnly: a sibling subdomain cannot plant one in someone else's browser.
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(AuthConstants.SignupBrowserSecureCookieName + "="));
        await Assert.That(cookie.Contains("httponly", StringComparison.OrdinalIgnoreCase)).IsTrue();
        await Assert.That(cookie.Contains("secure", StringComparison.OrdinalIgnoreCase)).IsTrue();
        await Assert.That(cookie.Contains("path=/", StringComparison.OrdinalIgnoreCase)).IsTrue();
        await Assert.That(cookie.Contains("domain=", StringComparison.OrdinalIgnoreCase)).IsFalse();
    }

    // A pending signup does not reserve its address: someone who signs up with an address that is not
    // theirs does not keep its owner (or anyone else) from signing up with it.
    [Test]
    public async Task Signup_AddressOfAPendingSignup_IsAccepted()
    {
        var email = TestHelper.UniqueEmail("signup-twice");
        using var client = CreateClient();

        await Assert.That((await PostSignupAsync(client, email, TestHelper.UniqueUsername("signuptwicea"))).StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await PostSignupAsync(client, email, TestHelper.UniqueUsername("signuptwiceb"), "AnotherPassword123#")).StatusCode).IsEqualTo(HttpStatusCode.OK);

        await Assert.That((await FindByEmailAsync(WebApplicationFactory, email)).Count).IsEqualTo(2);
    }

    // The username is different: whoever is entering their code keeps the name while they do.
    [Test]
    public async Task Signup_UsernameOfAPendingSignupStartedWithinTheHour_Returns409()
    {
        var username = TestHelper.UniqueUsername("signupreserved");
        var email = TestHelper.UniqueEmail("signup-reserved-second");
        using var client = CreateClient();

        await Assert.That((await PostSignupAsync(client, TestHelper.UniqueEmail("signup-reserved-first"), username)).StatusCode).IsEqualTo(HttpStatusCode.OK);

        var response = await PostSignupAsync(client, email, username);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(await FindByEmailAsync(WebApplicationFactory, email)).IsEmpty();
        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(0);
    }

    [Test]
    public async Task CheckUsername_UsernameOfAPendingSignupStartedWithinTheHour_IsTaken()
    {
        var username = TestHelper.UniqueUsername("checkreserved");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, TestHelper.UniqueEmail("check-reserved"), username);

        using var client = CreateClient();
        await Assert.That(await CheckUsernameAsync(client, username)).IsEqualTo("Taken");

        await BackdateSignupAsync(pendingId, Duration.PendingSignupUsernameReservation + TimeSpan.FromMinutes(1));
        await Assert.That(await CheckUsernameAsync(client, username)).IsEqualTo("Available");
    }

    // After the hour the name is open again, though the older signup can still be completed: the first of
    // them to enter its code gets the name, and the other is told it is taken.
    [Test]
    public async Task Signup_UsernameOfAPendingSignupOlderThanTheHour_IsAccepted_AndTheFirstToActivateGetsIt()
    {
        var username = TestHelper.UniqueUsername("signupreleased");
        var olderEmail = TestHelper.UniqueEmail("signup-released-older");
        var newerEmail = TestHelper.UniqueEmail("signup-released-newer");
        var older = await CreateInDbAsync(WebApplicationFactory, olderEmail, username);
        await BackdateSignupAsync(older, Duration.PendingSignupUsernameReservation + TimeSpan.FromMinutes(1));

        using var client = CreateClient();
        var signup = await PostSignupAsync(client, newerEmail, username);
        await Assert.That(signup.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var newer = (await FindByEmailAsync(WebApplicationFactory, newerEmail)).Single();

        var newerCode = await MailCodeAsync(WebApplicationFactory, newer.Id);
        var first = await PostActivateAsync(client, newerCode, ReadSetCookie(signup, AuthConstants.SignupBrowserSecureCookieName));
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await FindUserByEmailAsync(WebApplicationFactory, newerEmail))!.Name).IsEqualTo(username);

        var olderCode = await MailCodeAsync(WebApplicationFactory, older);
        var second = await PostActivateAsync(client, olderCode, MintSignupBrowserCookie(WebApplicationFactory, older));
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, olderEmail)).IsNull();
    }

    // An account changing its name is kept off a reserved name like a signup is.
    [Test]
    public async Task ChangeUsername_ToTheUsernameOfAPendingSignupStartedWithinTheHour_Returns409()
    {
        var username = TestHelper.UniqueUsername("renamereserved");
        await CreateInDbAsync(WebApplicationFactory, TestHelper.UniqueEmail("rename-reserved"), username);
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, TestHelper.UniqueUsername("renamereserveduser"), TestHelper.UniqueEmail("rename-reserved-user"), Password);

        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        var response = await client.PostAsync("/1/account/username", TestHelper.JsonContent(new { username }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
    }

    [Test]
    public async Task Signup_EmailOfAnAccount_Returns409()
    {
        var email = TestHelper.UniqueEmail("signup-taken-email");
        await TestHelper.CreateUserInDb(WebApplicationFactory, TestHelper.UniqueUsername("signuptakenemail"), email, Password);

        using var client = CreateClient();
        var response = await PostSignupAsync(client, email, TestHelper.UniqueUsername("signuptakenemail"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(await FindByEmailAsync(WebApplicationFactory, email)).IsEmpty();
        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(0);
    }

    [Test]
    public async Task Signup_UsernameOfAnAccount_Returns409()
    {
        var username = TestHelper.UniqueUsername("signuptakenname");
        await TestHelper.CreateUserInDb(WebApplicationFactory, username, TestHelper.UniqueEmail("signup-taken-name"), Password);
        var email = TestHelper.UniqueEmail("signup-taken-name-new");

        using var client = CreateClient();
        var response = await PostSignupAsync(client, email, username);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(0);
    }

    // An address is only mailed so often, however many signups it takes: each signup would otherwise start
    // its own count, and signing up again and again would flood somebody's inbox. Answered differently from
    // a taken address, which this one is not: its owner is told to wait, not that someone has their email.
    [Test]
    public async Task Signup_AddressAlreadySentTheDailyCapOfActivationEmails_Returns429_AndMailsNothing()
    {
        var email = TestHelper.UniqueEmail("signup-address-cap");

        using var client = CreateClient();
        for (var i = 0; i < 5; i++)
        {
            var response = await PostSignupAsync(client, email, TestHelper.UniqueUsername("signupaddresscap"));
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }

        var sixth = await PostSignupAsync(client, email, TestHelper.UniqueUsername("signupaddresscap"));
        await Assert.That(sixth.StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);
        await Assert.That(await sixth.Content.ReadAsStringAsync()).Contains("Account.Activation.ResendTooMany");
        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(5);
        await Assert.That((await FindByEmailAsync(WebApplicationFactory, email)).Count).IsEqualTo(5);
    }

    // The count behind the cap is only good while nobody else queues mail for the address, so counting and
    // queueing hold a lock on the address. A request that meets the lock is turned away, not left to queue
    // on a count that is about to be out of date.
    [Test]
    public async Task Signup_WhileAnotherRequestQueuesActivationMailForTheAddress_Returns429_AndMailsNothing()
    {
        var email = TestHelper.UniqueEmail("signup-address-lock");

        using var client = CreateClient();

        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            // Stands in for a request that has counted the address's mail and not yet committed its own.
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            await Assert.That(await db.Database.TryLockForTransactionAsync(SignupService.ActivationEmailLockName(email))).IsTrue();

            var blocked = await PostSignupAsync(client, email, TestHelper.UniqueUsername("signupaddresslock"));
            await Assert.That(blocked.StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);
            await Assert.That(await CountOutboxAsync(email)).IsEqualTo(0);
        }

        var afterwards = await PostSignupAsync(client, email, TestHelper.UniqueUsername("signupaddresslock"));
        await Assert.That(afterwards.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(1);
    }

    // --- Completing a signup: the mailed code, entered in a browser that holds the signup ---

    [Test]
    public async Task Activate_CodeFromTheMail_InTheSignupBrowser_CreatesTheAccount()
    {
        var email = TestHelper.UniqueEmail("activate-ok");
        var username = TestHelper.UniqueUsername("activateok");
        using var client = CreateClient();

        var signup = await PostSignupAsync(client, email, username);
        var cookie = ReadSetCookie(signup, AuthConstants.SignupBrowserSecureCookieName);
        var pending = (await FindByEmailAsync(WebApplicationFactory, email)).Single();
        var code = await MailCodeAsync(WebApplicationFactory, pending.Id);

        var response = await PostActivateAsync(client, code, cookie);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        // The cookie has done its job.
        await Assert.That(DeletesCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsTrue();

        var user = await FindUserByEmailAsync(WebApplicationFactory, email);
        await Assert.That(user).IsNotNull();
        await Assert.That(user!.Id).IsEqualTo(pending.Id);
        await Assert.That(user.Name).IsEqualTo(username);
        await Assert.That(user.ActivatedAt).IsNotNull();
        await Assert.That(await FindAsync(WebApplicationFactory, pending.Id)).IsNull();

        // The account has the password it was signed up with.
        var login = await PostLoginAsync(client, email, Password);
        await Assert.That(login.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    // The mail goes to whoever owns the address, who may not be the one who signed up and chose the
    // password. The code alone is worth nothing to them, and nothing in the mail can be clicked.
    [Test]
    public async Task Activate_CodeWithoutTheSignupCookie_Returns400_AndCreatesNoAccount()
    {
        var email = TestHelper.UniqueEmail("activate-nocookie");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("activatenocookie"));
        var code = await MailCodeAsync(WebApplicationFactory, pendingId);

        using var client = CreateClient();
        var response = await PostActivateAsync(client, code, cookie: null);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Account.Activation.NotFound");
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNull();
        await Assert.That(await FindAsync(WebApplicationFactory, pendingId)).IsNotNull();
    }

    // Two signups for one address, by two people. Each browser can only complete its own signup, and only
    // with the code of that signup: the owner of the inbox cannot be made to complete the other one, and
    // the other one cannot use a code its owner reads off their own mail.
    [Test]
    public async Task Activate_CodeOfAnotherSignupForTheSameAddress_Returns400()
    {
        var email = TestHelper.UniqueEmail("activate-othersignup");
        var theirs = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("activateothers"), "TheirPassword123#");
        var mine = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("activatemine"));
        await MailCodeAsync(WebApplicationFactory, theirs);
        var myCode = await MailCodeAsync(WebApplicationFactory, mine);

        using var client = CreateClient();
        var response = await PostActivateAsync(client, myCode, MintSignupBrowserCookie(WebApplicationFactory, theirs));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Account.Activation.CodeInvalid");
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNull();
    }

    [Test]
    public async Task Activate_SignupBrowserCookieWithoutHostPrefix_Returns400()
    {
        // The unprefixed name is the one a sibling subdomain could set.
        var email = TestHelper.UniqueEmail("activate-noprefix");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("activatenoprefix"));
        var code = await MailCodeAsync(WebApplicationFactory, pendingId);
        var value = MintSignupBrowserCookie(WebApplicationFactory, pendingId)[(AuthConstants.SignupBrowserSecureCookieName.Length + 1)..];

        using var client = CreateClient();
        var response = await PostActivateAsync(client, code, $"{AuthConstants.SignupBrowserCookieName}={value}");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNull();
    }

    [Test]
    public async Task Activate_WrongCode_Returns400_WithTheAttemptsLeft()
    {
        var email = TestHelper.UniqueEmail("activate-wrong");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("activatewrong"));
        var code = await MailCodeAsync(WebApplicationFactory, pendingId, "RGHT-0001");
        var cookie = MintSignupBrowserCookie(WebApplicationFactory, pendingId);

        using var client = CreateClient();
        var response = await PostActivateAsync(client, "WRNG-0001", cookie);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        await Assert.That(problem.RootElement.GetProperty("type").GetString()).IsEqualTo("Account.Activation.CodeInvalid");
        await Assert.That(problem.RootElement.GetProperty("attemptsRemaining").GetInt32()).IsEqualTo(SignupConstants.CodeMaxAttempts - 1);

        // A wrong guess does not cost the signup: the right code still works.
        await Assert.That((await PostActivateAsync(client, code, cookie)).StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    // A short code is only safe while it cannot be guessed at freely.
    [Test]
    public async Task Activate_AfterTooManyWrongCodes_EvenTheRightOneIsRefused_UntilANewOneIsMailed()
    {
        var email = TestHelper.UniqueEmail("activate-attempts");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("activateattempts"));
        var code = await MailCodeAsync(WebApplicationFactory, pendingId, "RGHT-0001");
        var cookie = MintSignupBrowserCookie(WebApplicationFactory, pendingId);

        using var client = CreateClient();
        for (var i = 0; i < SignupConstants.CodeMaxAttempts; i++)
        {
            var wrong = await PostActivateAsync(client, "WRNG-0001", cookie);
            await Assert.That(await wrong.Content.ReadAsStringAsync()).Contains("Account.Activation.CodeInvalid");
        }

        var response = await PostActivateAsync(client, code, cookie);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Account.Activation.CodeExpired");
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNull();

        // A newly mailed code starts over.
        var newCode = await MailCodeAsync(WebApplicationFactory, pendingId);
        await Assert.That((await PostActivateAsync(client, newCode, cookie)).StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task Activate_CodeOlderThanItsLifetime_Returns400()
    {
        var email = TestHelper.UniqueEmail("activate-oldcode");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("activateoldcode"));
        var code = await MailCodeAsync(WebApplicationFactory, pendingId);
        await BackdateCodeAsync(pendingId, Duration.ActivationCodeLifetime + TimeSpan.FromMinutes(1));

        using var client = CreateClient();
        var response = await PostActivateAsync(client, code, MintSignupBrowserCookie(WebApplicationFactory, pendingId));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Account.Activation.CodeExpired");
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNull();
    }

    [Test]
    public async Task Activate_BeforeAnyCodeWasMailed_Returns400()
    {
        // The row is created with a throwaway hash; nothing may match it.
        var email = TestHelper.UniqueEmail("activate-nocode");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("activatenocode"));

        using var client = CreateClient();
        var response = await PostActivateAsync(client, "AAAA-0000", MintSignupBrowserCookie(WebApplicationFactory, pendingId));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Account.Activation.CodeExpired");
    }

    [Test]
    public async Task Activate_SignupOlderThanItsLifetime_Returns400_AndRemovesTheCookies()
    {
        var email = TestHelper.UniqueEmail("activate-oldsignup");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("activateoldsignup"));
        var code = await MailCodeAsync(WebApplicationFactory, pendingId);
        await BackdateSignupAsync(pendingId, Duration.PendingSignupLifetime + TimeSpan.FromMinutes(1));

        using var client = CreateClient();
        var response = await PostActivateAsync(client, code, MintSignupBrowserCookie(WebApplicationFactory, pendingId));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Account.Activation.NotFound");
        await Assert.That(DeletesCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsTrue();
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNull();
    }

    // The code is read off a mail and typed in, often on another device: neither the case it is typed in
    // nor a left out dash should make it wrong.
    [Test]
    [Arguments(true, true)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task Activate_CodeTypedInLowercaseOrWithoutTheDash_IsAccepted(bool lowercase, bool withoutDash)
    {
        var email = TestHelper.UniqueEmail("activate-typed");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("activatetyped"));
        var code = await MailCodeAsync(WebApplicationFactory, pendingId);

        var typed = code;
        if (lowercase) typed = typed.ToLowerInvariant();
        if (withoutDash) typed = typed.Replace("-", "");

        using var client = CreateClient();
        var response = await PostActivateAsync(client, typed, MintSignupBrowserCookie(WebApplicationFactory, pendingId));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNotNull();
    }

    [Test]
    [Arguments("12")]
    [Arguments("ABCD_1234")]
    [Arguments("ABC-D1234")]
    [Arguments("ABCD-12345")]
    [Arguments("ABCD-12!4")]
    public async Task Activate_NotACode_Returns400_WithoutCountingAsAGuess(string notACode)
    {
        var pendingId = await CreateInDbAsync(WebApplicationFactory, TestHelper.UniqueEmail("activate-notacode"), TestHelper.UniqueUsername("activatenotacode"));
        await MailCodeAsync(WebApplicationFactory, pendingId);

        using var client = CreateClient();
        var response = await PostActivateAsync(client, notACode, MintSignupBrowserCookie(WebApplicationFactory, pendingId));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await FindAsync(WebApplicationFactory, pendingId))!.FailedAttempts).IsEqualTo(0);
    }

    [Test]
    public async Task MailedCode_IsTwoGroupsOfFourUppercaseLettersOrDigits()
    {
        for (var i = 0; i < 50; i++)
        {
            await Assert.That(SignupCode.Generate()).Matches("^[A-Z0-9]{4}-[A-Z0-9]{4}$");
        }
    }

    // Whoever enters their code first gets the address. The others can no longer be completed.
    [Test]
    public async Task Activate_TwoSignupsForOneAddress_TheFirstToEnterItsCodeGetsIt()
    {
        var email = TestHelper.UniqueEmail("activate-race");
        var first = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("activateracea"), "FirstPassword123#");
        var second = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("activateraceb"), "SecondPassword123#");
        await MailCodeAsync(WebApplicationFactory, first);
        var secondCode = await MailCodeAsync(WebApplicationFactory, second);

        using var client = CreateClient();
        var response = await PostActivateAsync(client, secondCode, MintSignupBrowserCookie(WebApplicationFactory, second));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var user = await FindUserByEmailAsync(WebApplicationFactory, email);
        await Assert.That(user!.Id).IsEqualTo(second);

        // The other signup is gone, and with it the password its creator chose for this address.
        await Assert.That(await FindAsync(WebApplicationFactory, first)).IsNull();
        await Assert.That((await PostLoginAsync(client, email, "FirstPassword123#")).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That((await PostLoginAsync(client, email, "SecondPassword123#")).StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    // Nothing about such a signup can be completed any more, so it does not linger: it is deleted and the
    // browser stops holding it, instead of being shown a code form that can only ever answer 409.
    [Test]
    public async Task Activate_AddressTakenByAnAccountWhileTheSignupWasPending_Returns409_AndDeletesTheSignup()
    {
        var email = TestHelper.UniqueEmail("activate-taken");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("activatetaken"));
        var code = await MailCodeAsync(WebApplicationFactory, pendingId);
        var existingUserId = await TestHelper.CreateUserInDb(WebApplicationFactory, TestHelper.UniqueUsername("activatetakenby"), email, "TheirPassword123#");

        using var client = CreateClient();
        var response = await PostActivateAsync(client, code, MintSignupBrowserCookie(WebApplicationFactory, pendingId));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That((await FindUserByEmailAsync(WebApplicationFactory, email))!.Id).IsEqualTo(existingUserId);
        await Assert.That(await FindAsync(WebApplicationFactory, pendingId)).IsNull();
        await Assert.That(DeletesCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsTrue();
    }

    [Test]
    public async Task Activate_UsernameTakenByAnAccountWhileTheSignupWasPending_Returns409_AndDeletesTheSignup()
    {
        var email = TestHelper.UniqueEmail("activate-nametaken");
        var username = TestHelper.UniqueUsername("activatenametaken");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, username);
        var code = await MailCodeAsync(WebApplicationFactory, pendingId);
        await TestHelper.CreateUserInDb(WebApplicationFactory, username, TestHelper.UniqueEmail("activate-nametaken-by"), "TheirPassword123#");

        using var client = CreateClient();
        var response = await PostActivateAsync(client, code, MintSignupBrowserCookie(WebApplicationFactory, pendingId));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNull();
        await Assert.That(await FindAsync(WebApplicationFactory, pendingId)).IsNull();
        await Assert.That(DeletesCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsTrue();
    }

    [Test]
    public async Task Activate_Twice_SecondReturns400()
    {
        var email = TestHelper.UniqueEmail("activate-twice");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("activatetwice"));
        var code = await MailCodeAsync(WebApplicationFactory, pendingId);
        var cookie = MintSignupBrowserCookie(WebApplicationFactory, pendingId);

        using var client = CreateClient();
        await Assert.That((await PostActivateAsync(client, code, cookie)).StatusCode).IsEqualTo(HttpStatusCode.OK);

        var again = await PostActivateAsync(client, code, cookie);
        await Assert.That(again.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await again.Content.ReadAsStringAsync()).Contains("Account.Activation.NotFound");
    }

    // --- What a browser can find out about the signup it holds ---

    // The cookie cannot be read by script, so this is how a frontend knows to offer the code form.
    [Test]
    public async Task GetPendingActivation_BrowserHoldingASignup_ReturnsWhereTheCodeWent_AndWhenItCanBeResent()
    {
        var email = TestHelper.UniqueEmail("pending-status");
        var username = TestHelper.UniqueUsername("pendingstatus");
        using var client = CreateClient();
        var signup = await PostSignupAsync(client, email, username);
        var cookie = ReadSetCookie(signup, AuthConstants.SignupBrowserSecureCookieName);

        var response = await GetPendingActivationAsync(client, cookie);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        await Assert.That(body.RootElement.GetProperty("email").GetString()).IsEqualTo(email);
        await Assert.That(body.RootElement.GetProperty("username").GetString()).IsEqualTo(username);
        // The signup mail was just queued: four left today, and the cooldown is running.
        await Assert.That(body.RootElement.GetProperty("resendsRemaining").GetInt32()).IsEqualTo(4);
        await Assert.That(body.RootElement.GetProperty("resendAvailableAt").GetDateTime().ToUniversalTime()).IsGreaterThan(DateTime.UtcNow);

        // What it says is what a resend does.
        await Assert.That((await PostResendAsync(client, cookie)).StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);
        await BackdateOutboxAsync(email, Duration.ActivationResendCooldown + TimeSpan.FromMinutes(1));
        using var later = JsonDocument.Parse(await (await GetPendingActivationAsync(client, cookie)).Content.ReadAsStringAsync());
        await Assert.That(later.RootElement.GetProperty("resendAvailableAt").GetDateTime().ToUniversalTime()).IsLessThanOrEqualTo(DateTime.UtcNow);
        await Assert.That((await PostResendAsync(client, cookie)).StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task GetPendingActivation_AddressAtItsDailyCapThroughOtherSignups_HasNoResendsLeft()
    {
        var email = TestHelper.UniqueEmail("pending-status-cap");
        using var client = CreateClient();
        for (var i = 0; i < 5; i++)
        {
            await PostSignupAsync(client, email, TestHelper.UniqueUsername("pendingstatuscap"));
        }
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("pendingstatuscap"));

        var response = await GetPendingActivationAsync(client, MintSignupBrowserCookie(WebApplicationFactory, pendingId));

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        await Assert.That(body.RootElement.GetProperty("resendsRemaining").GetInt32()).IsEqualTo(0);
    }

    [Test]
    public async Task GetPendingActivation_NoCookie_Returns400()
    {
        using var client = CreateClient();
        var response = await GetPendingActivationAsync(client, cookie: null);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Account.Activation.NotFound");
    }

    [Test]
    public async Task GetPendingActivation_SignupAlreadyCompleted_Returns400_AndRemovesCookie()
    {
        var pendingId = await CreateInDbAsync(WebApplicationFactory, TestHelper.UniqueEmail("pending-status-done"), TestHelper.UniqueUsername("pendingstatusdone"));
        var code = await MailCodeAsync(WebApplicationFactory, pendingId);
        var cookie = MintSignupBrowserCookie(WebApplicationFactory, pendingId);

        using var client = CreateClient();
        await Assert.That((await PostActivateAsync(client, code, cookie)).StatusCode).IsEqualTo(HttpStatusCode.OK);

        var response = await GetPendingActivationAsync(client, cookie);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(DeletesCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsTrue();
    }

    // --- Asking for the code again ---

    [Test]
    public async Task ResendActivation_WithSignupCookie_EnqueuesAnotherActivationCode()
    {
        var email = TestHelper.UniqueEmail("resend-ok");
        using var client = CreateClient();

        var signup = await PostSignupAsync(client, email, TestHelper.UniqueUsername("resendok"));
        var cookie = ReadSetCookie(signup, AuthConstants.SignupBrowserSecureCookieName);
        var pending = (await FindByEmailAsync(WebApplicationFactory, email)).Single();

        // Move the signup email out of the resend cooldown.
        await BackdateOutboxAsync(email, TimeSpan.FromMinutes(11));

        // The delivery job mints a new code for the newer row and supersedes the older one at send time
        // (coalesce key); that rotation is covered in Cron.IntegrationTests.
        var response = await PostResendAsync(client, cookie);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var rows = await db.EmailOutbox.AsNoTracking().Where(m => m.Recipient == email).ToListAsync();
        await Assert.That(rows.Count).IsEqualTo(2);
        await Assert.That(rows.All(r => r.Type == EmailType.AccountActivation)).IsTrue();
        await Assert.That(rows.All(r => r.CoalesceKey == EmailOutboxCoalesceKeys.AccountActivation(pending.Id))).IsTrue();
    }

    [Test]
    public async Task ResendActivation_WithinCooldown_Returns429_AndEnqueuesNothing()
    {
        var email = TestHelper.UniqueEmail("resend-cooldown");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("resendcooldown"));
        var cookie = MintSignupBrowserCookie(WebApplicationFactory, pendingId);

        using var client = CreateClient();
        await Assert.That((await PostResendAsync(client, cookie)).StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await PostResendAsync(client, cookie)).StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);

        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(1);
    }

    [Test]
    public async Task ResendActivation_DailyCapReached_Returns429()
    {
        var email = TestHelper.UniqueEmail("resend-cap");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("resendcap"));
        var cookie = MintSignupBrowserCookie(WebApplicationFactory, pendingId);

        using var client = CreateClient();
        for (var i = 0; i < 5; i++)
        {
            await Assert.That((await PostResendAsync(client, cookie)).StatusCode).IsEqualTo(HttpStatusCode.OK);
            // Step past the cooldown each time; only the 24h cap of 5 should stop the sixth.
            await BackdateOutboxAsync(email, TimeSpan.FromMinutes(11));
        }
        await Assert.That((await PostResendAsync(client, cookie)).StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);

        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(5);
    }

    // The cap of an address counts across signups, so a second signup cannot get it mailed past the cap.
    [Test]
    public async Task ResendActivation_AddressAtItsDailyCapThroughOtherSignups_Returns429()
    {
        var email = TestHelper.UniqueEmail("resend-address-cap");
        using var client = CreateClient();
        for (var i = 0; i < 5; i++)
        {
            await Assert.That((await PostSignupAsync(client, email, TestHelper.UniqueUsername("resendaddresscap"))).StatusCode).IsEqualTo(HttpStatusCode.OK);
        }

        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("resendaddresscap"));
        var response = await PostResendAsync(client, MintSignupBrowserCookie(WebApplicationFactory, pendingId));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);
        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(5);
    }

    [Test]
    public async Task ResendActivation_SignupAlreadyCompleted_Returns400_AndRemovesCookie()
    {
        var email = TestHelper.UniqueEmail("resend-completed");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("resendcompleted"));
        var code = await MailCodeAsync(WebApplicationFactory, pendingId);

        using var client = CreateClient();
        await Assert.That((await PostActivateAsync(client, code, MintSignupBrowserCookie(WebApplicationFactory, pendingId))).StatusCode).IsEqualTo(HttpStatusCode.OK);

        var response = await PostResendAsync(client, MintSignupBrowserCookie(WebApplicationFactory, pendingId));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(DeletesCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsTrue();

        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(0);
    }

    [Test]
    public async Task ResendActivation_NoCookie_Returns400()
    {
        using var client = CreateClient();
        var response = await PostResendAsync(client, cookie: null);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task ResendActivation_TamperedCookie_Returns400()
    {
        using var client = CreateClient();
        var response = await PostResendAsync(client, $"{AuthConstants.SignupBrowserSecureCookieName}=not-a-valid-token");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    // --- Signing in with what a pending signup was started with ---

    // Whoever knows the password a signup carries is whoever started it. Signing in with it does not sign
    // in (there is no account), but makes this browser hold the signup and mails a new code, so a signup
    // can be completed from a browser other than the one it was started in.
    [Test]
    public async Task Login_PendingSignup_CorrectPassword_ReturnsNotActivated_HoldsTheSignup_AndMailsACode()
    {
        var email = TestHelper.UniqueEmail("login-pending");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("loginpending"));

        using var client = CreateClient();
        var response = await PostLoginAsync(client, email, Password);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Account.AccountNotActivated");
        await Assert.That(SetsCookie(response, AuthConstants.UserSessionCookieName)).IsFalse();

        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            var row = await db.EmailOutbox.AsNoTracking().SingleAsync(m => m.Recipient == email);
            await Assert.That(row.Type).IsEqualTo(EmailType.AccountActivation);
            await Assert.That(row.CoalesceKey).IsEqualTo(EmailOutboxCoalesceKeys.AccountActivation(pendingId));
        }

        // The cookie the sign-in handed out completes the signup with the mailed code.
        var cookie = ReadSetCookie(response, AuthConstants.SignupBrowserSecureCookieName);
        var code = await MailCodeAsync(WebApplicationFactory, pendingId);
        await Assert.That((await PostActivateAsync(client, code, cookie)).StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task Login_PendingSignup_ByUsername_HoldsTheSignup()
    {
        var username = TestHelper.UniqueUsername("loginpendingname");
        await CreateInDbAsync(WebApplicationFactory, TestHelper.UniqueEmail("login-pending-name"), username);

        using var client = CreateClient();
        var response = await PostLoginAsync(client, username, Password);

        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Account.AccountNotActivated");
        await Assert.That(SetsCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsTrue();
    }

    [Test]
    public async Task Login_PendingSignup_WrongPassword_IsAnOrdinaryFailedSignIn()
    {
        var email = TestHelper.UniqueEmail("login-pending-wrong");
        await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("loginpendingwrong"));

        using var client = CreateClient();
        var response = await PostLoginAsync(client, email, "WrongPassword123#");

        // Nothing tells a signup for this address exists.
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(await response.Content.ReadAsStringAsync()).DoesNotContain("Account.AccountNotActivated");
        await Assert.That(SetsCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsFalse();
        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(0);
    }

    // Several people can have a signup waiting on one address. The password picks out whose it is.
    [Test]
    public async Task Login_SeveralPendingSignupsForOneAddress_HoldsTheOneWithThatPassword()
    {
        var email = TestHelper.UniqueEmail("login-pending-several");
        var mine = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("loginseveralmine"), "MyPassword123#");
        await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("loginseveralother"), "TheirPassword123#");

        using var client = CreateClient();
        var response = await PostLoginAsync(client, email, "MyPassword123#");
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Account.AccountNotActivated");

        var cookie = ReadSetCookie(response, AuthConstants.SignupBrowserSecureCookieName);
        var code = await MailCodeAsync(WebApplicationFactory, mine);
        await Assert.That((await PostActivateAsync(client, code, cookie)).StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await FindUserByEmailAsync(WebApplicationFactory, email))!.Id).IsEqualTo(mine);
    }

    // An account always wins over a signup still waiting on the same address.
    [Test]
    public async Task Login_AccountExists_PendingSignupWithTheSameAddress_IsIgnored()
    {
        var email = TestHelper.UniqueEmail("login-account-wins");
        await TestHelper.CreateUserInDb(WebApplicationFactory, TestHelper.UniqueUsername("loginaccountwins"), email, "AccountPassword123#");
        await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("loginaccountpending"), "PendingPassword123#");

        using var client = CreateClient();
        var response = await PostLoginAsync(client, email, "PendingPassword123#");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(await response.Content.ReadAsStringAsync()).DoesNotContain("Account.AccountNotActivated");
        await Assert.That(SetsCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsFalse();
    }

    // The signup a browser holds may be for another account than the one it signs in to, and its cookie is
    // the only way that browser can still complete it.
    [Test]
    public async Task Login_Success_KeepsTheSignupCookie()
    {
        var email = TestHelper.UniqueEmail("login-keeps");
        await TestHelper.CreateUserInDb(WebApplicationFactory, TestHelper.UniqueUsername("loginkeeps"), email, Password);
        var pendingId = await CreateInDbAsync(WebApplicationFactory, TestHelper.UniqueEmail("login-keeps-pending"), TestHelper.UniqueUsername("loginkeepspending"));

        using var client = CreateClient();
        var response = await PostLoginAsync(client, email, Password, MintSignupBrowserCookie(WebApplicationFactory, pendingId));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(DeletesCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsFalse();
    }

    // Session authentication runs on the anonymous activation endpoints too. It must not take the signup
    // away from a browser that happens to be signed in to another account.
    [Test]
    public async Task GetPendingActivation_WhileSignedInToAnotherAccount_KeepsTheSignupCookie_AndTheCodeStillWorks()
    {
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, TestHelper.UniqueUsername("signedinholder"), TestHelper.UniqueEmail("signed-in-holder"), Password);
        var email = TestHelper.UniqueEmail("signed-in-pending");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("signedinpending"));
        var code = await MailCodeAsync(WebApplicationFactory, pendingId);
        var cookies = $"{AuthConstants.UserSessionCookieName}={user.SessionToken}; {MintSignupBrowserCookie(WebApplicationFactory, pendingId)}";

        using var client = CreateClient();
        var status = await GetPendingActivationAsync(client, cookies);
        await Assert.That(status.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(DeletesCookie(status, AuthConstants.SignupBrowserSecureCookieName)).IsFalse();

        var activated = await PostActivateAsync(client, code, cookies);
        await Assert.That(activated.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNotNull();
    }

    // --- Where the request comes from ---

    // CORS lets any website call the API with cookies. A page that is not the frontend must not be able to
    // sign a visitor's browser in to a signup of its own making: that browser would then hold the signup,
    // and its owner entering the mailed code would create an account with a stranger's password.
    [Test]
    public async Task Login_PendingSignup_FromAPageThatIsNotTheFrontend_Returns403_AndDoesNotHoldTheSignup()
    {
        var email = TestHelper.UniqueEmail("origin-foreign");
        await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("originforeign"));

        using var client = CreateClient();
        var response = await PostLoginAsync(client, email, Password, origin: "https://evil.openshock.app");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Authorization.Origin.NotTrusted");
        await Assert.That(SetsCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsFalse();
        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(0);
    }

    [Test]
    public async Task Login_PendingSignup_FromTheFrontend_HoldsTheSignup()
    {
        var email = TestHelper.UniqueEmail("origin-frontend");
        await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("originfrontend"));

        using var client = CreateClient();
        var response = await PostLoginAsync(client, email, Password, origin: "https://openshock.app");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(SetsCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsTrue();
    }

    [Test]
    [Arguments("https://evil.openshock.app")]
    [Arguments("http://openshock.app")]
    [Arguments("https://openshock.app.evil.example")]
    [Arguments("null")]
    public async Task Signup_FromAPageThatIsNotTheFrontend_Returns403_AndStartsNoSignup(string origin)
    {
        var email = TestHelper.UniqueEmail("origin-signup");

        using var client = CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Post, "/2/account/signup")
        {
            Content = TestHelper.JsonContent(new { username = TestHelper.UniqueUsername("originsignup"), password = Password, email, turnstileResponse = "valid-token" })
        };
        request.Headers.TryAddWithoutValidation("Origin", origin);
        var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That((await FindByEmailAsync(WebApplicationFactory, email)).Count).IsEqualTo(0);
    }

    // Reading is refused as well: the answer says which address and username the signup is for.
    [Test]
    public async Task GetPendingActivation_FromAPageThatIsNotTheFrontend_Returns403()
    {
        var email = TestHelper.UniqueEmail("origin-status");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("originstatus"));

        using var client = CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Get, "/1/account/activate");
        request.Headers.Add("Cookie", MintSignupBrowserCookie(WebApplicationFactory, pendingId));
        request.Headers.Add("Origin", "https://evil.openshock.app");
        var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(await response.Content.ReadAsStringAsync()).DoesNotContain(email);
    }

    // The database treats a name in another case, or with an accented letter written another way, as the
    // same username. They have to be the same lock too, or two requests could each take "the" name at the
    // same moment.
    [Test]
    [Arguments("caf\u00e9", "cafe\u0301")]
    [Arguments("caf\u00e9", "CAF\u00c9")]
    public async Task UsernameLock_NameTheDatabaseTreatsAsTheSame_IsTheSameLock(string held, string asked)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];

        await using var holderScope = WebApplicationFactory.Services.CreateAsyncScope();
        var holder = holderScope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await using var holderTransaction = await holder.Database.BeginTransactionAsync();
        await Assert.That(await holder.Database.TryLockForTransactionAsync("lock-test:" + held + suffix)).IsTrue();

        await using var otherScope = WebApplicationFactory.Services.CreateAsyncScope();
        var other = otherScope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await using var otherTransaction = await other.Database.BeginTransactionAsync();

        await Assert.That(await other.Database.TryLockForTransactionAsync("lock-test:" + asked + suffix)).IsFalse();
        await Assert.That(await other.Database.TryLockForTransactionAsync("lock-test:other" + suffix)).IsTrue();
    }

    [Test]
    public async Task Activate_FromAPageThatIsNotTheFrontend_Returns403_AndCreatesNoAccount()
    {
        var email = TestHelper.UniqueEmail("origin-activate");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, TestHelper.UniqueUsername("originactivate"));
        var code = await MailCodeAsync(WebApplicationFactory, pendingId);

        using var client = CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Post, "/1/account/activate")
        {
            Content = TestHelper.JsonContent(new { code })
        };
        request.Headers.Add("Cookie", MintSignupBrowserCookie(WebApplicationFactory, pendingId));
        request.Headers.Add("Origin", "https://evil.openshock.app");
        var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNull();
    }

    // --- helpers ---

    private HttpClient CreateClient() => WebApplicationFactory.CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false,
        HandleCookies = false
    });

    private static async Task<string?> CheckUsernameAsync(HttpClient client, string username)
    {
        var response = await client.PostAsync("/1/account/username/check", TestHelper.JsonContent(new { username }));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("availability").GetString();
    }

    private async Task<int> CountOutboxAsync(string email)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        return await db.EmailOutbox.AsNoTracking().CountAsync(m => m.Recipient == email);
    }

    private async Task BackdateOutboxAsync(string email, TimeSpan by)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await db.EmailOutbox
            .Where(m => m.Recipient == email)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.CreatedAt, m => m.CreatedAt - by));
    }

    private async Task BackdateCodeAsync(Guid pendingSignupId, TimeSpan by)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await db.PendingSignups
            .Where(p => p.Id == pendingSignupId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.CodeSentAt, p => p.CodeSentAt - by));
    }

    private async Task BackdateSignupAsync(Guid pendingSignupId, TimeSpan by)
    {
        await using var scope = WebApplicationFactory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        await db.PendingSignups
            .Where(p => p.Id == pendingSignupId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.CreatedAt, p => p.CreatedAt - by));
    }
}
