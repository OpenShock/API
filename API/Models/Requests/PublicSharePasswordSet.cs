using System.ComponentModel.DataAnnotations;
using OpenShock.Common.Constants;

namespace OpenShock.API.Models.Requests;

public sealed class PublicSharePasswordSet
{
    /// <summary>
    /// The new password, or null to remove it. Setting or changing it disconnects everyone currently using the share.
    /// </summary>
    [StringLength(ApiHardLimits.PublicSharePasswordMaxLength, MinimumLength = ApiHardLimits.PublicSharePasswordMinLength)]
    public required string? Password { get; init; }
}
