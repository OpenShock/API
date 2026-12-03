using System.ComponentModel.DataAnnotations;
using OpenShock.Common.Constants;

namespace OpenShock.API.Models.Requests;

public sealed class PublicShareUnlock
{
    [Required(AllowEmptyStrings = false)]
    [MaxLength(ApiHardLimits.PublicSharePasswordMaxLength)]
    public required string Password { get; init; }
}
