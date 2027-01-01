using System.ComponentModel.DataAnnotations;
using OpenShock.Common.Constants;

namespace OpenShock.API.Models.Requests;

/// <summary>
/// Creates a dashboard, or replaces all of its fields.
/// </summary>
public sealed class DashboardRequest
{
    /// <summary>
    /// Display name, surrounding whitespace is trimmed.
    /// </summary>
    [Required(AllowEmptyStrings = false)]
    [StringLength(ApiHardLimits.DashboardNameMaxLength, MinimumLength = 1)]
    public required string Name { get; init; }

    /// <summary>
    /// Layout as a serialized JSON object. Opaque to the server, which does not preserve its formatting or key order.
    /// </summary>
    [Required(AllowEmptyStrings = false)]
    [StringLength(ApiHardLimits.DashboardLayoutMaxLength)]
    public required string Layout { get; init; }
}
