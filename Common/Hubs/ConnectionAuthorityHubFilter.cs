using Microsoft.AspNetCore.SignalR;
using OpenShock.Common.ConnectionAuthority;

namespace OpenShock.Common.Hubs;

/// <summary>
/// Keeps an open hub connection from outliving the session, API token or public share it depends on.
/// </summary>
/// <remarks>
/// SignalR authenticates a connection once, when it opens, and then keeps it for as long as the client likes.
/// Without this, logging a session out or revoking, expiring or deactivating an API token would only stop new
/// connections: an open one could keep calling, and whatever calls it already had queued would still run.
/// <para>
/// The deciding and the closing are done by the <see cref="ConnectionAuthorityRegistry"/>, shared with every
/// other kind of long-lived connection. This filter only puts hub connections under it: it registers them, and
/// before a hub method call makes sure the connection was checked within
/// <see cref="ConnectionAuthorityOptions.Interval"/> and since the last change announced for it. A call is
/// refused when that cannot be established. Idle connections are checked by the registry's sweep.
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
        // Kept on the connection and disposed when it disconnects, see HubConnectionAuthority.Untrack.
#pragma warning disable IDISP001
        var handle = _authority.Track(context.Context);
#pragma warning restore IDISP001

        try
        {
            if (handle is not null)
            {
                // The connection was authenticated before it was tracked. A change announced in between found
                // nothing to close, so look once now that announcements can reach it.
                switch (await handle.RefreshAsync())
                {
                    case RefreshResult.Revoked:
                        // Already aborted.
                        return;
                    case RefreshResult.Failed:
                        throw new HubException("Authentication could not be verified");
                }
            }

            await next(context);
        }
        catch
        {
            // SignalR does not call OnDisconnectedAsync when connecting throws.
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
            // Anonymous and not on a public share: nothing was granted that could have been revoked. An
            // authenticated connection is always tracked, so one without a handle cannot be vouched for.
            if (!HubConnectionAuthority.IsAuthenticated(context)) return await next(invocationContext);

            context.Abort();
            throw new HubException("Authentication is no longer valid");
        }

        // Already closed, and this is one of its queued calls still draining.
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

    private static HubException Revoked(ConnectionHandle handle) => new(handle.Subject is SignalRSubject { PublicShare: not null }
        ? "Access to this public share is no longer valid"
        : "Authentication is no longer valid");
}
