using System.Net;
using System.Text.Json.Serialization;
using OpenShock.Common.JsonSerialization;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.API.Controller.Admin.DTOs;

public sealed class AdminUserRefDto
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string Email { get; init; }
}

public sealed class AdminHubRefDto
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required DateTime CreatedAt { get; init; }
}

public sealed class AdminShockerRefDto
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required ShockerModelType Model { get; init; }
    public required ushort RfId { get; init; }
    public required bool IsPaused { get; init; }
    public required DateTime CreatedAt { get; init; }
}

/// <summary>Live connection details of a hub that is currently online.</summary>
public sealed class AdminHubOnlineDto
{
    public required string Gateway { get; init; }

    [JsonConverter(typeof(SemVersionJsonConverter))]
    public required SemVersion FirmwareVersion { get; init; }

    public required DateTimeOffset ConnectedAt { get; init; }
    public required DateTimeOffset BootedAt { get; init; }
    public required string? UserAgent { get; init; }
    public required ushort? LatencyMs { get; init; }
    public required int? Rssi { get; init; }
    public required string? Country { get; init; }
    public required IPAddress? Ip { get; init; }
    public required long? Asn { get; init; }
    public required string? AsnOrg { get; init; }
}

public sealed class AdminHubDto
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required AdminUserRefDto Owner { get; init; }
    public required AdminShockerRefDto[] Shockers { get; init; }

    /// <summary>Null while the hub is offline.</summary>
    public required AdminHubOnlineDto? Online { get; init; }
}

public sealed class AdminShockerDto
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required ShockerModelType Model { get; init; }
    public required ushort RfId { get; init; }
    public required bool IsPaused { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required AdminHubRefDto Hub { get; init; }
    public required AdminUserRefDto Owner { get; init; }
}

public enum AdminResolvedIdType
{
    User,
    Hub,
    Shocker,
    ApiToken,
    PublicShare,
    UserShareInvite,
    ShockerShareCode,
}

/// <summary>What an id turned out to be, and the ids and account it leads to.</summary>
public sealed class AdminResolvedIdDto
{
    public required Guid Id { get; init; }
    public required AdminResolvedIdType Type { get; init; }

    /// <summary>The name of the thing itself. Null for kinds without one (share invites and share codes).</summary>
    public required string? DisplayName { get; init; }

    /// <summary>The account the id belongs to.</summary>
    public required Guid UserId { get; init; }

    public required string UserName { get; init; }
    public required string UserEmail { get; init; }

    /// <summary>Set when the id is a hub or something attached to one.</summary>
    public required Guid? HubId { get; init; }

    /// <summary>Set when the id is a shocker or something attached to one.</summary>
    public required Guid? ShockerId { get; init; }
}
