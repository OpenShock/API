using Microsoft.AspNetCore.SignalR;
using OpenShock.Common.DeviceControl;
using OpenShock.Common.Hubs;
using OpenShock.Common.Metrics;
using OpenShock.Common.Models;
using OpenShock.Common.Models.WebSocket.User;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Results;
using OpenShock.Common.Services.RedisPubSub;

namespace OpenShock.Common.Services;

public sealed class ControlSender(OpenShockContext db, IRedisPubService publisher, ControlMetrics metrics,
    IHubContext<UserHub, IUserHub> hub) : IControlSender
{
    public async Task<ShockerControlResult> ExecuteAsync(ControlActor actor, IReadOnlyList<Control> controls,
        ControlDisplay display, CancellationToken cancellationToken)
    {
        if (actor.Token is { Paused: true }) return new TokenPaused();
        var source = actor.PublicShareId.HasValue ? ControlMetrics.Source.PublicShare : ControlMetrics.Source.User;
        if (actor.Token is { } token && !token.Permissions.IsAllowed(PermissionType.Shockers_Use))
            return new ShockerNoPermission(controls.FirstOrDefault()?.Id ?? Guid.Empty);

        var requested = controls.DistinctBy(x => x.Id).ToArray();
        var shockersById = await ControlAccess.ResolveAsync(db, actor, requested.Select(x => x.Id).ToArray(), cancellationToken);
        var batch = new List<AuthorizedControl>(requested.Length);
        foreach (var input in requested)
        {
            var shocker = shockersById.GetValueOrDefault(input.Id);
            var grant = shocker is null ? null : ControlPolicy.GrantFor(shocker);
            var control = ControlPolicy.Evaluate(grant, actor.Token?.Limits, input.Type, input.Intensity, input.Duration);
            switch (control.Outcome)
            {
                case ControlOutcome.NotFound:
                    metrics.Rejected(source, ControlMetrics.Outcome.ShockerNotFound);
                    return new NotFound<Guid>(input.Id);
                case ControlOutcome.Paused:
                    metrics.Rejected(source, ControlMetrics.Outcome.ShockerPaused);
                    return new ShockerPaused(input.Id);
                case ControlOutcome.NoPermission:
                    metrics.Rejected(source, ControlMetrics.Outcome.NoPermission);
                    return new ShockerNoPermission(input.Id);
                case ControlOutcome.Allowed:
                    break;
                default:
                    throw new InvalidOperationException();
            }

            batch.Add(new AuthorizedControl(shocker!, input.Type, control.Intensity, control.Duration, input.Exclusive));
        }

        // No writes or publications until every command in the batch has passed policy.
        await ControlDispatch.PublishAsync(db, publisher, hub.Clients, actor.UserId, actor.LogSender(display), batch);
        foreach (var command in batch) metrics.Command(source, command.Type);
        metrics.Dispatched(source, batch.Count);
        return new Success();
    }
}
