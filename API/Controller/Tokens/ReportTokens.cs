using System.Drawing;
using System.Net;
using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using OpenShock.API.Errors;
using OpenShock.API.Models.Requests;
using OpenShock.API.Services.Turnstile;
using OpenShock.Common.ApiVersioning;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.OpenShockDb;
using OpenShock.Common.Services.AutomationTokens;
using OpenShock.Common.Services.RedisPubSub;
using OpenShock.Common.Services.Webhook;
using OpenShock.Common.Utils;
using OpenShock.Internal.Common.Problems;
using OpenShock.Internal.Common.Utils;

namespace OpenShock.API.Controller.Tokens;

public sealed partial class TokensController
{
    /// <summary>
    /// Endpoint to delete potentially compromised api tokens
    /// </summary>
    /// <param name="body"></param>
    /// <param name="turnstileService"></param>
    /// <param name="automationTokens"></param>
    /// <param name="webhookService"></param>
    /// <param name="redisPubService">Announces each deleted token, so connections open with it are closed.</param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">The tokens were deleted if found</response>
    [HttpPost("report")]
    [ApiVersion(1)]
    [EnableRateLimiting("token-reporting")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> ReportTokens(
        [FromBody] ReportTokensRequest body,
        [FromServices] ICloudflareTurnstileService turnstileService,
        [FromServices] IAutomationTokenService automationTokens,
        [FromServices] IWebhookService webhookService,
        [FromServices] IRedisPubService redisPubService,
        CancellationToken cancellationToken)
    {
        var remoteIP = HttpContext.GetRemoteIP();

        var turnStile = await turnstileService.VerifyUserResponseTokenAsync(body.TurnstileResponse, remoteIP, cancellationToken);
        if (turnStile is CloudflareTurnstileError[] cfErrors)
        {
            if (cfErrors.All(err => err == CloudflareTurnstileError.InvalidResponse))
                return Problem(TurnstileError.InvalidTurnstile);

            return Problem(new OpenShockProblem("InternalServerError", "Internal Server Error", HttpStatusCode.InternalServerError));
        }

        // The middleware already refused the token for a privileged session; this audits the use.
        if (!await automationTokens.TryRecordUseAsync(CurrentUser.Id, AutomationTokenFlow.ReportTokens, cancellationToken))
            return Problem(AutomationTokenError.NotAllowedForAccount);

        // Nothing below may be cancelled by the client disconnecting: once tokens start being deleted the
        // report row and the admin webhook must follow, or a deletion goes unrecorded.
        int nAffected = 0;
        try
        {
            var hashes = new string[body.Secrets.Length];
            for (int i = 0; i < body.Secrets.Length; i++)
            {
                hashes[i] = HashingUtils.HashToken(body.Secrets[i]);
            }
            
            var tokenIds = await _db.ApiTokens
                .Where(x => hashes.Contains(x.TokenHash))
                .Select(x => x.Id)
                .ToArrayAsync();

            nAffected = await _db.ApiTokens
                .Where(x => tokenIds.Contains(x.Id))
                .ExecuteDeleteAsync();

            // A leaked token must also stop what is already connected with it.
            foreach (var tokenId in tokenIds)
            {
                await redisPubService.SendAuthorityChanged(AuthorityChange.ApiToken(tokenId));
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e,"Failed to delete reported api tokens.");
        }

        var ipCountry = HttpContext.GetCFIPCountry();
        
        var report = new ApiTokenReport {
            SubmittedCount = body.Secrets.Length,
            AffectedCount = nAffected,
            UserId = CurrentUser.Id,
            IpAddress = remoteIP,
            IpCountry = ipCountry,
            ReportedByUser = CurrentUser
        };
        _db.ApiTokenReports.Add(report);
        await _db.SaveChangesAsync();

        await webhookService.SendWebhookAsync(
            "TokensReported",
            "🔒 Leaked API Tokens Report Submitted", 
        $"""
               A new API token leak report has been submitted by **{CurrentUser.Name}** (`{CurrentUser.Id}`).
               
               • 📄 **Submitted Tokens**: {body.Secrets.Length}
               • 🧹 **Deleted Tokens**: {nAffected}
               • 🌍 **IP Address**: {remoteIP}
               • 📍 **Country**: {ipCountry}
               • 🆔 **Report ID**: `{report.Id}`
               
               Please investigate further if necessary.
               """,
            Color.OrangeRed);

        return Ok();
    }
}
