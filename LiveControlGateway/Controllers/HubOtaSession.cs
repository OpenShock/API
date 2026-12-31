using OpenShock.Common.Hubs;
using OpenShock.Common.Models;
using OpenShock.Common.Services.Ota;
using OpenShock.Serialization.Types;

namespace OpenShock.LiveControlGateway.Controllers;

internal closed record OtaEvent(int UpdateId)
{
    internal sealed record Started(int Id, SemVersion Version) : OtaEvent(Id);
    internal sealed record Progress(int Id, OtaUpdateProgressTask Stage, float Value) : OtaEvent(Id);
    internal sealed record Failed(int Id, bool Fatal, string Message) : OtaEvent(Id);
    internal sealed record Boot(int Id, FirmwareBootType Type) : OtaEvent(Id);
}

internal sealed class HubOtaSession(Guid hubId, IUserHub owner, IServiceScopeFactory scopes, ILogger logger)
{
    // Only the first progress report for the started update needs a database transition.
    private int? _awaitingProgress;

    public async Task Handle(OtaEvent message, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var ota = scope.ServiceProvider.GetRequiredService<IOtaService>();
        var id = message.UpdateId;
        switch (message)
        {
            case OtaEvent.Started started:
                _awaitingProgress = id;
                await owner.OtaInstallStarted(hubId, id, started.Version);
                await ota.Started(hubId, id, started.Version, ct);
                break;
            case OtaEvent.Progress progress:
                await owner.OtaInstallProgress(hubId, id, progress.Stage, progress.Value);
                if (_awaitingProgress != id) break;
                await ota.Progress(hubId, id, ct);
                _awaitingProgress = null;
                break;
            case OtaEvent.Failed failed:
                await owner.OtaInstallFailed(hubId, id, failed.Fatal, failed.Message);
                await ota.Error(hubId, id, failed.Fatal, failed.Message, ct);
                if (_awaitingProgress == id) _awaitingProgress = null;
                break;
            case OtaEvent.Boot boot:
                await OnBoot(ota, id, boot.Type, ct);
                break;
        }
    }

    private async Task OnBoot(IOtaService ota, int id, FirmwareBootType type, CancellationToken ct)
    {
        if (type == FirmwareBootType.NewFirmware)
        {
            await owner.OtaInstallSucceeded(hubId, id);
            await ota.Success(hubId, id, ct);
        }
        else
        {
            var rollback = type == FirmwareBootType.Rollback;
            if (!rollback)
            {
                if (type != FirmwareBootType.Normal || id == 0 || !await ota.UpdateUnfinished(hubId, id, ct)) return;
                logger.LogWarning("OTA update {UpdateId} on hub {HubId} unfinished, rolling back", id, hubId);
            }
            await owner.OtaRollback(hubId, id);
            await ota.Error(hubId, id, false, rollback
                ? "Hub booted with firmware rollback"
                : "Hub booted with normal boot, update seems unfinished", ct);
        }
        if (_awaitingProgress == id) _awaitingProgress = null;
    }
}
