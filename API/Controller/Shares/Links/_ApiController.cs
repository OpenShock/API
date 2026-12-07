using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenShock.API.Services.PublicShares;
using OpenShock.Common.Authentication;
using OpenShock.Common.Authentication.ControllerBase;
using OpenShock.Common.OpenShockDb;

namespace OpenShock.API.Controller.Shares.Links;

/// <summary>
/// Public shares management
/// </summary>
[ApiController]
[Tags("Public Shocker Shares")]
[Route("/{version:apiVersion}/shares/links")]
[Authorize(AuthenticationSchemes = OpenShockAuthSchemes.UserSessionApiTokenCombo)]
public sealed partial class ShareLinksController : AuthenticatedSessionControllerBase
{
    private readonly OpenShockContext _db;
    private readonly IPublicShareService _publicShares;

    public ShareLinksController(OpenShockContext db, IPublicShareService publicShares)
    {
        _db = db;
        _publicShares = publicShares;
    }
}
