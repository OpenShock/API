using System.Security.Claims;
using OpenShock.API.Services.Signup;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using OpenShock.API.OAuth;
using OpenShock.API.Services.Account;
using OpenShock.Common;
using OpenShock.Common.Results;
using OpenShock.Common.OpenApi;

namespace OpenShock.API.Controller.OAuth;

/// <summary>
/// OAuth management endpoints (provider listing, authorize, data handoff).
/// </summary>
[ApiController]
[Tags("OAuth")]
[OpenApiAudience(OpenApiAudience.Frontend)]
[Route("/{version:apiVersion}/oauth")]
public sealed partial class OAuthController : OpenShockControllerBase
{
    private readonly IAccountService _accountService;
    private readonly ISignupService _signups;
    private readonly IAuthenticationSchemeProvider _schemeProvider;
    private readonly ILogger<OAuthController> _logger;

    public OAuthController(IAccountService accountService, ISignupService signups, IAuthenticationSchemeProvider schemeProvider, ILogger<OAuthController> logger)
    {
        _accountService = accountService;
        _signups = signups;
        _schemeProvider = schemeProvider;
        _logger = logger;
    }

    /// <summary>The request carries no OAuth flow cookie, so no flow was started or it has expired.</summary>
    private sealed class OAuthFlowStateMissing;

    /// <summary>The OAuth flow cookie is present but its contents are missing or invalid.</summary>
    private sealed class OAuthFlowDataInvalid;

    /// <summary>
    /// Validates: provider exists, temp cookie auth present, scheme matches, flow parsable.
    /// On success returns ValidatedFlowContext; on failure returns IActionResult with proper problem details.
    /// </summary>
    private async Task<Union3<ValidatedFlowContext, OAuthFlowStateMissing, OAuthFlowDataInvalid>> ValidateOAuthFlowAsync()
    {
        // 1) authenticate temp cookie
        var auth = await HttpContext.AuthenticateAsync(OAuthConstants.FlowScheme);
        if (!auth.Succeeded || auth.Principal is null || auth.Ticket is null)
        {
            await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);
            return new OAuthFlowStateMissing();
        }

        // 2) scheme/provider check - prefer the ticket's scheme over a magic Item
        if (!auth.Properties.Items.TryGetValue(".AuthScheme", out var actualScheme) || string.IsNullOrWhiteSpace(actualScheme))
        {
            _logger.LogError("Invalid OAuth scheme");
            await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);
            return new OAuthFlowDataInvalid();
        }

        // 3) parse flow from properties
        if (!OAuthUtil.TryGetOAuthFlow(auth.Properties, out var flow))
        {
            _logger.LogError("Invalid OAuth scheme");
            await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);
            return new OAuthFlowDataInvalid();
        }
        
        // 4) fetch id of external user
        var externalId = auth.Principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(externalId))
        {
            _logger.LogError("Invalid OAuth scheme");
            await HttpContext.SignOutAsync(OAuthConstants.FlowScheme);
            return new OAuthFlowDataInvalid();
        }

        var name = auth.Principal.FindFirst(ClaimTypes.Name)?.Value;
        var displayName = auth.Principal.FindFirst(OAuthConstants.ClaimDisplayName)?.Value;
        
        return new ValidatedFlowContext(
            Provider: actualScheme,
            Flow: flow,
            ExternalAccountId: externalId,
            ExternalAccountName: name ?? displayName,
            ExternalAccountDisplayName: displayName ?? name,
            Principal: auth.Principal,
            Properties: auth.Properties
        );
    }
}
