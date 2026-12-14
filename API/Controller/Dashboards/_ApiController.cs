using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenShock.Common.Authentication;
using OpenShock.Common.Authentication.ControllerBase;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.API.Controller.Dashboards;

/// <summary>
/// Custom control dashboards of the current user
/// </summary>
/// <remarks>
/// Session only: dashboards are a frontend feature and there is no API token permission that scopes them.
/// Everything goes through the primary context, the frontend reads its own writes right after making them.
/// </remarks>
[ApiController]
[Tags("Dashboards")]
[Route("/{version:apiVersion}/dashboards")]
[Authorize(AuthenticationSchemes = OpenShockAuthSchemes.UserSessionCookie)]
public sealed partial class DashboardsController : AuthenticatedSessionControllerBase
{
    private readonly OpenShockContext _db;

    public DashboardsController(OpenShockContext db)
    {
        _db = db;
    }

    /// <summary>
    /// Whether the layout is a single JSON object.
    /// </summary>
    private static bool IsJsonObject(string layout)
    {
        try
        {
            using var document = JsonDocument.Parse(layout);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
