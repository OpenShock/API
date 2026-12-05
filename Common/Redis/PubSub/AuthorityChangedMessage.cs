using MessagePack;
using OpenShock.Common.ConnectionAuthority;

namespace OpenShock.Common.Redis.PubSub;

/// <summary>
/// An <see cref="AuthorityChange"/> as it travels over Redis. Names what changed and nothing more: receivers look
/// up the current state themselves.
/// </summary>
[MessagePackObject]
public sealed class AuthorityChangedMessage
{
    [Key(0)] public required AuthorityChangeKind Kind { get; init; }
    [Key(1)] public required Guid Id { get; init; }
    [Key(2)] public string? SessionId { get; init; }

    public static AuthorityChangedMessage From(AuthorityChange change) => new()
    {
        Kind = change.Kind,
        Id = change.Id,
        SessionId = change.SessionId
    };

    public AuthorityChange ToChange() => new(Kind, Id, SessionId);
}
