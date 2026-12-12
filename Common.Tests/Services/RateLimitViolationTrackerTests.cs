using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using OpenShock.Common.Services.RateLimiting;

namespace OpenShock.Common.Tests.Services;

public class RateLimitViolationTrackerTests
{
    [Test]
    public async Task DescribeEndpoint_IsTheMethodAndTheRouteTemplate_NotThePath()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/1/shockers/0198a3e2-7c11-7abc-8def-0123456789ab/pause";
        context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/{version:apiVersion}/shockers/{shockerId}/pause"), 0, null, null));

        await Assert.That(RateLimitViolationTracker.DescribeEndpoint(context)).IsEqualTo("POST /{version:apiVersion}/shockers/{shockerId}/pause");
    }

    [Test]
    public async Task DescribeEndpoint_WithoutARoute_SaysSo()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/nothing/here";

        await Assert.That(RateLimitViolationTracker.DescribeEndpoint(context)).IsEqualTo("GET (no route)");
    }

    [Test]
    public async Task DescribeEndpoint_IsCutToALengthThatFitsACounter()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/" + new string('a', 1000)), 0, null, null));

        await Assert.That(RateLimitViolationTracker.DescribeEndpoint(context).Length).IsEqualTo(256);
    }
}
