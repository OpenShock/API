using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication;
using OpenShock.Common.Constants;
using OpenShock.Common.Models;
using OpenShock.LiveControlGateway.LifetimeManager;
using OpenShock.LiveControlGateway.Mappers;
using OpenShock.LiveControlGateway.Options;
using OpenShock.Serialization.Gateway;
using OpenShock.Serialization.Types;

namespace OpenShock.LiveControlGateway.Controllers;

/// <summary>
/// Communication with the hubs aka ESP-32 microcontrollers
/// </summary>
[ApiController]
[Route("/{version:apiVersion}/ws/hub")]
[ApiVersion(2)]
[Authorize(AuthenticationSchemes = OpenShockAuthSchemes.HubToken)]
public sealed class HubV2Controller : HubControllerBase<HubToGatewayMessage, GatewayToHubMessage>
{
    private readonly Timer _pingTimer;
    private long _pingTimestamp = Stopwatch.GetTimestamp();
    private ushort _latencyMs;

    /// <summary>
    /// DI
    /// </summary>
    /// <param name="hubLifetimeManager"></param>
    /// <param name="serviceProvider"></param>
    /// <param name="options"></param>
    /// <param name="logger"></param>
    public HubV2Controller(
        HubLifetimeManager hubLifetimeManager,
        IServiceProvider serviceProvider,
        LcgOptions options,
        ILogger<HubV2Controller> logger
        )
        : base(HubToGatewayMessage.Serializer, GatewayToHubMessage.Serializer, hubLifetimeManager, serviceProvider, options, logger)
    {
        _pingTimer = new Timer(PingTimerElapsed, null, Duration.DevicePingInitialDelay, Duration.DevicePingPeriod);
    }

    private async void PingTimerElapsed(object? state)
    {
        try
        {
            _pingTimestamp = Stopwatch.GetTimestamp();
            await QueueMessage(new GatewayToHubMessage
            {
                Payload = new GatewayToHubMessagePayload(new Ping
                {
                    UnixUtcTime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                })
            });
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Error while sending ping message to hub [{HubId}]", CurrentHubId);
        }
    }

    /// <inheritdoc />
    protected override async Task<bool> Handle(HubToGatewayMessage data, CancellationToken cancellationToken)
    {
        var payload = data.Payload;

        Logger.LogTrace("Received payload [{Kind}] from hub [{HubId}]", payload.Kind, CurrentHubId);
        switch (payload.Kind)
        {
            case HubToGatewayMessagePayload.ItemKind.Pong:
                
                // Received pong without sending ping, this could be abusing the pong endpoint.
                if (_pingTimestamp == 0)
                {
                    // TODO: Kick or warn client.
                    return false;
                }
                
                _latencyMs = (ushort)Math.Min(Stopwatch.GetElapsedTime(_pingTimestamp).TotalMilliseconds, ushort.MaxValue); // If someone has a ping higher than 65 seconds, they are messing with us. Cap it to 65 seconds
                _pingTimestamp = 0;
                var markedOnline = await SelfOnline(payload.Pong.Uptime, _latencyMs, payload.Pong.Rssi);
                if (!markedOnline)
                {
                    return false;
                }
                break;

            case HubToGatewayMessagePayload.ItemKind.OtaUpdateStarted:
                var started = payload.OtaUpdateStarted;
                await HandleOta(new OtaEvent.Started(started.UpdateId, SemVersion.FromFbs(started.Version!)), cancellationToken);
                break;
            case HubToGatewayMessagePayload.ItemKind.OtaUpdateProgress:
                var progress = payload.OtaUpdateProgress;
                await HandleOta(new OtaEvent.Progress(progress.UpdateId, progress.Task, progress.Progress), cancellationToken);
                break;
            case HubToGatewayMessagePayload.ItemKind.OtaUpdateFailed:
                var failed = payload.OtaUpdateFailed;
                await HandleOta(new OtaEvent.Failed(failed.UpdateId, failed.Fatal, failed.Message!), cancellationToken);
                break;
            case HubToGatewayMessagePayload.ItemKind.BootStatus:
                await HandleOta(new OtaEvent.Boot(payload.BootStatus.OtaUpdateId, payload.BootStatus.BootType), cancellationToken);
                break;

            case HubToGatewayMessagePayload.ItemKind.NONE:
            default:
                Logger.LogWarning("Payload kind not defined [{Kind}]", payload.Kind);
                return false;
        }

        return true;
    }

    protected override GatewayToHubMessage ControlMessage(List<HubCommand> controlCommands)
        => new()
        {
            Payload = new GatewayToHubMessagePayload(new ShockerCommandList
            {
                Commands = controlCommands.ConvertAll(FbsMapper.ToFbsShockerCommand)
            })
        };

    /// <inheritdoc />
    public override ValueTask CaptivePortal(bool enable)
        => QueueMessage(new GatewayToHubMessage
        {
            Payload = new GatewayToHubMessagePayload(new Trigger
            {
                Type = enable ? TriggerType.CaptivePortalEnable : TriggerType.CaptivePortalDisable
            })
        });

    /// <inheritdoc />
    public override async ValueTask<bool> EmergencyStop()
    {
        await QueueMessage(new GatewayToHubMessage
        {
            Payload = new GatewayToHubMessagePayload(new Trigger
            {
                Type = TriggerType.EmergencyStop
            })
        });
        return true;
    }

    /// <inheritdoc />
    public override ValueTask OtaInstall(SemVersion version)
        => QueueMessage(new GatewayToHubMessage
        {
            Payload = new GatewayToHubMessagePayload(new OtaUpdateRequest
            {
                Version = version.ToFbs()
            })
        });

    /// <inheritdoc />
    public override async ValueTask<bool> Reboot()
    {
        await QueueMessage(new GatewayToHubMessage
        {
            Payload = new GatewayToHubMessagePayload(new Trigger
            {
                Type = TriggerType.Restart
            })
        });
        return true;
    }

    /// <inheritdoc />
    protected override async ValueTask DisposeControllerAsync()
    {
        await _pingTimer.DisposeAsync();
        await base.DisposeControllerAsync();
    }
}
