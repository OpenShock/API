using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Models.Response;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Errors;
using OpenShock.Common.Extensions;
using OpenShock.Common.Models;
using OpenShock.Internal.Common.Problems;

namespace OpenShock.API.Controller.Public;

public sealed partial class PublicController
{
    /// <summary>
    /// Gets a user's public profile.
    /// </summary>
    /// <param name="username"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">The profile was successfully retrieved.</response>
    /// <response code="404">The user does not exist or their profile is not public.</response>
    [Tags("Users")]
    [HttpGet("users/{username}")]
    [ApiVersion(1)]
    [ProducesResponseType<PublicUserProfileResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)] // ProfileNotFound
    public async Task<IActionResult> GetUserProfile([FromRoute] string username, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var profile = await _db.UserProfiles
            .Where(x => x.IsPublic && x.User.Name == username && x.User.UserDeactivation == null)
            .Select(x => new PublicUserProfileResponse
            {
                User = new BasicUserInfo
                {
                    Id = x.User.Id,
                    Name = x.User.Name,
                    Image = x.User.GetImageUrl()
                },
                Profile = new PublicUserProfileDetails
                {
                    Pronouns = x.Pronouns,
                    Bio = x.Bio,
                    Socials = x.Socials
                },
                DefaultPublicShare = x.DefaultPublicShare != null && (x.DefaultPublicShare.ExpiresAt == null || x.DefaultPublicShare.ExpiresAt > now)
                    ? new PublicUserProfilePublicShare
                    {
                        Id = x.DefaultPublicShare.Id,
                        Name = x.DefaultPublicShare.Name,
                        Slug = x.DefaultPublicShare.Slug,
                        PasswordProtected = x.DefaultPublicShare.PasswordHash != null
                    }
                    : null
            })
            .FirstOrDefaultAsync(cancellationToken);

        return profile is null ? Problem(UserProfileError.ProfileNotFound) : Ok(profile);
    }
}
