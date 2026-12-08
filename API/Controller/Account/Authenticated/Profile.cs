using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Requests;
using OpenShock.API.Models.Response;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Errors;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Validation;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Account.Authenticated;

public sealed partial class AuthenticatedAccountController
{
    /// <summary>
    /// Get the current user's profile settings
    /// </summary>
    /// <response code="200">The profile settings, defaults when the profile was never set up</response>
    [HttpGet("profile")]
    [ApiVersion(1)]
    [ProducesResponseType<OwnUserProfileResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    public async Task<IActionResult> GetProfile([FromServices] OpenShockContext db, CancellationToken cancellationToken)
    {
        var profile = await db.UserProfiles.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == CurrentUser.Id, cancellationToken);

        return Ok(profile is null
            ? new OwnUserProfileResponse { IsPublic = false, Pronouns = null, Bio = null, Socials = [], DefaultPublicShareId = null }
            : ToResponse(profile));
    }

    /// <summary>
    /// Update the current user's profile settings
    /// </summary>
    /// <response code="200">The updated profile settings</response>
    /// <response code="400">Invalid social or default public share</response>
    [HttpPut("profile")]
    [ApiVersion(1)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<OwnUserProfileResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)] // SocialInvalid, DefaultPublicShareNotFound
    public async Task<IActionResult> UpdateProfile([FromBody] UserProfileUpdate body, [FromServices] OpenShockContext db, CancellationToken cancellationToken)
    {
        if (!body.Socials.All(SocialValidator.IsValid)) return Problem(UserProfileError.SocialInvalid);

        if (body.DefaultPublicShareId.HasValue)
        {
            var defaultPublicShareId = body.DefaultPublicShareId.Value;
            var owned = await db.PublicShares.AnyAsync(x => x.Id == defaultPublicShareId && x.OwnerId == CurrentUser.Id && (x.ExpiresAt == null || x.ExpiresAt > DateTime.UtcNow), cancellationToken);
            if (!owned) return Problem(UserProfileError.DefaultPublicShareNotFound);
        }

        var profile = await db.UserProfiles.FirstOrDefaultAsync(x => x.UserId == CurrentUser.Id, cancellationToken);
        if (profile is null)
        {
            profile = new UserProfile { UserId = CurrentUser.Id, IsPublic = body.IsPublic };
            db.UserProfiles.Add(profile);
        }

        profile.IsPublic = body.IsPublic;
        profile.Pronouns = string.IsNullOrWhiteSpace(body.Pronouns) ? null : body.Pronouns.Trim();
        profile.Bio = string.IsNullOrWhiteSpace(body.Bio) ? null : body.Bio.Trim();
        profile.Socials = body.Socials.ToList();
        profile.DefaultPublicShareId = body.DefaultPublicShareId;
        profile.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(cancellationToken);

        return Ok(ToResponse(profile));
    }

    private static OwnUserProfileResponse ToResponse(UserProfile profile) => new()
    {
        IsPublic = profile.IsPublic,
        Pronouns = profile.Pronouns,
        Bio = profile.Bio,
        Socials = profile.Socials,
        DefaultPublicShareId = profile.DefaultPublicShareId
    };
}
