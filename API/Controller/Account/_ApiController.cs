using Microsoft.AspNetCore.Mvc;
using OpenShock.API.Services.Signup;
using OpenShock.API.Services.Account;
using OpenShock.Common;
using OpenShock.Common.OpenApi;

namespace OpenShock.API.Controller.Account;

/// <summary>
/// User account management
/// </summary>
[ApiController]
[Tags("Account")]
[OpenApiAudience(OpenApiAudience.Frontend)]
[Route("/{version:apiVersion}/account")]
public sealed partial class AccountController : OpenShockControllerBase
{
    private readonly IAccountService _accountService;
    private readonly ISignupService _signups;
    private readonly ILogger<AccountController> _logger;

    public AccountController(IAccountService accountService, ISignupService signups, ILogger<AccountController> logger)
    {
        _accountService = accountService;
        _signups = signups;
        _logger = logger;
    }
}
