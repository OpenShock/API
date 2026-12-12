namespace OpenShock.API.Controller.Admin.DTOs;

public sealed class RateLimitFlagDto
{
    public required Guid Id { get; init; }

    public required Guid UserId { get; init; }

    public required string UserName { get; init; }

    public required string UserEmail { get; init; }

    /// <summary>Requests refused for being too many, counted since the flag was raised.</summary>
    public required int ViolationCount { get; init; }

    /// <summary>The endpoints those requests went to, as method and route.</summary>
    public required IReadOnlyList<string> Endpoints { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset LastViolationAt { get; init; }
}
