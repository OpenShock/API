using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using OpenShock.Common.Extensions;
using OpenShock.Common.Models;
using OpenShock.Common.Models.WebSocket.User;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Services;
using OpenShock.Common.Services.PublicShareAccess;
using OpenShock.Common.Services.Session;
using OpenShock.Common.Utils;
using OpenShock.Internal.Common.Constants;

namespace OpenShock.Common.Hubs;

public sealed class PublicShareHub : Hub<IPublicShareHub>
{
    private readonly OpenShockContext _db;
    private readonly ISessionService _sessionService;
    private readonly IControlSender _controlSender;
    private readonly HubConnectionAuthority _connectionAuthority;
    private readonly IPublicShareAccessService _publicShareAccess;
    private readonly ILogger<PublicShareHub> _logger;
    /// <summary>Query parameter carrying the unlock token of a password-protected share.</summary>
    public const string UnlockTokenQueryName = "unlockToken";

    public PublicShareHub(OpenShockContext db, ISessionService sessionService, IControlSender controlSender,
        HubConnectionAuthority connectionAuthority, IPublicShareAccessService publicShareAccess, ILogger<PublicShareHub> logger)
    {
        _connectionAuthority = connectionAuthority;
        _publicShareAccess = publicShareAccess;
        _db = db;
        _sessionService = sessionService;
        _controlSender = controlSender;
        _logger = logger;
    }

    public override async Task OnConnectedAsync()
    {
        var httpContext = Context.GetHttpContext();
        if (httpContext?.GetRouteValue("Id") is not string param || !Guid.TryParse(param, out var id))
        {
            _logger.LogDebug("Aborting connection... id not found");
            Context.Abort();
            return;
        }
        
        BasicUserInfo? user = null;

        if (httpContext.TryGetUserSessionToken(out var sessionToken))
        {
            user = await SessionAuth(sessionToken);
            if (user is null)
            {
                _logger.LogDebug("Connection tried authentication with invalid user session cookie, terminating connection...");
                Context.Abort();
                return;
            }
        }

        var share = await _db.PublicShares
            .Where(x => x.Id == id)
            .OpenToVisitors(DateTime.UtcNow)
            .Select(x => new { x.OwnerId, HasPassword = x.PasswordHash != null, x.PasswordStamp })
            .FirstOrDefaultAsync();
        if (share is null)
        {
            _logger.LogDebug("Aborting connection... public share not found");
            Context.Abort();
            return;
        }

        if (share.HasPassword && user?.Id != share.OwnerId)
        {
            var unlockToken = httpContext.Request.Query[UnlockTokenQueryName].FirstOrDefault();
            var unlocked = false;
            if (share.PasswordStamp is Guid stamp)
            {
                unlocked = _publicShareAccess.IsTokenValid(id, stamp, unlockToken);
            }

            if (!unlocked)
            {
                _logger.LogDebug("Aborting connection... public share is password protected and was not unlocked");
                Context.Abort();
                return;
            }
        }
        
        // TODO: Add token auth

        var customName = httpContext.Request.Query["name"].FirstOrDefault();

        if (user is null && customName is null)
        {
            _logger.LogDebug("customName was not set nor was the user authenticated, terminating connection...");
            Context.Abort();
            return;
        }

        if (customName is { Length: > HardLimits.UsernameMaxLength })
        {
            _logger.LogDebug("Custom name is too long, terminating connection...");
            Context.Abort();
            return;
        }

        Context.Items[PublicShareCustomData] = user is null
            ? new ControlDisplay("Guest", UserImageUrls.GuestImageUrl, Context.ConnectionId, customName)
            : new ControlDisplay(user.Name, user.Image, Context.ConnectionId, null);
        // Closed when the share's password is set or changed, the share is deleted or its owner deactivated. Left unvalidated so the
        // first call checks the share again, covering a change made since it was read above.
        _connectionAuthority.AttachPublicShare(Context, id, share.OwnerId, share.PasswordStamp);

        await Groups.AddToGroupAsync(Context.ConnectionId, GroupName(id));
        await Clients.Caller.Welcome(user is null ? AuthType.Guest : AuthType.Authenticated);
    }

    public Task Control(IReadOnlyList<Control> shocks)
    {
        var actor = ControlActor.FromConnection(HubConnectionAuthority.Get(Context));
        if (actor?.PublicShareId is null || Context.Items[PublicShareCustomData] is not ControlDisplay display)
            return Task.CompletedTask;
        return _controlSender.ExecuteAsync(actor, shocks, display, Context.ConnectionAborted);
    }

    public static string GroupName(Guid publicShareId) => $"share-link-{publicShareId}";

    private const string PublicShareCustomData = "ShareLinkCustomData";

    private async Task<BasicUserInfo?> SessionAuth(string sessionToken)
    {
        var session = await _sessionService.GetSessionByTokenAsync(sessionToken);
        if (session is null) return null;
        
        return await _db.Users.Select(x => new BasicUserInfo
        {
            Id = x.Id,
            Image = x.GetImageUrl(),
            Name = x.Name
        }).FirstAsync(user => user.Id == session.UserId);
    }

    public enum AuthType
    {
        Authenticated,
        Guest
    }
}
