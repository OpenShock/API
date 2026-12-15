using System.Net;
using OpenShock.Common.Validation;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.Common.Errors;

public static class AccountError
{
    public static OpenShockProblem UsernameTaken => new OpenShockProblem("Account.Username.Taken",
        "This username is already in use", HttpStatusCode.Conflict);

    public static OpenShockProblem UsernameInvalid(UsernameError usernameError) => new OpenShockProblem(
        "Account.Username.Invalid",
        "This username is invalid", HttpStatusCode.BadRequest)
    {
        Extensions = new Dictionary<string, object?>
        {
            { "usernameError", usernameError }
        }
    };

    public static OpenShockProblem PasswordChangeInvalidPassword => new OpenShockProblem(
        "Account.Password.OldPasswordInvalid", "The old password is invalid", HttpStatusCode.Forbidden);
    
    public static OpenShockProblem UsernameRecentlyChanged => new OpenShockProblem(
        "Account.Username.RecentlyChanged", "You have recently changed your username. You can only change your username every 7 days", HttpStatusCode.Forbidden);

    public static OpenShockProblem AccountNotActivated => new OpenShockProblem("Account.AccountNotActivated", "Your account has not been activated", HttpStatusCode.Unauthorized);
    public static OpenShockProblem AccountActivationResendUnavailable => new OpenShockProblem("Account.Activation.ResendUnavailable", "No activation code can be resent from this browser", HttpStatusCode.BadRequest);
    public static OpenShockProblem AccountActivationResendTooMany => new OpenShockProblem("Account.Activation.ResendTooMany", "Too many activation emails have been requested. Please try again later", HttpStatusCode.TooManyRequests);
    public static OpenShockProblem AccountActivationNotFound => new OpenShockProblem("Account.Activation.NotFound", "This browser has no signup waiting to be activated. Sign up again, or sign in with what you signed up with", HttpStatusCode.BadRequest);
    public static OpenShockProblem AccountActivationCodeInvalid(int attemptsRemaining) => new OpenShockProblem(
        "Account.Activation.CodeInvalid", "The activation code is not correct", HttpStatusCode.BadRequest)
    {
        Extensions = new Dictionary<string, object?>
        {
            { "attemptsRemaining", attemptsRemaining }
        }
    };
    public static OpenShockProblem AccountActivationCodeExpired => new OpenShockProblem("Account.Activation.CodeExpired", "The activation code has expired or was entered wrong too often. Request a new one", HttpStatusCode.BadRequest);
    public static OpenShockProblem AccountDeactivated => new OpenShockProblem("Account.Deactivated", "Your account has been deactivated", HttpStatusCode.Unauthorized);

    public static OpenShockProblem AccountOAuthOnly => new OpenShockProblem("Account.OAuthOnly", "This account is only accessible via OAuth", HttpStatusCode.Unauthorized);

    public static OpenShockProblem PasswordNotSet => new OpenShockProblem("Account.Password.NotSet",
        "This account has no password set. Set one through the password reset flow (POST /2/account/password-reset) instead.", HttpStatusCode.Conflict);

    public static OpenShockProblem EmailChangeAlreadyInUse => new OpenShockProblem("Account.Email.AlreadyInUse",
        "This email address is already in use", HttpStatusCode.Conflict);

    public static OpenShockProblem EmailChangeUnchanged => new OpenShockProblem("Account.Email.Unchanged",
        "The new email address is the same as the current one", HttpStatusCode.BadRequest);

    public static OpenShockProblem EmailChangeTooMany => new OpenShockProblem("Account.Email.TooManyRequests",
        "You have too many pending email change requests", HttpStatusCode.TooManyRequests);

    public static OpenShockProblem EmailChangeNotFound => new OpenShockProblem("Account.Email.VerifyNotFound",
        "There is no pending email change request. It may have expired, been replaced or already been confirmed", HttpStatusCode.BadRequest);

    public static OpenShockProblem EmailChangeCodeInvalid => new OpenShockProblem("Account.Email.CodeInvalid",
        "The code is not correct, or it was entered wrong too often. Request the change again if this keeps happening", HttpStatusCode.BadRequest);
}
