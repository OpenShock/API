using Microsoft.AspNetCore.SignalR;
using OpenShock.Common.ConnectionAuthority;

namespace OpenShock.Common.Hubs;

/// <summary>
/// Connects SignalR hub connections to the <see cref="ConnectionAuthorityRegistry"/>, so that a connection is
/// closed when its session, API token or public share is revoked.
/// </summary>
/// <remarks>
/// <para>
/// SignalR authenticates a connection once, when it opens. Without this filter, logging out or revoking an API
/// token would only stop new connections. An open connection could keep calling hub methods, and calls it had
/// already queued would still run.
/// </para>
/// <para>
/// The registry decides whether a connection has access and closes it. This filter does two things: it
/// registers each connection when it opens, and before every hub method call it makes sure the connection's
/// grant is not stale and was checked within <see cref="ConnectionAuthorityOptions.Interval"/>. If that check
/// fails, the call is refused. Idle connections are covered by the registry's sweep.
/// </para>
/// </remarks>
public sealed class ConnectionAuthorityHubFilter : IHubFilter
{
    private readonly HubConnectionAuthority _authority;

    public ConnectionAuthorityHubFilter(HubConnectionAuthority authority)
    {
        _authority = authority;
    }

    /// <inheritdoc />
    public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        // The handle is stored on the connection and disposed in HubConnectionAuthority.Untrack when it disconnects.
#pragma warning disable IDISP001
        var handle = _authority.Track(context.Context);
#pragma warning restore IDISP001

        try
        {
            if (handle is not null)
            {
                // Check once now. The connection authenticated before it was tracked, so a change in between did not
                // reach it.
                switch (await handle.RefreshAsync())
                {
                    case RefreshResult.Revoked:
                        // The registry has already aborted the connection.
                        return;
                    case RefreshResult.Failed:
                        throw new HubException("Authentication could not be verified");
                }
            }

            await next(context);
        }
        catch
        {
            // Untrack here, because SignalR does not call OnDisconnectedAsync when OnConnectedAsync throws.
            HubConnectionAuthority.Untrack(context.Context);
            throw;
        }
    }

    /// <inheritdoc />
    public Task OnDisconnectedAsync(HubLifetimeContext context, Exception? exception, Func<HubLifetimeContext, Exception?, Task> next)
    {
        HubConnectionAuthority.Untrack(context.Context);
        return next(context, exception);
    }

    /// <inheritdoc />
    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocationContext, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        var context = invocationContext.Context;
        var handle = HubConnectionAuthority.Get(context);

        if (handle is null)
        {
            // No handle and not authenticated: an anonymous connection that is not on a public share. It has no access
            // that could be revoked, so let the call through. An authenticated connection always has a handle, so
            // one without is refused below.
            if (!HubConnectionAuthority.IsAuthenticated(context)) return await next(invocationContext);

            context.Abort();
            throw new HubException("Authentication is no longer valid");
        }

        // The connection was revoked and aborted. This is a call that was still queued on it.
        if (handle.IsRevoked)
        {
            context.Abort();
            throw Revoked(handle);
        }

        switch (await handle.EnsureFreshAsync(_authority.Interval))
        {
            case RefreshResult.Revoked:
                context.Abort();
                throw Revoked(handle);
            case RefreshResult.Failed:
                throw new HubException("Authentication could not be verified");
        }

        return await next(invocationContext);
    }

    private static HubException Revoked(ConnectionHandle handle) => new(handle switch
    {
        // The connection was closed without its credentials being rejected, so the client may reconnect.
        { RevokeReason: RevokeReason.CouldNotVerify } => "Authentication could not be verified",
        { Subject: SignalRSubject { PublicShare: not null } } => "Access to this public share is no longer valid",
        _ => "Authentication is no longer valid"
    });
}
