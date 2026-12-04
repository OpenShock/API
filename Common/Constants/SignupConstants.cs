namespace OpenShock.Common.Constants;

/// <summary>
/// Counts that bound a pending signup. How long things last is in <see cref="Duration"/>.
/// </summary>
public static class SignupConstants
{
    /// <summary>Wrong codes a signup may enter before the mailed code stops working and a new one must be requested.</summary>
    public const int CodeMaxAttempts = 5;

    /// <summary>Most activation emails one signup, and one address, is sent per <see cref="Duration.ActivationResendWindow"/>.</summary>
    public const int MaxActivationEmailsPerWindow = 5;

    /// <summary>Most pending signups a sign-in looks at when no account matches what was typed.</summary>
    public const int MaxPendingSignupsCheckedOnLogin = 5;
}
