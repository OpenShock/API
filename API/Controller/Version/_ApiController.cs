using System.Net.Mime;
using System.Reflection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using OpenShock.API.OAuth;
using OpenShock.API.Options;
using OpenShock.Common;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Extensions;
using OpenShock.Common.Models;
using OpenShock.Common.Options;
using OpenShock.Internal.Common.Utils;
using OpenShock.Common.OpenApi;

namespace OpenShock.API.Controller.Version;


/// <summary>
/// Version stuff
/// </summary>
[ApiController]
[Tags("Meta")]
[OpenApiAudience(OpenApiAudience.Sdk)]
[Route("/{version:apiVersion}")]
public sealed partial class VersionController : OpenShockControllerBase
{
    private static string GetBackendVersion()
    {
        var version = Assembly.GetEntryAssembly()?.GetName().Version;
        if (version is null) return "0.0.0";

        var fieldCount = 3;
        if (version.Revision != 0) fieldCount = 4;
        
        return version.ToString(fieldCount);
    }
    
    private static readonly string OpenShockBackendVersion = GetBackendVersion();

    /// <summary>
    /// Gets the version of the OpenShock backend.
    /// </summary>
    /// <response code="200">The version was successfully retrieved.</response>
    [HttpGet]
    [ApiVersion(1)]
    [ProducesResponseType<LegacyDataResponse<BackendInfoResponse>>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    public async Task<IActionResult> GetBackendInfo(
        [FromServices] IAuthenticationSchemeProvider schemeProvider,
        [FromServices] FrontendOptions frontendOptions,
        [FromServices] TurnstileOptions turnstileOptions,
        [FromServices] MailOptions mailOptions,
        [FromServices] AvatarOptions avatarOptions
        )
    {
        var providers = await schemeProvider.GetAllOAuthSchemesAsync();
        
        return LegacyDataOk(
            new BackendInfoResponse
            {
                Version = OpenShockBackendVersion,
                Commit = GitHashAttribute.FullHash,
                CurrentTime = DateTimeOffset.UtcNow,
                FrontendUrl = frontendOptions.BaseUrl,
                ShortLinkUrl = frontendOptions.ShortUrl,
                TurnstileSiteKey = turnstileOptions.SiteKey,
                OAuthProviders = providers,
                IsMailEnabled = mailOptions.IsEnabled,
                IsAvatarUploadEnabled = avatarOptions.CanStore,
                IsGravatarEnabled = avatarOptions.GravatarEnabled,
                IsUserAuthenticated = User.HasOpenShockUserIdentity()
            },
            "OpenShock"
        );
    }

    public sealed class BackendInfoResponse
    {
        public required string Version { get; init; }
        public required string Commit { get; init; }
        public required DateTimeOffset CurrentTime { get; init; }
        public required Uri FrontendUrl { get; init; }
        public required Uri ShortLinkUrl { get; init; }
        public required string? TurnstileSiteKey { get; init; }
        public required string[] OAuthProviders { get; init; }

        /// <summary>
        /// False when the instance has no mail provider configured. Accounts are then activated on
        /// creation, and no flow that relies on an emailed link (activation, password reset, email
        /// change) can complete.
        /// </summary>
        public required bool IsMailEnabled { get; init; }

        /// <summary>
        /// False when the instance has nowhere to keep avatars. Uploading one is then refused.
        /// </summary>
        public required bool IsAvatarUploadEnabled { get; init; }

        /// <summary>
        /// False when the instance shows nobody's Gravatar. Users without an avatar are then shown the
        /// OpenShock icon even if they asked for their Gravatar.
        /// </summary>
        public required bool IsGravatarEnabled { get; init; }

        public required bool IsUserAuthenticated { get; init; }
    }
}
