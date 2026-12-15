using System.Net;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.Common.Errors;

public static class PasswordResetError
{
    public static OpenShockProblem PasswordResetNotFound => new("PasswordReset.NotFound", "No password reset was named, and this browser has not asked for one", HttpStatusCode.NotFound);
    public static OpenShockProblem PasswordResetCodeInvalid => new("PasswordReset.CodeInvalid", "The code is not correct, or it has expired or was entered wrong too often. Ask for a new reset if this keeps happening", HttpStatusCode.BadRequest);
}
