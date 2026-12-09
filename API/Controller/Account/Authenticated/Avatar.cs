using System.Globalization;
using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using OpenShock.API.Models.Response;
using OpenShock.API.Services.Avatars;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.Constants;
using OpenShock.Common.Errors;
using OpenShock.Common.Extensions;
using OpenShock.Common.OpenShockDb;
using OpenShock.API.Models.Requests;
using OpenShock.Common.Utils;
using OpenShock.Internal.Common.Problems;
using Results = OpenShock.Common.Results;

namespace OpenShock.API.Controller.Account.Authenticated;

public sealed partial class AuthenticatedAccountController
{
    /// <summary>
    /// What a multipart body adds around the file itself: the boundaries and the part's headers.
    /// </summary>
    private const int AvatarUploadMultipartOverhead = 64 * 1024;

    /// <summary>
    /// Upload an image to be shown as the current user's avatar, in place of their Gravatar, the
    /// OpenShock icon or the avatar they had
    /// </summary>
    /// <remarks>
    /// Takes a PNG, JPEG, GIF or WebP image. It is cropped to a centered square, scaled down to at most
    /// 512 pixels a side and stored as WebP. An animation (a GIF, an animated PNG or an animated WebP with
    /// more than one frame) stays animated: it is scaled down to at most 256 pixels a side.
    /// </remarks>
    /// <param name="file">The image</param>
    /// <param name="avatarService"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">The avatar was replaced</response>
    /// <response code="400">The file is not an image that can be used, has too many pixels, or is too long an animation</response>
    /// <response code="413">The file is too large</response>
    /// <response code="503">This instance takes no avatars</response>
    [HttpPost("avatar")]
    [ApiVersion(1)]
    // A multipart form is something any page can make a browser send, cookies included, without asking first.
    [TrustedOrigin]
    [EnableRateLimiting("avatar-upload")]
    [Consumes(MediaTypeNames.Multipart.FormData)]
    [RequestSizeLimit(ApiHardLimits.AvatarUploadMaxBytes + AvatarUploadMultipartOverhead)]
    // Without the threshold, anything over 64 KiB is written to a temporary file while the form is read.
    // An avatar is small enough to stay in memory on its way to the processor.
    [RequestFormLimits(
        MultipartBodyLengthLimit = ApiHardLimits.AvatarUploadMaxBytes + AvatarUploadMultipartOverhead,
        MemoryBufferThreshold = ApiHardLimits.AvatarUploadMaxBytes + AvatarUploadMultipartOverhead)]
    [ProducesResponseType<AvatarResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)] // InvalidImage, DimensionsTooLarge, AnimationTooLarge
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status413RequestEntityTooLarge, MediaTypeNames.Application.ProblemJson)] // TooLarge
    [ProducesResponseType<OpenShockProblem>(StatusCodes.Status503ServiceUnavailable, MediaTypeNames.Application.ProblemJson)] // Disabled, Busy
    public async Task<IActionResult> UploadAvatar(IFormFile file, [FromServices] IAvatarService avatarService, CancellationToken cancellationToken)
    {
        if (file.Length > ApiHardLimits.AvatarUploadMaxBytes) return Problem(AvatarError.TooLarge);

        var image = new byte[file.Length];
        await using (var stream = file.OpenReadStream())
        {
            await stream.ReadExactlyAsync(image, cancellationToken);
        }

        var result = await avatarService.SetAvatarAsync(CurrentUser.Id, image, cancellationToken);

        return result switch
        {
            AvatarSet avatar => Ok(new AvatarResponse { Image = avatar.ImageUrl }),
            AvatarsDisabled => Problem(AvatarError.Disabled),
            InvalidImage => Problem(AvatarError.InvalidImage),
            ImageDimensionsTooLarge => Problem(AvatarError.DimensionsTooLarge),
            ImageTooLarge => Problem(AvatarError.TooLarge),
            AnimationTooLarge => Problem(AvatarError.AnimationTooLarge),
            AvatarProcessorBusy busy => Busy(busy),
            Results.NotFound => throw new Exception("Unexpected result, apparently our current user does not exist...")
        };
    }

    /// <summary>Nothing is wrong with the upload, so the client is told when to send it again.</summary>
    private IActionResult Busy(AvatarProcessorBusy busy)
    {
        Response.Headers.RetryAfter = Math.Ceiling(busy.RetryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        return Problem(AvatarError.Busy);
    }

    /// <summary>
    /// Remove the current user's avatar, which shows their Gravatar again, or the OpenShock icon if they
    /// turned Gravatar off
    /// </summary>
    /// <param name="avatarService"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">The user has no avatar, whether or not they had one before</response>
    [HttpDelete("avatar")]
    [ApiVersion(1)]
    [TrustedOrigin]
    [ProducesResponseType<AvatarResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    public async Task<IActionResult> RemoveAvatar([FromServices] IAvatarService avatarService, CancellationToken cancellationToken)
    {
        var result = await avatarService.RemoveAvatarAsync(CurrentUser.Id, actorId: CurrentUser.Id, cancellationToken: cancellationToken);

        return result switch
        {
            Results.Success => Ok(new AvatarResponse { Image = UserImageUrls.GetUserImageUrl(CurrentUser.Id, CurrentUser.Email, avatarId: null, CurrentUser.UseGravatar) }),
            Results.NotFound => throw new Exception("Unexpected result, apparently our current user does not exist...")
        };
    }

    /// <summary>
    /// Choose whether the current user's Gravatar is shown while they have no avatar of their own, instead
    /// of the OpenShock icon. It is unless they turn it off
    /// </summary>
    /// <remarks>
    /// The choice is kept on an instance that has Gravatar turned off, where it has no effect.
    /// </remarks>
    /// <param name="body"></param>
    /// <param name="db"></param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">The choice was saved</response>
    [HttpPut("gravatar")]
    [TrustedOrigin]
    [ApiVersion(1)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<AvatarResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    public async Task<IActionResult> SetUseGravatar([FromBody] SetUseGravatarRequest body, [FromServices] OpenShockContext db, CancellationToken cancellationToken)
    {
        // CurrentUser is tracked by this request's context
        CurrentUser.UseGravatar = body.Enabled;
        await db.SaveChangesAsync(cancellationToken);

        return Ok(new AvatarResponse { Image = CurrentUser.GetImageUrl() });
    }
}
