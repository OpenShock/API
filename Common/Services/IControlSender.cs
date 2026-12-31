using OpenShock.Common.Models.WebSocket.User;
using OpenShock.Common.Results;

namespace OpenShock.Common.Services;

public interface IControlSender
{
    Task<ShockerControlResult> ExecuteAsync(ControlActor actor, IReadOnlyList<Control> controls,
        ControlDisplay display, CancellationToken cancellationToken);
}

/// <summary>
/// Result of a shocker control attempt. The error cases are reference types, so storing them in
/// the union's internal <c>object?</c> slot is a plain reference assignment, not a boxing conversion.
/// </summary>
public union ShockerControlResult(Success, NotFound<Guid>, ShockerPaused, ShockerNoPermission, TokenPaused);

public sealed record TokenPaused;

public sealed record ShockerPaused(Guid Value);

public sealed record ShockerNoPermission(Guid Value);
