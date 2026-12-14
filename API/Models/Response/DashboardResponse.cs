using OpenShock.Common.OpenShockDb;

namespace OpenShock.API.Models.Response;

public sealed class DashboardResponse
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }

    /// <summary>
    /// Layout as a serialized JSON object.
    /// </summary>
    public required string Layout { get; init; }

    public required DateTime CreatedAt { get; init; }
    public required DateTime UpdatedAt { get; init; }

    public static DashboardResponse GetFromEf(Dashboard x) => new()
    {
        Id = x.Id,
        Name = x.Name,
        Layout = x.Layout,
        CreatedAt = x.CreatedAt,
        UpdatedAt = x.UpdatedAt
    };
}
