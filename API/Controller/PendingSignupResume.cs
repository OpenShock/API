using OpenShock.API.Services.Signup;
using OpenShock.Common.Authentication;

namespace OpenShock.API.Controller;

internal static class PendingSignupResume
{
    /// <summary>
    /// Lets this browser hold a pending signup from now on, so it can enter the signup's code, and mails a
    /// new code unless the last one still works (rate limited inside the service). Only call this for a
    /// caller who just proved they hold the credential the signup carries.
    /// </summary>
    /// <remarks>
    /// The mail is best effort: a failed resend is logged and must not change what the caller answers,
    /// which is the same whether or not a mail went out.
    /// </remarks>
    public static async Task ResumePendingSignupAsync(this HttpContext context, ISignupService signups, Guid pendingSignupId, ILogger logger, CancellationToken cancellationToken)
    {
        SignupBrowserCookie.Set(context, pendingSignupId);

        try
        {
            await signups.ResendActivationCodeAsync(pendingSignupId, onlyIfNoUsableCode: true, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to resend activation code for pending signup {PendingSignupId}", pendingSignupId);
        }
    }
}
