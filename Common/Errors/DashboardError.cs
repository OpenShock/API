using System.Net;
using OpenShock.Common.Constants;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.Common.Errors;

public static class DashboardError
{
    public static OpenShockProblem DashboardNotFound => new("Dashboard.NotFound", "Dashboard not found", HttpStatusCode.NotFound);
    public static OpenShockProblem LayoutInvalid => new("Dashboard.LayoutInvalid", "Invalid dashboard layout", HttpStatusCode.BadRequest, "The layout must be a JSON object without null characters, unpaired surrogates or out of range numbers");
    public static OpenShockProblem LimitReached => new("Dashboard.LimitReached", "You have too many dashboards", HttpStatusCode.Conflict, $"You have reached the maximum number of dashboards ({ApiHardLimits.MaxDashboardsPerUser})");
}
