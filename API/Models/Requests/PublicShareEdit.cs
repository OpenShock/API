using System.ComponentModel.DataAnnotations;
using OpenShock.Common.Constants;
using OpenShock.Internal.Common.Constants;

namespace OpenShock.API.Models.Requests;

/// <summary>
/// Replaces all editable fields of a public share, null clears the expiry or slug.
/// </summary>
public sealed class PublicShareEdit
{
    [Required(AllowEmptyStrings = false)]
    [StringLength(HardLimits.PublicShareNameMaxLength, MinimumLength = HardLimits.PublicShareNameMinLength)]
    public required string Name { get; init; }

    public required DateTime? ExpiresOn { get; init; }

    [StringLength(ApiHardLimits.PublicShareSlugMaxLength, MinimumLength = ApiHardLimits.PublicShareSlugMinLength)]
    public required string? Slug { get; init; }
}
