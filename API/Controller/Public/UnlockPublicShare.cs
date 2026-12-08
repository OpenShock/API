using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Requests;
using OpenShock.API.Models.Response;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Errors;
using OpenShock.Common.Services.PublicShareAccess;
using OpenShock.Common.Utils;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Public;

public sealed partial class PublicController
{
    /// <summary>
    /// Unlocks a password-protected public share.
    /// </summary>
    /// <param name="publicShareId"></param>
    /// <param name="body"></param>
    /// <param name="publicShareAccess"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">The password was correct.</response>
    /// <response code="400">The public share has no password.</response>
    /// <response code="401">The password was incorrect.</response>
    /// <response code="404">The public share does not exist.</response>
    /// <response code="429">Too many incorrect passwords were entered for this public share.</response>
    [Tags("Public Shocker Shares")]
    [HttpPost("shares/links/{publicShareId}/unlock")]
    [ApiVersion(1)]
    [EnableRateLimiting("auth")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<PublicShareUnlockResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)] // NotPasswordProtected
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status401Unauthorized, MediaTypeNames.Application.ProblemJson)] // PasswordIncorrect
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // PublicShareNotFound
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status429TooManyRequests, MediaTypeNames.Application.ProblemJson)] // TooManyPasswordAttempts
    public async Task<IActionResult> UnlockPublicShare([FromRoute] Guid publicShareId, [FromBody] PublicShareUnlock body,
        [FromServices] IPublicShareAccessService publicShareAccess, CancellationToken cancellationToken)
    {
        var share = await _db.PublicShares
            .Where(x => x.Id == publicShareId && (x.ExpiresAt == null || x.ExpiresAt > DateTime.UtcNow) && x.Owner.UserDeactivation == null)
            .Select(x => new { x.PasswordHash, x.PasswordStamp })
            .FirstOrDefaultAsync(cancellationToken);
        if (share is null) return Problem(PublicShareError.PublicShareNotFound);
        if (share.PasswordHash is null || !share.PasswordStamp.HasValue) return Problem(PublicShareError.NotPasswordProtected);
        var stamp = share.PasswordStamp.Value;

        var reservation = await publicShareAccess.TryReserveAttemptAsync(publicShareId);
        if (reservation is null) return Problem(PublicShareError.TooManyPasswordAttempts);

        if (!HashingUtils.VerifyPassword(body.Password, share.PasswordHash).Verified) return Problem(PublicShareError.PasswordIncorrect);

        await publicShareAccess.ReleaseAttemptAsync(publicShareId, reservation);

        var token = await publicShareAccess.IssueTokenAsync(publicShareId, stamp);
        return Ok(new PublicShareUnlockResponse
        {
            Token = token,
            ExpiresOn = DateTime.UtcNow + PublicShareAccessService.TokenLifetime
        });
    }
}
