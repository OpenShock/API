using System.ComponentModel.DataAnnotations;
using OpenShock.Common.Constants;
using OpenShock.Common.Models;

namespace OpenShock.API.Models.Requests;

public sealed class UserProfileUpdate
{
    public required bool IsPublic { get; init; }

    [StringLength(ApiHardLimits.UserProfilePronounsMaxLength)]
    public string? Pronouns { get; init; }

    [StringLength(ApiHardLimits.UserProfileBioMaxLength)]
    public string? Bio { get; init; }

    [MaxLength(ApiHardLimits.UserProfileMaxSocials)]
    public UserProfileSocial[] Socials { get; init; } = [];

    /// <summary>
    /// Public share shown on the profile page, must be one of your own unexpired public shares.
    /// </summary>
    public Guid? DefaultPublicShareId { get; init; }
}
