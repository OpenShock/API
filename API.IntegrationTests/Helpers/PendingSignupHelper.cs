using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.Common.Authentication;
using OpenShock.Common.Constants;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Utils;

namespace OpenShock.API.IntegrationTests.Helpers;

/// <summary>
/// Pending signups for tests, and the two things a browser needs to complete one: the cookies that say it
/// holds the signup, and the code mailed to its address. The code is minted by the Cron delivery job when
/// it sends the mail, so tests that want one stand in for that job with <see cref="MailCodeAsync"/>.
/// </summary>
public static class PendingSignupHelper
{
    public const string Password = "SecurePassword123#";

    /// <summary>Creates a pending signup directly in the DB, with no mail queued for it and no code mailed.</summary>
    public static async Task<Guid> CreateInDbAsync(
        WebApplicationFactory factory,
        string email,
        string username,
        string? password = Password,
        string? oauthProvider = null,
        string? oauthExternalId = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();

        var id = Guid.CreateVersion7();
        db.PendingSignups.Add(new PendingSignup
        {
            Id = id,
            Email = email,
            Username = username,
            PasswordHash = password is null ? null : HashingUtils.HashPassword(password),
            OAuthProviderKey = oauthProvider,
            OAuthExternalId = oauthExternalId,
            OAuthDisplayName = oauthProvider is null ? null : "external",
            CodeHash = HashingUtils.HashToken(Guid.NewGuid().ToString("N")),
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        return id;
    }

    /// <summary>
    /// Stands in for the Cron delivery job mailing the signup its code: stores the hash of a new code, starts
    /// its lifetime and gives it all its attempts back. Returns the code "the mail" carries.
    /// </summary>
    public static async Task<string> MailCodeAsync(WebApplicationFactory factory, Guid pendingSignupId, string? code = null)
    {
        code ??= MailCode.Generate();
        var hash = MailCode.Hash(pendingSignupId, code);
        var now = DateTime.UtcNow;

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        var updated = await db.PendingSignups
            .Where(p => p.Id == pendingSignupId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.CodeHash, hash)
                .SetProperty(p => p.CodeSentAt, now)
                .SetProperty(p => p.FailedAttempts, 0));
        if (updated != 1) throw new InvalidOperationException($"No pending signup {pendingSignupId} to mail a code to");

        return code;
    }

    public static async Task<PendingSignup?> FindAsync(WebApplicationFactory factory, Guid pendingSignupId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        return await db.PendingSignups.AsNoTracking().FirstOrDefaultAsync(p => p.Id == pendingSignupId);
    }

    public static async Task<List<PendingSignup>> FindByEmailAsync(WebApplicationFactory factory, string email)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        return await db.PendingSignups.AsNoTracking().Where(p => p.Email == email).OrderBy(p => p.CreatedAt).ToListAsync();
    }

    public static async Task<User?> FindUserByEmailAsync(WebApplicationFactory factory, string email)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenShockContext>();
        return await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Email == email);
    }

    /// <summary>The cookie that marks a browser as holding the signup, as the API would have set it over HTTPS.</summary>
    public static string MintSignupBrowserCookie(WebApplicationFactory factory, Guid pendingSignupId, string? countryCode = null)
    {
        var provider = factory.Services.GetRequiredService<IDataProtectionProvider>();
        return $"{AuthConstants.SignupBrowserSecureCookieName}={SignupBrowserCookie.CreateToken(provider, pendingSignupId, countryCode)}";
    }

    /// <summary>The cookie that marks a browser as the one that started a flow, as the API would have set it over HTTPS.</summary>
    public static string MintFlowBrowserCookie(WebApplicationFactory factory, BrowserFlow flow, Guid flowId)
    {
        var provider = factory.Services.GetRequiredService<IDataProtectionProvider>();
        return $"{SecureFlowCookieName(flow)}={FlowBrowserCookie.CreateToken(provider, flow, flowId)}";
    }

    public static string SecureFlowCookieName(BrowserFlow flow) => flow switch
    {
        BrowserFlow.Signup => AuthConstants.SignupBrowserSecureCookieName,
        BrowserFlow.PasswordReset => AuthConstants.PasswordResetBrowserSecureCookieName,
        BrowserFlow.EmailChange => AuthConstants.EmailChangeBrowserSecureCookieName,
        _ => throw new ArgumentOutOfRangeException(nameof(flow))
    };

    /// <summary>The <c>name=value</c> part of a cookie a response sets, ready to send back in a Cookie header.</summary>
    public static string ReadSetCookie(HttpResponseMessage response, string name)
        => response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(name + "=")).Split(';')[0];

    public static bool SetsCookie(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues("Set-Cookie", out var values) &&
        values.Any(c => c.StartsWith(name + "=") && !c.StartsWith(name + "=;"));

    // A deleted cookie comes back as an empty value with an expiry in the past.
    public static bool DeletesCookie(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues("Set-Cookie", out var values) &&
        values.Any(c => c.StartsWith(name + "=;") && c.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase));

    public static Task<HttpResponseMessage> PostSignupAsync(HttpClient client, string email, string username, string password = Password) =>
        client.PostAsync("/2/account/signup", TestHelper.JsonContent(new
        {
            username,
            password,
            email,
            turnstileResponse = "valid-token"
        }));

    public static Task<HttpResponseMessage> PostActivateAsync(HttpClient client, string code, string? cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/1/account/activate")
        {
            Content = TestHelper.JsonContent(new { code })
        };
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        return client.SendAsync(request);
    }

    public static Task<HttpResponseMessage> GetPendingActivationAsync(HttpClient client, string? cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/1/account/activate");
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        return client.SendAsync(request);
    }

    public static Task<HttpResponseMessage> PostResendAsync(HttpClient client, string? cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/1/account/activate/resend");
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        return client.SendAsync(request);
    }

    /// <param name="client"></param>
    /// <param name="usernameOrEmail"></param>
    /// <param name="password"></param>
    /// <param name="cookie"></param>
    /// <param name="origin">The page a browser would be sending this from. Null for a request no page sent.</param>
    public static Task<HttpResponseMessage> PostLoginAsync(HttpClient client, string usernameOrEmail, string password, string? cookie = null, string? origin = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/2/account/login")
        {
            Content = TestHelper.JsonContent(new
            {
                usernameOrEmail,
                password,
                turnstileResponse = "valid-token"
            })
        };
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        if (origin is not null) request.Headers.Add("Origin", origin);
        return client.SendAsync(request);
    }
}
