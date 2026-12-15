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
using OpenShock.IntegrationTests.Shared;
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
        var email = UniqueNames.Email("signup-pending");
        var username = UniqueNames.Username("signuppending");
        using var client = CreateClient();

        var response = await PostSignupAsync(client, email, username);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        // __Host- prefix, no Domain, HttpOnly: a sibling subdomain cannot plant one in someone else's browser.
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(AuthConstants.SignupBrowserSecureCookieName + "="));
        await Assert.That(cookie.Contains("httponly", StringComparison.OrdinalIgnoreCase)).IsTrue();
        await Assert.That(cookie.Contains("secure", StringComparison.OrdinalIgnoreCase)).IsTrue();
        await Assert.That(cookie.Contains("path=/", StringComparison.OrdinalIgnoreCase)).IsTrue();
        await Assert.That(cookie.Contains("domain=", StringComparison.OrdinalIgnoreCase)).IsFalse();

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
    public async Task Signup_InvalidTurnstile_Returns403_AndStartsNoSignup()
    {
        var email = UniqueNames.Email("signup-turnstile");
        using var client = CreateClient();

        var response = await client.PostAsync("/2/account/signup", TestHelper.JsonContent(new
        {
            username = UniqueNames.Username("signupturnstile"),
            password = Password,
            email,
            turnstileResponse = "invalid-token"
        }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Turnstile.Invalid");
        await Assert.That(await FindByEmailAsync(WebApplicationFactory, email)).IsEmpty();
    }

    // The username is different: whoever is entering their code keeps the name while they do.
    [Test]
    public async Task Signup_UsernameOfAPendingSignupStartedWithinTheHour_Returns409()
    {
        var username = UniqueNames.Username("signupreserved");
        var email = UniqueNames.Email("signup-reserved-second");
        using var client = CreateClient();

        await Assert.That((await PostSignupAsync(client, UniqueNames.Email("signup-reserved-first"), username)).StatusCode).IsEqualTo(HttpStatusCode.OK);

        var response = await PostSignupAsync(client, email, username);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(await FindByEmailAsync(WebApplicationFactory, email)).IsEmpty();
        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(0);
    }

    // A name is taken by an account, and for an hour by a pending signup that was started with it.
    [Test]
    [Arguments("nobody", "Available")]
    [Arguments("account", "Taken")]
    [Arguments("pending-signup", "Taken")]
    [Arguments("pending-signup-older-than-the-hour", "Available")]
    public async Task CheckUsername_ReportsWhetherTheNameIsTaken(string heldBy, string expected)
    {
        var username = UniqueNames.Username("checkname");
        switch (heldBy)
        {
            case "account":
                await TestHelper.CreateUserInDb(WebApplicationFactory, username, UniqueNames.Email("check-account"), Password);
                break;
            case "pending-signup":
                await CreateInDbAsync(WebApplicationFactory, UniqueNames.Email("check-pending"), username);
                break;
            case "pending-signup-older-than-the-hour":
                var pendingId = await CreateInDbAsync(WebApplicationFactory, UniqueNames.Email("check-pending-old"), username);
                await BackdateSignupAsync(pendingId, Duration.PendingSignupUsernameReservation + TimeSpan.FromMinutes(1));
                break;
        }

        using var client = CreateClient();
        var response = await client.PostAsync("/1/account/username/check", TestHelper.JsonContent(new { username }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        await Assert.That(body.RootElement.GetProperty("availability").GetString()).IsEqualTo(expected);
        await Assert.That(body.RootElement.GetProperty("error").ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    // After the hour the name is open again, though the older signup can still be completed: the first of
    // them to enter its code gets the name, and the other is told it is taken.
    [Test]
    public async Task Signup_UsernameOfAPendingSignupOlderThanTheHour_IsAccepted_AndTheFirstToActivateGetsIt()
    {
        var username = UniqueNames.Username("signupreleased");
        var olderEmail = UniqueNames.Email("signup-released-older");
        var newerEmail = UniqueNames.Email("signup-released-newer");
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
        var username = UniqueNames.Username("renamereserved");
        await CreateInDbAsync(WebApplicationFactory, UniqueNames.Email("rename-reserved"), username);
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("renamereserveduser"), UniqueNames.Email("rename-reserved-user"), Password);

        using var client = TestHelper.CreateAuthenticatedClient(WebApplicationFactory, user.SessionToken);
        var response = await client.PostAsync("/1/account/username", TestHelper.JsonContent(new { username }));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
    }

    [Test]
    public async Task Signup_EmailOfAnAccount_Returns409()
    {
        var email = UniqueNames.Email("signup-taken-email");
        await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("signuptakenemail"), email, Password);

        using var client = CreateClient();
        var response = await PostSignupAsync(client, email, UniqueNames.Username("signuptakenemail"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(await FindByEmailAsync(WebApplicationFactory, email)).IsEmpty();
        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(0);
    }

    [Test]
    public async Task Signup_UsernameOfAnAccount_Returns409()
    {
        var username = UniqueNames.Username("signuptakenname");
        await TestHelper.CreateUserInDb(WebApplicationFactory, username, UniqueNames.Email("signup-taken-name"), Password);
        var email = UniqueNames.Email("signup-taken-name-new");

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
        var email = UniqueNames.Email("signup-address-cap");

        using var client = CreateClient();
        for (var i = 0; i < SignupConstants.MaxActivationEmailsPerWindow; i++)
        {
            var response = await PostSignupAsync(client, email, UniqueNames.Username("signupaddresscap"));
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }

        var sixth = await PostSignupAsync(client, email, UniqueNames.Username("signupaddresscap"));
        await Assert.That(sixth.StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);
        await Assert.That(await sixth.Content.ReadAsStringAsync()).Contains("Account.Activation.ResendTooMany");
        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(SignupConstants.MaxActivationEmailsPerWindow);
        // A pending signup does not reserve its address: every one of them was accepted.
        await Assert.That((await FindByEmailAsync(WebApplicationFactory, email)).Count).IsEqualTo(SignupConstants.MaxActivationEmailsPerWindow);
    }

    // The count behind the cap is only good while nobody else queues mail for the address, so counting and
    // queueing hold a lock on the address. A request that meets the lock is turned away, not left to queue
    // on a count that is about to be out of date.
    [Test]
    public async Task Signup_WhileAnotherRequestQueuesActivationMailForTheAddress_Returns429_AndMailsNothing()
    {
        var email = UniqueNames.Email("signup-address-lock");

        using var client = CreateClient();

        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            // Stands in for a request that has counted the address's mail and not yet committed its own.
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            await Assert.That(await db.Database.TryLockForTransactionAsync(SignupService.ActivationEmailLockName(email))).IsTrue();

            var blocked = await PostSignupAsync(client, email, UniqueNames.Username("signupaddresslock"));
            await Assert.That(blocked.StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);
            await Assert.That(await CountOutboxAsync(email)).IsEqualTo(0);
        }

        var afterwards = await PostSignupAsync(client, email, UniqueNames.Username("signupaddresslock"));
        await Assert.That(afterwards.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(1);
    }

    // --- Completing a signup: the mailed code, entered in a browser that holds the signup ---

    [Test]
    public async Task Activate_CodeFromTheMail_InTheSignupBrowser_CreatesTheAccount()
    {
        var email = UniqueNames.Email("activate-ok");
        var username = UniqueNames.Username("activateok");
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
        var email = UniqueNames.Email("activate-nocookie");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("activatenocookie"));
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
        var email = UniqueNames.Email("activate-othersignup");
        var theirs = await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("activateothers"), "TheirPassword123#");
        var mine = await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("activatemine"));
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
        var email = UniqueNames.Email("activate-noprefix");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("activatenoprefix"));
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
        var email = UniqueNames.Email("activate-wrong");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("activatewrong"));
        var code = await MailCodeAsync(WebApplicationFactory, pendingId, "RGHT-0001");
        var cookie = MintSignupBrowserCookie(WebApplicationFactory, pendingId);

        using var client = CreateClient();
        var response = await PostActivateAsync(client, "WRNG-0001", cookie);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        await Assert.That(problem.RootElement.GetProperty("type").GetString()).IsEqualTo("Account.Activation.CodeInvalid");
        await Assert.That(problem.RootElement.GetProperty("attemptsRemaining").GetInt32()).IsEqualTo(MailCode.MaxAttempts - 1);

        // A wrong guess does not cost the signup: the right code still works.
        await Assert.That((await PostActivateAsync(client, code, cookie)).StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    // A short code is only safe while it cannot be guessed at freely.
    [Test]
    public async Task Activate_AfterTooManyWrongCodes_EvenTheRightOneIsRefused_UntilANewOneIsMailed()
    {
        var email = UniqueNames.Email("activate-attempts");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("activateattempts"));
        var code = await MailCodeAsync(WebApplicationFactory, pendingId, "RGHT-0001");
        var cookie = MintSignupBrowserCookie(WebApplicationFactory, pendingId);

        using var client = CreateClient();
        for (var i = 0; i < MailCode.MaxAttempts; i++)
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
        var email = UniqueNames.Email("activate-oldcode");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("activateoldcode"));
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
        var email = UniqueNames.Email("activate-nocode");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("activatenocode"));

        using var client = CreateClient();
        var response = await PostActivateAsync(client, "AAAA-0000", MintSignupBrowserCookie(WebApplicationFactory, pendingId));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Account.Activation.CodeExpired");
    }

    [Test]
    public async Task Activate_SignupOlderThanItsLifetime_Returns400_AndRemovesTheCookies()
    {
        var email = UniqueNames.Email("activate-oldsignup");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("activateoldsignup"));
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
    public async Task Activate_CodeTypedInLowercaseAndWithoutTheDash_IsAccepted()
    {
        var email = UniqueNames.Email("activate-typed");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("activatetyped"));
        var code = await MailCodeAsync(WebApplicationFactory, pendingId);

        var typed = code.ToLowerInvariant().Replace("-", "");

        using var client = CreateClient();
        var response = await PostActivateAsync(client, typed, MintSignupBrowserCookie(WebApplicationFactory, pendingId));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNotNull();
    }

    [Test]
    public async Task Activate_NotACode_Returns400_WithoutCountingAsAGuess()
    {
        var pendingId = await CreateInDbAsync(WebApplicationFactory, UniqueNames.Email("activate-notacode"), UniqueNames.Username("activatenotacode"));
        await MailCodeAsync(WebApplicationFactory, pendingId);

        using var client = CreateClient();
        var response = await PostActivateAsync(client, "ABCD_1234", MintSignupBrowserCookie(WebApplicationFactory, pendingId));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await FindAsync(WebApplicationFactory, pendingId))!.FailedAttempts).IsEqualTo(0);
    }

    // Whoever enters their code first gets the address. The others can no longer be completed.
    [Test]
    public async Task Activate_TwoSignupsForOneAddress_TheFirstToEnterItsCodeGetsIt()
    {
        var email = UniqueNames.Email("activate-race");
        var first = await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("activateracea"), "FirstPassword123#");
        var second = await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("activateraceb"), "SecondPassword123#");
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
    [Arguments(true)]
    [Arguments(false)]
    public async Task Activate_AddressOrUsernameTakenByAnAccountWhileTheSignupWasPending_Returns409_AndDeletesTheSignup(bool addressTaken)
    {
        var email = UniqueNames.Email("activate-taken");
        var username = UniqueNames.Username("activatetaken");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, username);
        var code = await MailCodeAsync(WebApplicationFactory, pendingId);
        var existingUserId = addressTaken
            ? await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("activatetakenby"), email, "TheirPassword123#")
            : await TestHelper.CreateUserInDb(WebApplicationFactory, username, UniqueNames.Email("activate-taken-by"), "TheirPassword123#");

        using var client = CreateClient();
        var response = await PostActivateAsync(client, code, MintSignupBrowserCookie(WebApplicationFactory, pendingId));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        var holder = await FindUserByEmailAsync(WebApplicationFactory, email);
        if (addressTaken) await Assert.That(holder!.Id).IsEqualTo(existingUserId);
        else await Assert.That(holder).IsNull();
        await Assert.That(await FindAsync(WebApplicationFactory, pendingId)).IsNull();
        await Assert.That(DeletesCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsTrue();
    }

    [Test]
    public async Task Activate_Twice_SecondReturns400()
    {
        var email = UniqueNames.Email("activate-twice");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("activatetwice"));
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
        var email = UniqueNames.Email("pending-status");
        var username = UniqueNames.Username("pendingstatus");
        using var client = CreateClient();
        var signup = await PostSignupAsync(client, email, username);
        var cookie = ReadSetCookie(signup, AuthConstants.SignupBrowserSecureCookieName);

        var response = await GetPendingActivationAsync(client, cookie);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        await Assert.That(body.RootElement.GetProperty("email").GetString()).IsEqualTo(email);
        await Assert.That(body.RootElement.GetProperty("username").GetString()).IsEqualTo(username);
        // The signup mail was just queued: one fewer left today, and the cooldown is running.
        await Assert.That(body.RootElement.GetProperty("resendsRemaining").GetInt32()).IsEqualTo(SignupConstants.MaxActivationEmailsPerWindow - 1);
        await Assert.That(body.RootElement.GetProperty("resendAvailableAt").GetDateTime().ToUniversalTime()).IsGreaterThan(DateTime.UtcNow);

        await BackdateOutboxAsync(email, Duration.ActivationResendCooldown + TimeSpan.FromMinutes(1));
        using var later = JsonDocument.Parse(await (await GetPendingActivationAsync(client, cookie)).Content.ReadAsStringAsync());
        await Assert.That(later.RootElement.GetProperty("resendAvailableAt").GetDateTime().ToUniversalTime()).IsLessThanOrEqualTo(DateTime.UtcNow);
    }

    // The cap of an address counts across signups, so a second signup can neither get it mailed past the cap
    // nor be told it can.
    [Test]
    public async Task AddressAtItsDailyCapThroughOtherSignups_HasNoResendsLeft_AndResendReturns429()
    {
        var email = UniqueNames.Email("address-cap");
        await using (var scope = WebApplicationFactory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
            for (var i = 0; i < SignupConstants.MaxActivationEmailsPerWindow; i++)
            {
                db.EmailOutbox.Add(EmailOutboxMessage.ForAccountActivation(Guid.CreateVersion7(), email, null));
            }
            await db.SaveChangesAsync();
        }
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("addresscap"));
        var cookie = MintSignupBrowserCookie(WebApplicationFactory, pendingId);

        using var client = CreateClient();
        var status = await GetPendingActivationAsync(client, cookie);
        await Assert.That(status.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using (var body = JsonDocument.Parse(await status.Content.ReadAsStringAsync()))
        {
            await Assert.That(body.RootElement.GetProperty("resendsRemaining").GetInt32()).IsEqualTo(0);
        }

        var resend = await PostResendAsync(client, cookie);
        await Assert.That(resend.StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);
        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(SignupConstants.MaxActivationEmailsPerWindow);
    }

    [Test]
    [Arguments("status", false)]
    [Arguments("status", true)]
    [Arguments("resend", false)]
    [Arguments("resend", true)]
    public async Task NoUsableSignupCookie_Returns400(string endpoint, bool tampered)
    {
        var cookie = tampered ? $"{AuthConstants.SignupBrowserSecureCookieName}=not-a-valid-token" : null;

        using var client = CreateClient();
        var response = endpoint == "status"
            ? await GetPendingActivationAsync(client, cookie)
            : await PostResendAsync(client, cookie);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await response.Content.ReadAsStringAsync())
            .Contains(endpoint == "status" ? "Account.Activation.NotFound" : "Account.Activation.ResendUnavailable");
    }

    [Test]
    public async Task GetPendingActivation_SignupAlreadyCompleted_Returns400_AndRemovesCookie()
    {
        var pendingId = await CreateInDbAsync(WebApplicationFactory, UniqueNames.Email("pending-status-done"), UniqueNames.Username("pendingstatusdone"));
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
        var email = UniqueNames.Email("resend-ok");
        using var client = CreateClient();

        var signup = await PostSignupAsync(client, email, UniqueNames.Username("resendok"));
        var cookie = ReadSetCookie(signup, AuthConstants.SignupBrowserSecureCookieName);
        var pending = (await FindByEmailAsync(WebApplicationFactory, email)).Single();

        await BackdateOutboxAsync(email, Duration.ActivationResendCooldown + TimeSpan.FromMinutes(1));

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
        var email = UniqueNames.Email("resend-cooldown");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("resendcooldown"));
        var cookie = MintSignupBrowserCookie(WebApplicationFactory, pendingId);

        using var client = CreateClient();
        await Assert.That((await PostResendAsync(client, cookie)).StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await PostResendAsync(client, cookie)).StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);

        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(1);
    }

    [Test]
    public async Task ResendActivation_DailyCapReached_Returns429()
    {
        var email = UniqueNames.Email("resend-cap");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("resendcap"));
        var cookie = MintSignupBrowserCookie(WebApplicationFactory, pendingId);

        using var client = CreateClient();
        for (var i = 0; i < SignupConstants.MaxActivationEmailsPerWindow; i++)
        {
            await Assert.That((await PostResendAsync(client, cookie)).StatusCode).IsEqualTo(HttpStatusCode.OK);
            // Step past the cooldown each time; only the daily cap should stop the last one.
            await BackdateOutboxAsync(email, Duration.ActivationResendCooldown + TimeSpan.FromMinutes(1));
        }
        await Assert.That((await PostResendAsync(client, cookie)).StatusCode).IsEqualTo(HttpStatusCode.TooManyRequests);

        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(SignupConstants.MaxActivationEmailsPerWindow);
    }

    [Test]
    public async Task ResendActivation_SignupAlreadyCompleted_Returns400_AndRemovesCookie()
    {
        var email = UniqueNames.Email("resend-completed");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("resendcompleted"));
        var code = await MailCodeAsync(WebApplicationFactory, pendingId);

        using var client = CreateClient();
        await Assert.That((await PostActivateAsync(client, code, MintSignupBrowserCookie(WebApplicationFactory, pendingId))).StatusCode).IsEqualTo(HttpStatusCode.OK);

        var response = await PostResendAsync(client, MintSignupBrowserCookie(WebApplicationFactory, pendingId));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(DeletesCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsTrue();

        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(0);
    }

    // --- Signing in with what a pending signup was started with ---

    // Whoever knows the password a signup carries is whoever started it. Signing in with it does not sign
    // in (there is no account), but makes this browser hold the signup and mails a new code when the last
    // one no longer works, so a signup can be completed from a browser other than the one it was started in.
    [Test]
    public async Task Login_PendingSignup_CorrectPassword_ReturnsNotActivated_HoldsTheSignup_AndMailsACode()
    {
        var email = UniqueNames.Email("login-pending");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("loginpending"));
        await MailCodeAsync(WebApplicationFactory, pendingId);
        await BackdateCodeAsync(pendingId, Duration.ActivationCodeLifetime + TimeSpan.FromMinutes(1));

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

    // A code that still works stays: it may be on screen in this very browser, opened from the mail's link,
    // and a new mail would replace it.
    [Test]
    public async Task Login_PendingSignup_WithAUsableCode_KeepsIt()
    {
        var email = UniqueNames.Email("login-pending-keep");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("loginpendingkeep"));
        var code = await MailCodeAsync(WebApplicationFactory, pendingId);

        using var client = CreateClient();
        var response = await PostLoginAsync(client, email, Password);

        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Account.AccountNotActivated");
        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(0);

        var cookie = ReadSetCookie(response, AuthConstants.SignupBrowserSecureCookieName);
        await Assert.That((await PostActivateAsync(client, code, cookie)).StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task Login_PendingSignup_ByUsername_HoldsTheSignup()
    {
        var username = UniqueNames.Username("loginpendingname");
        await CreateInDbAsync(WebApplicationFactory, UniqueNames.Email("login-pending-name"), username);

        using var client = CreateClient();
        var response = await PostLoginAsync(client, username, Password);

        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Account.AccountNotActivated");
        await Assert.That(SetsCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsTrue();
    }

    [Test]
    public async Task Login_PendingSignup_WrongPassword_IsAnOrdinaryFailedSignIn()
    {
        var email = UniqueNames.Email("login-pending-wrong");
        await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("loginpendingwrong"));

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
        var email = UniqueNames.Email("login-pending-several");
        var mine = await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("loginseveralmine"), "MyPassword123#");
        await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("loginseveralother"), "TheirPassword123#");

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
        var email = UniqueNames.Email("login-account-wins");
        await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("loginaccountwins"), email, "AccountPassword123#");
        await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("loginaccountpending"), "PendingPassword123#");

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
        var email = UniqueNames.Email("login-keeps");
        await TestHelper.CreateUserInDb(WebApplicationFactory, UniqueNames.Username("loginkeeps"), email, Password);
        var pendingId = await CreateInDbAsync(WebApplicationFactory, UniqueNames.Email("login-keeps-pending"), UniqueNames.Username("loginkeepspending"));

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
        var user = await TestHelper.CreateAndLoginUser(WebApplicationFactory, UniqueNames.Username("signedinholder"), UniqueNames.Email("signed-in-holder"), Password);
        var email = UniqueNames.Email("signed-in-pending");
        var pendingId = await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("signedinpending"));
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
    // start a signup in a visitor's browser, sign it in to a signup of its own making (its owner entering the
    // mailed code would then create an account with a stranger's password), read which address and username
    // a held signup is for, or act on it.
    [Test]
    [Arguments("signup")]
    [Arguments("login")]
    [Arguments("status")]
    [Arguments("activate")]
    [Arguments("resend")]
    public async Task FromAPageThatIsNotTheFrontend_Returns403_AndDoesNothing(string endpoint)
    {
        var email = UniqueNames.Email("origin-" + endpoint);
        var username = UniqueNames.Username("origin" + endpoint);
        Guid? pendingId = endpoint == "signup" ? null : await CreateInDbAsync(WebApplicationFactory, email, username);
        var code = pendingId is Guid mailedTo ? await MailCodeAsync(WebApplicationFactory, mailedTo) : null;

        using var request = endpoint switch
        {
            "signup" => new HttpRequestMessage(HttpMethod.Post, "/2/account/signup")
            {
                Content = TestHelper.JsonContent(new { username, password = Password, email, turnstileResponse = "valid-token" })
            },
            "login" => new HttpRequestMessage(HttpMethod.Post, "/2/account/login")
            {
                Content = TestHelper.JsonContent(new { usernameOrEmail = email, password = Password, turnstileResponse = "valid-token" })
            },
            "status" => new HttpRequestMessage(HttpMethod.Get, "/1/account/activate"),
            "activate" => new HttpRequestMessage(HttpMethod.Post, "/1/account/activate") { Content = TestHelper.JsonContent(new { code }) },
            "resend" => new HttpRequestMessage(HttpMethod.Post, "/1/account/activate/resend"),
            _ => throw new ArgumentOutOfRangeException(nameof(endpoint))
        };
        if (endpoint is "status" or "activate" or "resend") request.Headers.Add("Cookie", MintSignupBrowserCookie(WebApplicationFactory, pendingId!.Value));
        request.Headers.Add("Origin", "https://evil.openshock.app");

        using var client = CreateClient();
        var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        var body = await response.Content.ReadAsStringAsync();
        await Assert.That(body).Contains("Authorization.Origin.NotTrusted");
        await Assert.That(body).DoesNotContain(email);
        await Assert.That(SetsCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsFalse();
        await Assert.That(await FindUserByEmailAsync(WebApplicationFactory, email)).IsNull();
        await Assert.That((await FindByEmailAsync(WebApplicationFactory, email)).Count).IsEqualTo(endpoint == "signup" ? 0 : 1);
        await Assert.That(await CountOutboxAsync(email)).IsEqualTo(0);
    }

    [Test]
    public async Task Login_PendingSignup_FromTheFrontend_HoldsTheSignup()
    {
        var email = UniqueNames.Email("origin-frontend");
        await CreateInDbAsync(WebApplicationFactory, email, UniqueNames.Username("originfrontend"));

        using var client = CreateClient();
        var response = await PostLoginAsync(client, email, Password, origin: "https://openshock.app");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(SetsCookie(response, AuthConstants.SignupBrowserSecureCookieName)).IsTrue();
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
