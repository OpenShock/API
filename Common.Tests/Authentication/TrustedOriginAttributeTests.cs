using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.Options;

namespace OpenShock.Common.Tests.Authentication;

public sealed class TrustedOriginAttributeTests
{
    private static readonly FrontendOptions Frontend = new()
    {
        BaseUrl = new Uri("https://openshock.app"),
        ShortUrl = new Uri("https://openshock.app"),
        CookieDomains = ["openshock.app"]
    };

    private static AuthorizationFilterContext Authorize(string host, params string[] origins)
    {
        var httpContext = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton(Frontend).BuildServiceProvider()
        };
        httpContext.Request.Host = new HostString(host);
        if (origins.Length > 0) httpContext.Request.Headers.Origin = origins;

        var context = new AuthorizationFilterContext(new ActionContext(httpContext, new RouteData(), new ActionDescriptor()), []);
        new TrustedOriginAttribute().OnAuthorization(context);
        return context;
    }

    [Test]
    [Arguments("https://openshock.app")]
    [Arguments("https://OpenShock.app")]
    [Arguments("https://openshock.app:443")]
    public async Task FrontendOrigin_IsLetThrough(string origin)
    {
        await Assert.That(Authorize("api.openshock.app", origin).Result).IsNull();
    }

    // A request without Origin does not come from a page, so it has no browser's cookies to abuse.
    [Test]
    public async Task NoOrigin_IsLetThrough()
    {
        await Assert.That(Authorize("api.openshock.app").Result).IsNull();
    }

    // A page the API serves itself, like its documentation. Behind a TLS-terminating proxy the scheme may differ.
    [Test]
    [Arguments("https://api.openshock.app")]
    [Arguments("http://api.openshock.app")]
    public async Task OwnOrigin_IsLetThrough(string origin)
    {
        await Assert.That(Authorize("api.openshock.app", origin).Result).IsNull();
    }

    [Test]
    [Arguments("https://evil.openshock.app")]
    [Arguments("http://openshock.app")]
    [Arguments("https://openshock.app:8443")]
    [Arguments("https://openshock.app.evil.example")]
    [Arguments("null")]
    [Arguments("not a uri")]
    public async Task OtherOrigin_IsRefused(string origin)
    {
        var result = Authorize("api.openshock.app", origin).Result;

        await Assert.That(result).IsNotNull();
        await Assert.That(((ObjectResult)result!).StatusCode).IsEqualTo(StatusCodes.Status403Forbidden);
    }

    [Test]
    public async Task SeveralOrigins_AreRefused()
    {
        await Assert.That(Authorize("api.openshock.app", "https://openshock.app", "https://openshock.app").Result).IsNotNull();
    }
}
