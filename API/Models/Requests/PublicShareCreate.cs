using System.ComponentModel.DataAnnotations;
using OpenShock.Common.Constants;
using OpenShock.Internal.Common.Constants;

namespace OpenShock.API.Models.Requests;

public sealed class PublicShareCreate
{
    [Required(AllowEmptyStrings = false)]
    [StringLength(HardLimits.PublicShareNameMaxLength, MinimumLength = HardLimits.PublicShareNameMinLength)]
    public required string Name { get; init; }
    public DateTime? ExpiresOn { get; init; } = null;

    /// <summary>
    /// Custom URL segment, reachable at /u/{username}/{slug}. Unique per owner.
    /// </summary>
    [StringLength(ApiHardLimits.PublicShareSlugMaxLength, MinimumLength = ApiHardLimits.PublicShareSlugMinLength)]
    public string? Slug { get; init; } = null;

    /// <summary>
    /// Optional password visitors must enter before they can see or control the shockers.
    /// </summary>
    [StringLength(ApiHardLimits.PublicSharePasswordMaxLength, MinimumLength = ApiHardLimits.PublicSharePasswordMinLength)]
    public string? Password { get; init; } = null;
}
