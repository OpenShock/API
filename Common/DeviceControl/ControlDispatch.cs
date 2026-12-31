using Microsoft.AspNetCore.SignalR;
using OpenShock.Common.Hubs;
using OpenShock.Common.Models;
using OpenShock.Common.Models.WebSocket.User;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Redis.PubSub;
using OpenShock.Common.Services.RedisPubSub;
using OpenShock.Internal.Common.Extensions;

namespace OpenShock.Common.DeviceControl;

internal readonly record struct AuthorizedControl(ControlShockerObj Target, ControlType Type,
    byte Intensity, ushort Duration, bool Exclusive);

internal static class ControlDispatch
{
    public static async Task PublishAsync(OpenShockContext db, IRedisPubService publisher,
        IHubClients<IUserHub> clients, Guid? controllerUserId, ControlLogSender sender,
        IReadOnlyList<AuthorizedControl> controls)
    {
        var now = DateTime.UtcNow;
        var messagesByDevice = new Dictionary<Guid, List<ShockerControlCommand>>();
        var logsByOwner = new Dictionary<Guid, List<ControlLog>>();
        foreach (var control in controls)
        {
            var shocker = control.Target;
            messagesByDevice.AppendValue(shocker.DeviceId, new ShockerControlCommand
            {
                ShockerId = shocker.ShockerId,
                RfId = shocker.ShockerRfId,
                Duration = control.Duration,
                Intensity = control.Intensity,
                Type = control.Type,
                Model = shocker.ShockerModel,
                Exclusive = control.Exclusive
            });
            logsByOwner.AppendValue(shocker.OwnerId, new ControlLog
            {
                Shocker = new BasicShockerInfo
                {
                    Id = shocker.ShockerId,
                    Name = shocker.ShockerName
                },
                Type = control.Type,
                Intensity = control.Intensity,
                Duration = control.Duration,
                ExecutedAt = now
            });

            db.ShockerControlLogs.Add(new ShockerControlLog
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = shocker.OwnerId,
                ShockerId = shocker.ShockerId,
                ControlledByUserId = controllerUserId,
                Intensity = control.Intensity,
                MaxIntensity = control.Intensity,
                Duration = control.Duration,
                Type = control.Type,
                CustomName = sender.CustomName,
                CreatedAt = now
            });
        }

        // Save all db changes before continuing
        await db.SaveChangesAsync();

        // Then send all network events
        await Task.WhenAll([
            ..messagesByDevice.Select(kvp => publisher.SendDeviceControl(kvp.Key, kvp.Value)),
            ..logsByOwner.Select(x => clients.User(x.Key.ToString()).Log(sender, x.Value))
            ]);
    }
}
