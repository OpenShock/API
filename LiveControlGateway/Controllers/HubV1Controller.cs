using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication;
using OpenShock.Common.Constants;
using OpenShock.Common.Models;
using OpenShock.LiveControlGateway.LifetimeManager;
using OpenShock.LiveControlGateway.Mappers;
using OpenShock.LiveControlGateway.Options;
using OpenShock.Serialization.Deprecated.DoNotUse.V1;
using OpenShock.Serialization.Types;

namespace OpenShock.LiveControlGateway.Controllers;

/// <summary>
/// Communication with the hubs aka ESP-32 microcontrollers
/// </summary>
[ApiController]
[Route("/{version:apiVersion}/ws/device")]
[ApiVersion(1)]
[Authorize(AuthenticationSchemes = OpenShockAuthSchemes.HubToken)]
public sealed class HubV1Controller : HubControllerBase<HubToGatewayMessage, GatewayToHubMessage>
{

    /// <summary>
    /// DI
    /// </summary>
    /// <param name="hubLifetimeManager"></param>
    /// <param name="serviceProvider"></param>
    /// <param name="options"></param>
    /// <param name="logger"></param>
    public HubV1Controller(
            HubLifetimeManager hubLifetimeManager,
            IServiceProvider serviceProvider,
            LcgOptions options,
            ILogger<HubV1Controller> logger
        )
        : base(HubToGatewayMessage.Serializer, GatewayToHubMessage.Serializer, hubLifetimeManager, serviceProvider, options, logger)
    {
    }

    /// <inheritdoc />
    protected override async Task<bool> Handle(HubToGatewayMessage data, CancellationToken cancellationToken)
    {
        if(!data.Payload.HasValue) return false;
        var payload = data.Payload.Value;

        Logger.LogTrace("Received payload [{Kind}] from hub [{HubId}]", payload.Kind, CurrentHubId);
        switch (payload.Kind)
        {
            case HubToGatewayMessagePayload.ItemKind.KeepAlive:
                var markedOnline = await SelfOnline(payload.KeepAlive.Uptime);
                if (!markedOnline)
                {
                    return false;
                }
                break;

            case HubToGatewayMessagePayload.ItemKind.OtaInstallStarted:
                var started = payload.OtaInstallStarted;
                await HandleOta(new OtaEvent.Started(started.UpdateId, SemVersion.FromFbs(started.Version!)), cancellationToken);
                break;
            case HubToGatewayMessagePayload.ItemKind.OtaInstallProgress:
                var progress = payload.OtaInstallProgress;
                await HandleOta(new OtaEvent.Progress(progress.UpdateId, progress.Task, progress.Progress), cancellationToken);
                break;
            case HubToGatewayMessagePayload.ItemKind.OtaInstallFailed:
                var failed = payload.OtaInstallFailed;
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
                Commands = controlCommands.ConvertAll(FbsMapper.ToLegacyCommand)
            })
        };

    /// <inheritdoc />
    public override ValueTask<bool> EmergencyStop()
    {
        return ValueTask.FromResult(false);
    }

    /// <inheritdoc />
    public override ValueTask CaptivePortal(bool enable)
        => QueueMessage(new GatewayToHubMessage
        {
            Payload = new GatewayToHubMessagePayload(new CaptivePortalConfig
            {
                Enabled = enable
            })
        });

    /// <inheritdoc />
    public override ValueTask<bool> Reboot()
    {
        return ValueTask.FromResult(false);
    }

    /// <inheritdoc />
    public override ValueTask OtaInstall(SemVersion version)
        => QueueMessage(new GatewayToHubMessage
        {
            Payload = new GatewayToHubMessagePayload(new OtaInstall
            {
                Version = version.ToFbs()
            })
        });

}
