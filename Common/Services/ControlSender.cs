using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using OpenShock.Common.DeviceControl;
using OpenShock.Common.Hubs;
using OpenShock.Common.Metrics;
using OpenShock.Common.Models;
using OpenShock.Common.Models.WebSocket.User;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Redis.PubSub;
using OpenShock.Common.Results;
using OpenShock.Common.Services.RedisPubSub;
using OpenShock.Common.Utils;
using OpenShock.Internal.Common.Constants;
using OpenShock.Internal.Common.Extensions;

namespace OpenShock.Common.Services;

public sealed class ControlSender : IControlSender
{
    private readonly OpenShockContext _db;
    private readonly IRedisPubService _publisher;
    private readonly ControlMetrics _metrics;

    public ControlSender(OpenShockContext db, IRedisPubService publisher, ControlMetrics metrics)
    {
        _db = db;
        _publisher = publisher;
        _metrics = metrics;
    }

    public async Task<ShockerControlResult> ControlByUser(IReadOnlyList<Control> controls,ControlLogSender sender, IHubClients<IUserHub> hubClients, ApiTokenControlLimits? tokenLimits = null, CancellationToken cancellationToken = default)
    {
        var shockers = await _db.Shockers
            .AsNoTracking()
            .ControllableBy(sender.Id)
            .ToArrayAsync(cancellationToken);

        return await ControlInternal(controls, sender, sender.Id, hubClients, shockers, ControlMetrics.Source.User, tokenLimits);
    }

    public async Task<ShockerControlResult> ControlPublicShare(IReadOnlyList<Control> controls, ControlLogSender sender, Guid? controllerUserId, IHubClients<IUserHub> hubClients, Guid publicShareId, CancellationToken cancellationToken)
    {
        var publicShareShockers = await _db.PublicShareShockerMappings
            .AsNoTracking()
            .Where(x => x.PublicShareId == publicShareId && (x.PublicShare.ExpiresAt > DateTime.UtcNow || x.PublicShare.ExpiresAt == null) && x.PublicShare.Owner.UserDeactivation == null)
            .Select(x => new ControlShockerObj
            {
                ShockerId = x.Shocker.Id,
                ShockerName = x.Shocker.Name,
                ShockerRfId = x.Shocker.RfId,
                DeviceId = x.Shocker.DeviceId,
                ShockerModel = x.Shocker.Model,
                OwnerId = x.Shocker.Device.OwnerId,
                Paused = x.Shocker.IsPaused || x.IsPaused,
                ShockerPermsAndLimits = new SharePermsAndLimits
                {
                    Sound = x.Shocker.AllowSound,
                    Vibrate = x.Shocker.AllowVibrate,
                    Shock = x.Shocker.AllowShock,
                    Duration = x.Shocker.MaxDuration,
                    Intensity = x.Shocker.MaxIntensity,
                    Live = x.Shocker.AllowLiveControl
                },
                PermsAndLimits = new SharePermsAndLimits
                {
                    Sound = x.AllowSound,
                    Vibrate = x.AllowVibrate,
                    Shock = x.AllowShock,
                    Duration = x.MaxDuration,
                    Intensity = x.MaxIntensity,
                    Live = x.AllowLiveControl
                }
            })
            .ToArrayAsync(cancellationToken);
        
        return await ControlInternal(controls, sender, controllerUserId, hubClients, publicShareShockers, ControlMetrics.Source.PublicShare);
    }
    
    private async Task<ShockerControlResult> ControlInternal(IReadOnlyList<Control> controls, ControlLogSender sender, Guid? controllerUserId, IHubClients<IUserHub> hubClients, ControlShockerObj[] allowedShockers, string source, ApiTokenControlLimits? tokenLimits = null)
    {
        var shockersById = allowedShockers.ToDictionary(s => s.ShockerId, s => s);

        var now = DateTime.UtcNow;

        var messagesByDevice = new Dictionary<Guid, List<ShockerControlCommand>>();
        var logsByOwner = new Dictionary<Guid, List<ControlLog>>();

        foreach (var input in controls.DistinctBy(x => x.Id))
        {
            var shocker = shockersById.GetValueOrDefault(input.Id);
            var grant = shocker is null ? null : ControlPolicy.GrantFor(shocker);
            var control = ControlPolicy.Evaluate(grant, tokenLimits, input.Type, input.Intensity, input.Duration);
            switch (control.Outcome)
            {
                case ControlOutcome.NotFound:
                    _metrics.Rejected(source, ControlMetrics.Outcome.ShockerNotFound);
                    return new NotFound<Guid>(input.Id);
                case ControlOutcome.Paused:
                    _metrics.Rejected(source, ControlMetrics.Outcome.ShockerPaused);
                    return new ShockerPaused(input.Id);
                case ControlOutcome.NoPermission:
                    _metrics.Rejected(source, ControlMetrics.Outcome.NoPermission);
                    return new ShockerNoPermission(input.Id);
                case ControlOutcome.Allowed:
                    break;
                default:
                    throw new InvalidOperationException();
            }

            messagesByDevice.AppendValue(shocker!.DeviceId, new ShockerControlCommand
            {
                ShockerId = shocker.ShockerId,
                RfId = shocker.ShockerRfId,
                Duration = control.Duration,
                Intensity = control.Intensity,
                Type = input.Type,
                Model = shocker.ShockerModel,
                Exclusive = input.Exclusive
            });
            logsByOwner.AppendValue(shocker.OwnerId, new ControlLog
            {
                Shocker = new BasicShockerInfo
                {
                    Id = shocker.ShockerId,
                    Name = shocker.ShockerName
                },
                Type = input.Type,
                Intensity = control.Intensity,
                Duration = control.Duration,
                ExecutedAt = now
            });

            _db.ShockerControlLogs.Add(new ShockerControlLog
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = shocker.OwnerId,
                ShockerId = shocker.ShockerId,
                ControlledByUserId = controllerUserId,
                Intensity = control.Intensity,
                MaxIntensity = control.Intensity,
                Duration = control.Duration,
                Type = input.Type,
                CustomName = sender.CustomName,
                CreatedAt = now
            });
        }

        // Save all db changes before continuing
        await _db.SaveChangesAsync();

        // Then send all network events
        await Task.WhenAll([
            ..messagesByDevice.Select(kvp => _publisher.SendDeviceControl(kvp.Key, kvp.Value)),
            ..logsByOwner.Select(x => hubClients.User(x.Key.ToString()).Log(sender, x.Value))
            ]);

        var dispatched = 0;
        foreach (var (_, commands) in messagesByDevice)
        {
            dispatched += commands.Count;
            foreach (var command in commands) _metrics.Command(source, command.Type);
        }

        _metrics.Dispatched(source, dispatched);

        return new Success();
    }
}
