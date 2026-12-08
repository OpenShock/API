using System.Net.Mime;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenShock.API.Services.Token;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication;
using OpenShock.Common.Authentication.ControllerBase;
using OpenShock.Common.Errors;
using OpenShock.Common.Extensions;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Tokens;

[ApiController]
[Tags("API Tokens")]
[Route("/{version:apiVersion}/tokens")]
[Authorize(AuthenticationSchemes = OpenShockAuthSchemes.UserSessionApiTokenCombo)]
public sealed class TokenDeleteController : AuthenticatedSessionControllerBase
{
    private readonly IApiTokenService _tokenService;
    private readonly ILogger<TokenDeleteController> _logger;

    public TokenDeleteController(IApiTokenService tokenService, ILogger<TokenDeleteController> logger)
    {
        _tokenService = tokenService;
        _logger = logger;
    }

    /// <summary>
    /// Revoke a token
    /// </summary>
    /// <param name="tokenId"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">Successfully deleted token</response>
    /// <response code="403">Api Token is not allowed to delete other Api Tokens</response>
    /// <response code="404">The token does not exist, or you do not have access to it</response>
    [HttpDelete("{tokenId}")]
    [ApiVersion(1)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // ApiTokenNotFound
    public async Task<IActionResult> DeleteToken(
        [FromRoute] Guid tokenId,
        CancellationToken cancellationToken)
    {
        // If a token tries to delete itself, let it
        if (User.TryGetClaimValueAsGuid(OpenShockAuthClaims.ApiTokenId, out var currentApiTokenId) && currentApiTokenId == tokenId)
        {
            var deletedSelf = await _tokenService.DeleteToken(tokenId, actorId: CurrentUser.Id, cancellationToken: cancellationToken);
            if (deletedSelf)
                return Ok();

            _logger.LogWarning("Token {TokenId} attempted self-deletion but no record was found (possible race-condition).", tokenId);
            return Problem(ApiTokenError.ApiTokenNotFound);
        }

        var userIdentity = User.TryGetOpenShockUserIdentity();
        if (userIdentity is null) return Problem(ApiTokenError.ApiTokenCanOnlyDeleteSelf);

        // If a privileged user is trying to delete the token, let them (any owner)
        if (userIdentity.IsAdminOrSystem())
        {
            var deletedAsAdmin = await _tokenService.DeleteToken(tokenId, actorId: CurrentUser.Id, cancellationToken: cancellationToken);
            if (deletedAsAdmin)
                return Ok();

            return Problem(ApiTokenError.ApiTokenNotFound);
        }

        // A normal user is trying to delete the token, delete it if they own it
        var userId = userIdentity.GetClaimValueAsGuid(ClaimTypes.NameIdentifier);
        var deleted = await _tokenService.DeleteToken(tokenId, actorId: userId, ownerId: userId, cancellationToken: cancellationToken);
        if (deleted)
            return Ok();

        return Problem(ApiTokenError.ApiTokenNotFound);
    }
}
