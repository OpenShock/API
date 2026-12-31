using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.Common.Services;

// Constructed from authenticated credentials only. A public share always narrows access,
// including when its visitor is signed in or is the owner.
public sealed class ControlActor
{
    private ControlActor(Guid? userId, Guid? shareId, Guid? tokenId, TokenGrant? token)
    {
        UserId = userId;
        PublicShareId = shareId;
        TokenId = tokenId;
        Token = token;
    }

    public Guid? UserId { get; }
    public Guid? PublicShareId { get; }
    public Guid? TokenId { get; }
    public TokenGrant? Token { get; }

    public static ControlActor Session(Guid userId) => new(userId, null, null, null);
    public static ControlActor FromToken(ApiToken token) => new(token.UserId, null, token.Id, TokenGrant.From(token));

    public static ControlActor? FromConnection(ConnectionHandle? handle)
    {
        if (handle?.Subject is not SignalRSubject subject || handle.Grant is not { } grant ||
            grant.IsExpired(DateTime.UtcNow)) return null;

        var shareId = subject.PublicShare?.PublicShareId;
        return (subject.Credential, grant.Token) switch
        {
            (ApiTokenCredential token, { } scope) => new(token.UserId, shareId, token.TokenId, scope),
            (SessionCredential session, null) => new(session.UserId, shareId, null, null),
            (null, null) when shareId.HasValue => new(null, shareId, null, null),
            _ => null
        };
    }

    internal ControlLogSender LogSender(ControlDisplay display)
    {
        var items = new Dictionary<string, object>();
        if (PublicShareId is Guid share) items[ControlLogAdditionalItem.PublicShareId] = share;
        if (TokenId is Guid token) items[ControlLogAdditionalItem.ApiTokenId] = token.ToString();
        return new ControlLogSender
        {
            Id = UserId ?? Guid.Empty, Image = display.Image, Name = display.Name, CustomName = display.CustomName,
            ConnectionId = display.ConnectionId, AdditionalItems = items
        };
    }
}

public sealed record ControlDisplay(string Name, Uri Image, string ConnectionId, string? CustomName);
