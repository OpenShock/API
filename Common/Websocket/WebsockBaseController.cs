using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Mvc;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Errors;
using OpenShock.Common.Results;
using OpenShock.Common.Utils;
using OpenShock.Internal.Common.Problems;
using OpenShock.Internal.Common.Utils;
using JsonOptions = OpenShock.Common.JsonSerialization.JsonOptions;

namespace OpenShock.Common.Websocket;

/// <summary>
/// Base for json serialized websocket controller, you can override the SendMessageMethod to implement a different serializer
/// </summary>
/// <typeparam name="T"></typeparam>
public abstract class WebsocketBaseController<T> : OpenShockControllerBase, IAsyncDisposable, IDisposable,
    IWebsocketController<T> where T : class
{
    /// <inheritdoc />
    public abstract Guid Id { get; }

    /// <summary>
    /// Logger
    /// </summary>
    protected readonly ILogger<WebsocketBaseController<T>> Logger;

    /// <summary>
    /// When passing a cancellation token, pass this Linked token, it is a Link from ApplicationStopping and Close.
    /// </summary>
    private CancellationTokenSource? _linkedSource;

    protected CancellationToken LinkedToken;
    
    /// <summary>
    /// Channel for multithreading thread safety of the websocket, MessageLoop is the only reader for this channel
    /// </summary>
    protected readonly Channel<QueuedMessage> Channel = System.Threading.Channels.Channel.CreateUnbounded<QueuedMessage>();

    /// <summary>
    /// A message waiting to be sent, <paramref name="Sent"/> is completed with whether it was written to the websocket
    /// </summary>
    /// <param name="Data"></param>
    /// <param name="Sent"></param>
    /// <param name="ExpiresAt">
    /// <see cref="Stopwatch.GetTimestamp"/> after which the message is dropped instead of written, 0 for never.
    /// </param>
    protected readonly record struct QueuedMessage(T Data, TaskCompletionSource<bool>? Sent, long ExpiresAt = 0);

#pragma warning disable IDISP008
    protected WebSocket? WebSocket;
#pragma warning restore IDISP008

    /// <summary>
    /// DI
    /// </summary>
    /// <param name="logger"></param>
    protected WebsocketBaseController(ILogger<WebsocketBaseController<T>> logger)
    {
        Logger = logger;
    }

    /// <inheritdoc />
    [NonAction]
    public ValueTask QueueMessage(T data)
    {
        if (!CanSend())
        {
            Logger.LogDebug("WebSocket is null, abort or closed, not sending message");
            return ValueTask.CompletedTask;
        }
        
        return Channel.Writer.WriteAsync(new QueuedMessage(data, null), LinkedToken);
    }

    /// <summary>
    /// Queue a message that is only worth sending promptly. If the client is so far behind that it has
    /// waited longer than <paramref name="maxQueueAge"/> when its turn comes, it is dropped.
    /// </summary>
    [NonAction]
    public ValueTask QueueMessage(T data, TimeSpan maxQueueAge)
    {
        if (!CanSend())
        {
            Logger.LogDebug("WebSocket is null, abort or closed, not sending message");
            return ValueTask.CompletedTask;
        }

        var expiresAt = Stopwatch.GetTimestamp() + (long)(maxQueueAge.TotalSeconds * Stopwatch.Frequency);
        return Channel.Writer.WriteAsync(new QueuedMessage(data, null, expiresAt), LinkedToken);
    }

    /// <summary>
    /// Queue a message and wait until it has been written to the websocket
    /// </summary>
    /// <param name="data"></param>
    /// <returns>Whether the message was written, false if the websocket closed or failed before sending it</returns>
    [NonAction]
    public async Task<bool> SendMessage(T data)
    {
        if (!CanSend()) return false;

        var sent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await Channel.Writer.WriteAsync(new QueuedMessage(data, sent), LinkedToken);
        }
        catch (Exception e) when (e is ChannelClosedException or OperationCanceledException)
        {
            return false;
        }

        return await sent.Task;
    }

    private bool CanSend() =>
        WebSocket is not (null or { State: WebSocketState.Closed or WebSocketState.CloseSent or WebSocketState.Aborted });

    private bool _disposed;

    /// <inheritdoc />
    [NonAction]
    public virtual void Dispose()
    {
        // ReSharper disable once MethodSupportsCancellation
        DisposeAsync().AsTask().Wait();
    }

    /// <inheritdoc />
    [NonAction]
    public virtual async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        Logger.LogTrace("Disposing websocket controller..");

        await DisposeControllerAsync();
        await UnregisterConnection();

        Channel.Writer.TryComplete();

        WebSocket?.Dispose();
        _linkedSource?.Dispose();

        GC.SuppressFinalize(this);
        Logger.LogTrace("Disposed websocket controller");
    }

    /// <summary>
    /// Dispose function for any inheriting controller
    /// </summary>
    /// <returns></returns>
    [NonAction]
    protected virtual ValueTask DisposeControllerAsync() => ValueTask.CompletedTask;

    /// <summary>
    /// Initial get request to the websocket route - rewrite to websocket connection
    /// </summary>
    [HttpGet]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task Get([FromServices] IHostApplicationLifetime lifetime, CancellationToken cancellationToken)
    {
#pragma warning disable IDISP003
        _linkedSource = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping, cancellationToken);
