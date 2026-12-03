using System.ComponentModel.DataAnnotations;
using OpenShock.Common.Constants;

namespace OpenShock.API.Models.Requests;

public sealed class PublicShareUnlock
{
    // Whitespace is allowed: share passwords may consist of spaces.
    [Required(AllowEmptyStrings = true)]
    [StringLength(ApiHardLimits.PublicSharePasswordMaxLength, MinimumLength = 1)]
    public required string Password { get; init; }
}
