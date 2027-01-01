using System.Net.Mime;
using OpenShock.Common.ApiVersioning;
using Microsoft.AspNetCore.Mvc;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.Errors;
using OpenShock.Common.Extensions;
using OpenShock.Common.Models;
using OpenShock.Common.Models.WebSocket.User;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Results;
using OpenShock.Common.Services;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Shockers;

public sealed partial class ShockerController
{
    /// <summary>
    /// Send a control message to shockers
    /// </summary>
    /// <response code="200">The control messages were successfully sent.</response>
    [HttpPost("control")]
    [ApiVersion(2)]
    [TokenPermission(PermissionType.Shockers_Use)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<LegacyEmptyResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // Shocker not found
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status412PreconditionFailed, MediaTypeNames.Application.ProblemJson)] // Shocker is paused
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status403Forbidden, MediaTypeNames.Application.ProblemJson)] // You don't have permission to control this shocker
    public async Task<IActionResult> SendControl(
        [FromBody] ControlRequest body,
        [FromServices] IControlSender controlSender,
        CancellationToken cancellationToken)
    {
        ControlActor actor;
        if (GetOptionalItem<ApiToken>() is { } token)
            actor = ControlActor.FromToken(token);
        else if (User.HasOpenShockApiTokenIdentity())
            return Unauthorized();
        else
            actor = ControlActor.Session(CurrentUser.Id);

        var display = new ControlDisplay(CurrentUser.Name, CurrentUser.GetImageUrl(), HttpContext.Connection.Id, body.CustomName);
        var controlAction = await controlSender.ExecuteAsync(actor, body.Shocks, display, cancellationToken);
        return controlAction switch
        {
            TokenPaused => Problem(ApiTokenError.ApiTokenPaused),
            Success => LegacyEmptyOk("Successfully sent control messages"),
            NotFound<Guid> notFound => Problem(ShockerControlError.ShockerControlNotFound(notFound.Value)),
            ShockerPaused paused => Problem(ShockerControlError.ShockerControlPaused(paused.Value)),
            ShockerNoPermission noPermission => Problem(ShockerControlError.ShockerControlNoPermission(noPermission.Value))
        };
    }

    /// <summary>
    /// Send a control message to shockers (Deprecated in favor of the /2/shockers/control endpoint)
    /// </summary>
    /// <response code="200">The control messages were successfully sent.</response>
    [HttpPost("control")]
    [ApiVersion(1)]
    [TokenPermission(PermissionType.Shockers_Use)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<LegacyEmptyResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // Shocker not found
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status412PreconditionFailed, MediaTypeNames.Application.ProblemJson)] // Shocker is paused
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status403Forbidden, MediaTypeNames.Application.ProblemJson)] // You don't have permission to control this shocker
    public Task<IActionResult> SendControl_DEPRECATED(
        [FromBody] IReadOnlyList<Control> body,
        [FromServices] IControlSender controlSender,
        CancellationToken cancellationToken)
    {
        return SendControl(new ControlRequest
        {
            Shocks = body,
            CustomName = null
        }, controlSender, cancellationToken);
    }
}
