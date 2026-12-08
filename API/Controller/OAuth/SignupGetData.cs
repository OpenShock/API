using System.Diagnostics;
using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using OpenShock.API.Models.Response;
using OpenShock.API.OAuth;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Extensions;

namespace OpenShock.API.Controller.OAuth;

public sealed partial class OAuthController
{
    /// <summary>
    /// Provides temporary OAuth handoff details for the active signup flow.
    /// </summary>
    /// <remarks>
    /// Returns basic identity information from the external provider (e.g., email, display name)
    /// together with the expiration time of the current flow.
    /// Access to this endpoint requires the temporary OAuth flow cookie and is restricted to the user
    /// who initiated the flow.
    /// </remarks>
    /// <param name="provider">The provider key (e.g. <c>discord</c>).</param>
    [HttpGet("{provider}/signup-data")]
    [ApiVersion(1)]
    [EnableRateLimiting("auth")]
    [ResponseCache(NoStore = true)]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> OAuthSignupGetData([FromRoute] string provider)
    {
        if (User.HasOpenShockUserIdentity())
        {
            return Problem(OAuthError.FlowRequiresAnonymous);
        }
        
        var result = await ValidateOAuthFlowAsync();
        if (result is not ValidatedFlowContext auth)
        {
            return result switch
            {
                OAuthFlowStateMissing => Problem(OAuthError.FlowNotFound),
                OAuthFlowDataInvalid => Problem(OAuthError.InternalError),
                // The compiler treats a union that was just tested against a type as possibly empty.
                ValidatedFlowContext or null => throw new UnreachableException()
            };
        }

        if (auth.Provider != provider)
        {
            return Problem(OAuthError.ProviderMismatch);
        }

        if (auth.Flow != OAuthFlow.LoginOrCreate)
        {
            return Problem(OAuthError.FlowMismatch);
        }

        return Ok(new OAuthSignupDataResponse
        {
            Provider = auth.Provider,
            Email = auth.Principal.FindFirst(ClaimTypes.Email)?.Value,
            DisplayName = auth.ExternalAccountDisplayName ?? auth.ExternalAccountName,
            ExpiresAt = auth.Properties.ExpiresUtc!.Value.UtcDateTime
        });
    }
}
