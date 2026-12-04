using Microsoft.AspNetCore.Authorization;
using OpenShock.Common.Authentication;
using OpenShock.Common.Authentication.Attributes;
using OpenShock.Common.OpenApi;

namespace OpenShock.Common.Tests.OpenApi;

public sealed class OpenApiAudiencesTests
{
    private static AuthorizeAttribute Authorize(string schemes, string? roles = null)
        => new() { AuthenticationSchemes = schemes, Roles = roles };

    private static OpenApiAudienceAttribute Marked(OpenApiAudience audience) => new(audience);

    public static IEnumerable<Func<(object[] Metadata, OpenApiAudience Expected)>> Cases()
    {
        yield return () => ([Authorize(OpenShockAuthSchemes.UserSessionCookie, "Admin")], OpenApiAudience.Frontend); // the admin controller
        yield return () => ([Authorize(OpenShockAuthSchemes.ApiToken)], OpenApiAudience.Sdk);
        yield return () => ([Authorize(OpenShockAuthSchemes.HubToken)], OpenApiAudience.Sdk);
        yield return () => ([Authorize(OpenShockAuthSchemes.UserSessionApiTokenCombo)], OpenApiAudience.Sdk);
        yield return () => ([Authorize(OpenShockAuthSchemes.UserSessionCookie)], OpenApiAudience.Frontend);
        yield return () => ([new AuthorizeAttribute()], OpenApiAudience.Frontend); // default scheme is the session cookie
        // Stacked [Authorize] (controller session-only, action adds the combo) accept the union of schemes
        yield return () => ([Authorize(OpenShockAuthSchemes.UserSessionCookie), Authorize(OpenShockAuthSchemes.UserSessionApiTokenCombo)], OpenApiAudience.Sdk);
        yield return () => ([new TrustedOriginAttribute(), Marked(OpenApiAudience.Sdk)], OpenApiAudience.Frontend);
        yield return () => ([Marked(OpenApiAudience.Sdk)], OpenApiAudience.Sdk);
        yield return () => ([Marked(OpenApiAudience.Frontend)], OpenApiAudience.Frontend);
        yield return () => ([Marked(OpenApiAudience.Frontend), Marked(OpenApiAudience.Sdk)], OpenApiAudience.Sdk); // action wins
        yield return () => ([Authorize(OpenShockAuthSchemes.UserSessionCookie), Marked(OpenApiAudience.Sdk)], OpenApiAudience.Sdk);
        // [AllowAnonymous] on the action makes the controller's token scheme irrelevant: only the marker counts
        yield return () => ([Authorize(OpenShockAuthSchemes.HubToken), new AllowAnonymousAttribute(), Marked(OpenApiAudience.Frontend)], OpenApiAudience.Frontend);
    }

    [Test]
    [MethodDataSource(nameof(Cases))]
    public async Task Classify((object[] Metadata, OpenApiAudience Expected) testCase)
    {
        await Assert.That(OpenApiAudiences.Classify(testCase.Metadata, "GET /test")).IsEqualTo(testCase.Expected);
    }

    [Test]
    public async Task Classify_AnonymousWithoutMarker_Throws()
    {
        await Assert.That(() => OpenApiAudiences.Classify([], "GET /test")).Throws<InvalidOperationException>();
        await Assert.That(() => OpenApiAudiences.Classify([Authorize(OpenShockAuthSchemes.ApiToken), new AllowAnonymousAttribute()], "GET /test"))
            .Throws<InvalidOperationException>();
        // Controller metadata precedes action metadata.
        await Assert.That(() => OpenApiAudiences.Classify([new AllowAnonymousAttribute(), Authorize(OpenShockAuthSchemes.ApiToken)], "GET /test"))
            .Throws<InvalidOperationException>();
    }
}
