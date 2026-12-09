namespace OpenShock.Common.Constants;

public static class Duration
{
    public static readonly TimeSpan AuditRetentionTime = TimeSpan.FromDays(90);

    /// <summary>
    /// How long an object in the avatar bucket is left alone before it can count as orphaned. An upload
    /// writes the object first and points the user at it after, so a new object belongs to nobody for a moment.
    /// </summary>
    public static readonly TimeSpan AvatarOrphanGracePeriod = TimeSpan.FromDays(1);
    public static readonly TimeSpan ShockerControlLogRetentionTime = TimeSpan.FromDays(365);
    
    public static readonly TimeSpan PasswordResetRequestLifetime = TimeSpan.FromHours(1);

    public static readonly TimeSpan EmailChangeRequestLifetime = TimeSpan.FromHours(1);

    public static readonly TimeSpan ActivationResendCooldown = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan ActivationResendWindow = TimeSpan.FromHours(24);

    /// <summary>
    /// How long a mailed activation code is accepted. Long enough for a delayed email to arrive; a newer
    /// mail replaces the code regardless.
    /// </summary>
    public static readonly TimeSpan ActivationCodeLifetime = TimeSpan.FromHours(1);

    /// <summary>
    /// How long a pending signup is kept, and the cookie that lets a browser complete it with it. The same
    /// as <see cref="ActivationResendWindow"/>, so the mail caps cover a signup's whole life.
    /// </summary>
    public static readonly TimeSpan PendingSignupLifetime = ActivationResendWindow;

    /// <summary>
    /// How long a pending signup keeps its username to itself. Long enough to receive and enter the code
    /// without someone else signing up with the same name in the meantime; after that the name is open to
    /// other signups again, and whichever of them is completed first gets it.
    /// </summary>
    public static readonly TimeSpan PendingSignupUsernameReservation = TimeSpan.FromHours(1);

    public static readonly TimeSpan NameChangeCooldown = TimeSpan.FromDays(7);
    
    public static readonly TimeSpan LoginSessionLifetime = TimeSpan.FromDays(30);
    public static readonly TimeSpan LoginSessionExpansionAfter = TimeSpan.FromDays(1);
    
    public static readonly TimeSpan DevicePingInitialDelay = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DevicePingPeriod = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DeviceKeepAliveInitialTimeout = TimeSpan.FromSeconds(65);
    public static readonly TimeSpan DeviceKeepAliveTimeout = TimeSpan.FromSeconds(35);

    public static readonly TimeSpan HubControlMaxQueueAge = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan DeactivatedAccountRetentionTime = TimeSpan.FromDays(14);
}