#pragma warning restore IDISP003
        LinkedToken = _linkedSource.Token;
        
        if (!HttpContext.WebSockets.IsWebSocketRequest)
        {
            await WebsocketError.NonWebsocketRequest.WriteAsJsonAsync(HttpContext, JsonOptions.Default, LinkedToken);
            return;
        }

        var connectionPrecondition = await ConnectionPrecondition();
        if (connectionPrecondition.Value is OpenShockProblem connectionError)
        {
            await connectionError.WriteAsJsonAsync(HttpContext, JsonOptions.Default, LinkedToken);
            return;
        }

        Logger.LogInformation("Opening websocket connection");
        
#pragma warning disable IDISP003
        WebSocket = await HttpContext.WebSockets.AcceptWebSocketAsync();
#pragma warning restore IDISP003

#pragma warning disable CS4014
        OsTask.Run(MessageLoop);
#pragma warning restore CS4014

        await SendInitialData();

        await Logic();
        // Logic ended
        
        await UnregisterConnection();

        // Only send close if the socket is still open, this allows us to close the websocket from inside the logic
        // We send close if the client sent a close message though
        if (WebSocket is { State: WebSocketState.Open or WebSocketState.CloseReceived }) 
        {
            try
            {
                await WebSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Normal closure",
                    LinkedToken);
            }
            catch (TaskCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
            {
                // Ignore, this happens when the application is shutting down
            }
        }
    }

    #region Send Loop

    /// <summary>
    /// Message loop to send out messages in the channel
    /// </summary>
    [NonAction]
    private async Task MessageLoop()
    {
        try
        {
            await foreach (var msg in Channel.Reader.ReadAllAsync(LinkedToken))
            {
                if (msg.ExpiresAt != 0 && Stopwatch.GetTimestamp() > msg.ExpiresAt)
                {
                    Logger.LogDebug("Dropping a message that waited too long in the send queue");
                    msg.Sent?.TrySetResult(false);
                    continue;
                }

                try
                {
                    await SendWebSocketMessage(msg.Data, WebSocket!, LinkedToken);
                    msg.Sent?.TrySetResult(true);
                }
                catch (Exception e)
                {
                    msg.Sent?.TrySetResult(false);
                    Logger.LogError(e, "Error while sending message to client - {Msg}", JsonSerializer.Serialize(msg.Data));
                    await ForceClose(WebSocketCloseStatus.InternalServerError, "Internal server error, error sending message to websocket client");
                    throw;
                }
            }
        }
        finally
        {
            // Nothing is sent anymore, so close the channel to new writes and fail everyone still waiting on theirs
            Channel.Writer.TryComplete();
            while (Channel.Reader.TryRead(out var unsent)) unsent.Sent?.TrySetResult(false);
        }
    }

    /// <summary>
    /// Implementation method for sending the message out to the websocket, you might also wanna apply serialization here
    /// </summary>
    /// <param name="message"></param>
    /// <param name="websocket"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    [NonAction]
    protected virtual Task SendWebSocketMessage(T message, WebSocket websocket, CancellationToken cancellationToken) =>
        JsonWebSocketUtils.SendFullMessage(message, websocket, cancellationToken);

    #endregion

    private readonly CancellationTokenSource _receiveCancellationTokenSource = new();
    
    /// <summary>
    /// Main receiver logic for the websocket
    /// </summary>
    /// <returns></returns>
    [NonAction]
    private async Task Logic()
    {
        using var linkedReceiverToken = CancellationTokenSource.CreateLinkedTokenSource(LinkedToken, _receiveCancellationTokenSource.Token);
        
        while (!linkedReceiverToken.IsCancellationRequested)
        {
            try
            {
                if (WebSocket is null)
                {
                    Logger.LogWarning("WebSocket is null, aborting");
                    return;
                }

                if (WebSocket.State is WebSocketState.CloseReceived or WebSocketState.CloseSent
                    or WebSocketState.Closed)
                {
                    // Client or we sent close message or both, we will close the connection after this
                    return;
                }

                if (WebSocket!.State != WebSocketState.Open)
                {
                    Logger.LogWarning("WebSocket is not open [{State}], aborting", WebSocket.State);
                    WebSocket?.Abort();
                    return;
                }

                var keepReceiving = await HandleReceive(linkedReceiverToken.Token);
                if (!keepReceiving)
                {
                    // HandleReceive returned false, we will close the connection after this
                    Logger.LogDebug("HandleReceive returned false, closing connection");
                    return;
                }

            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (WebSocketException ex) when (ex.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely)
            {
                // When we dont receive a close message from the client, we will get this exception
                WebSocket?.Abort();
                return;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Exception while processing websocket request");
                WebSocket?.Abort();
                return;
            }
        }
    }

    /// <summary>
    /// 
    /// </summary>
    /// <returns>True if you want to continue the receiver loop, false if you want to terminate</returns>
    [NonAction]
    protected abstract Task<bool> HandleReceive(CancellationToken cancellationToken);
    
    [NonAction]
    protected async Task ForceClose(WebSocketCloseStatus closeStatus, string? statusDescription)
    {
        try
        {
            // Send the close frame before stopping the receive loop. Cancelling a pending receive aborts the
            // socket, and an aborted socket can no longer send, so the client would never see the status.
            if (WebSocket is { State: WebSocketState.CloseReceived or WebSocketState.Open })
            {
                await WebSocket.CloseOutputAsync(closeStatus, statusDescription, LinkedToken);
            }
        }
        finally
        {
            await _receiveCancellationTokenSource.CancelAsync();
        }
    }

    /// <summary>
    /// Closes the socket because the connection authority revoked the connection. Does nothing if the socket has
    /// not been accepted yet. In that case the code that is still setting the connection up refuses or closes it.
    /// </summary>
    /// <param name="reason">
    /// <see cref="RevokeReason.AccessLost"/> closes with a policy violation status and
    /// <paramref name="accessLostDescription"/>. <see cref="RevokeReason.CouldNotVerify"/> closes with an internal
    /// server error status, which tells the client that its credentials were not rejected and it may reconnect.
    /// </param>
    /// <param name="accessLostDescription">The close description for <see cref="RevokeReason.AccessLost"/>.</param>
    [NonAction]
    protected Task CloseRevoked(RevokeReason reason, string accessLostDescription)
    {
        if (WebSocket is null) return Task.CompletedTask;

        return reason == RevokeReason.AccessLost
            ? ForceClose(WebSocketCloseStatus.PolicyViolation, accessLostDescription)
            : ForceClose(WebSocketCloseStatus.InternalServerError, "Access could not be verified, reconnect");
    }

    /// <summary>
    /// Send initial data to the client
    /// </summary>
    /// <returns></returns>
    [NonAction]
    protected virtual Task SendInitialData() => Task.CompletedTask;

    /// <summary>
    /// Action when the websocket connection is finished or disposed
    /// </summary>
    [NonAction]
    protected virtual Task UnregisterConnection() => Task.CompletedTask;

    /// <summary>
    /// Action when the websocket connection is destroyed to unregister the connection to a websocket manager
    /// </summary>
    [NonAction]
    protected virtual Task<SuccessOrProblem> ConnectionPrecondition() =>
        Task.FromResult<SuccessOrProblem>(new Success());
}
