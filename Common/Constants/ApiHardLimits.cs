namespace OpenShock.Common.Constants;

/// <summary>
/// Backend-API-specific hard limits. Shared limits live in
/// <see cref="OpenShock.Internal.Common.Constants.HardLimits"/> (OpenShock.Internal.Common package).
/// </summary>
public static class ApiHardLimits
{
    public const int EmailProviderDomainMaxLength = 255;

    public const int ApiKeyNameMaxLength = 64;
    public const int ApiKeyMaxPermissions = 256;

    public const int HubTokenMaxLength = 256;

    public const int OtaUpdateMessageMaxLength = 128;

    public const int PasswordHashMaxLength = 100;

    public const int EmailOutboxLastErrorMaxLength = 1024;
    public const int EmailOutboxCoalesceKeyMaxLength = 128;

    public const int UserEmailChangeSecretMaxLength = 128;
    public const int PasswordResetSecretMaxLength = 100;
    public const int AuditReasonMaxLength = 512;

    public const int ConfigurationNameMaxLength = 64;
    public const int ConfigurationDescriptionMaxLength = 255;
    public const int ConfigurationValueMaxLength = 4096;

    public const int OAuthProviderKeyMaxLength = 16;
    public const int OAuthExternalIdMaxLength = 255;
    public const int OAuthDisplayNameMaxLength = 64;

    public const int DiscordWebhookNameMaxLength = 64;
    public const int DiscordWebhookTokenMaxLength = 255;

    public const int MaxPublicSharesPerUser = 500;
    public const int MaxUserSharesPerShocker = 100;

    public const int PublicShareSlugMinLength = 2;
    public const int PublicShareSlugMaxLength = 32;
    public const int PublicSharePasswordMinLength = 4;
    public const int PublicSharePasswordMaxLength = 128;

    public const int UserProfilePronounsMaxLength = 32;
    public const int UserProfileBioMaxLength = 1000;
    public const int UserProfileMaxSocials = 10;
    public const int UserProfileSocialValueMaxLength = 256;

    /// <summary>Most bytes an image uploaded as an avatar may have.</summary>
    public const int AvatarUploadMaxBytes = 10 * 1024 * 1024;
    /// <summary>Most pixels per side an image uploaded as an avatar may have.</summary>
    public const int AvatarUploadMaxDimension = 4096;
    /// <summary>Side length in pixels of the square an avatar is stored as. Smaller uploads are not enlarged.</summary>
    public const int AvatarSize = 512;
    /// <summary>The same for an animated avatar, which is far larger per pixel.</summary>
    public const int AvatarAnimatedSize = 256;

    public const int MaxDashboardsPerUser = 25;
    public const int DashboardNameMaxLength = 64;
    public const int DashboardLayoutMaxLength = 65536;

    public const int MaxTurnstileResponseTokenLength = 2048; // https://developers.cloudflare.com/turnstile/get-started/server-side-validation/

    // Don't allow any firmware prior to 2024.
    // Ridiculous edgecase: environment reports year at or prior to 2024, revert to 10 year limit just to be on the safe side
    public static readonly TimeSpan FirmwareMaxUptime = DateTime.UtcNow.Year <= 2024 ?
        TimeSpan.FromDays(365 * 10) :
        DateTime.UtcNow - new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
}
