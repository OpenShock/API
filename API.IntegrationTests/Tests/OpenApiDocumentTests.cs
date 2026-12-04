using System.Net;
using System.Text.Json;

namespace OpenShock.API.IntegrationTests.Tests;

public sealed class OpenApiDocumentTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    /// <summary>Every operation in the document as "METHOD /path".</summary>
    private async Task<string[]> GetOperationsAsync(string documentPath)
    {
        using var client = WebApplicationFactory.CreateClient();

        var response = await client.GetAsync(documentPath);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("paths").EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject().Select(method => $"{method.Name.ToUpperInvariant()} {path.Name}"))
            .ToArray();
    }

    [Test]
    public async Task SdkDocument_HasTokenAndPublicEndpointsOnly()
    {
        var operations = await GetOperationsAsync("/openapi.json");
        var paths = operations.Select(operation => operation[(operation.IndexOf(' ') + 1)..]).ToArray();

        await Assert.That(operations).Contains("GET /1/shockers/own"); // API token
        await Assert.That(operations).Contains("POST /2/shockers/control"); // API token, newest version only
        await Assert.That(operations).Contains("GET /1/device/self"); // hub token
        await Assert.That(operations).Contains("GET /1/public/shares/links/{publicShareId}"); // anonymous, marked Sdk

        await Assert.That(paths).DoesNotContain("/2/account/login");
        await Assert.That(paths).DoesNotContain("/1/account/username/check");
        await Assert.That(paths).DoesNotContain("/1/sessions"); // session cookie only
        await Assert.That(paths.Where(path => path.Contains("/admin/"))).IsEmpty();
    }

    [Test]
    public async Task FrontendDocument_IsSdkDocumentPlusFrontendOnlyAndAdminEndpoints()
    {
        var sdk = await GetOperationsAsync("/openapi.json");
        var frontend = await GetOperationsAsync("/openapi/frontend.json");

        await Assert.That(sdk.Except(frontend)).IsEmpty();

        var frontendOnly = frontend.Except(sdk).ToArray();
        await Assert.That(frontendOnly).Contains("POST /2/account/signup");
        await Assert.That(frontendOnly).Contains("POST /2/account/login");
        await Assert.That(frontendOnly).Contains("DELETE /1/account"); // session only, while GET /1/account also takes an API token
        await Assert.That(frontendOnly).Contains("GET /1/sessions");
        await Assert.That(frontendOnly).Contains("GET /1/admin/users");
        await Assert.That(frontendOnly).Contains("GET /1/admin/users/{userId}");
    }

    [Test]
    [Arguments("/openapi.json")]
    [Arguments("/openapi/frontend.json")]
    public async Task GetOpenApiDocument_IncludesXmlDocsTheBuiltInSupportLeavesOut(string documentPath)
    {
        using var client = WebApplicationFactory.CreateClient();

        using var doc = JsonDocument.Parse(await client.GetStringAsync(documentPath));

        // Every tag is described by the <summary> of its controller
        var undescribedTags = doc.RootElement.GetProperty("tags").EnumerateArray()
            .Where(tag => !tag.TryGetProperty("description", out var description) || string.IsNullOrWhiteSpace(description.GetString()))
            .Select(tag => tag.GetProperty("name").GetString())
            .ToArray();
        await Assert.That(undescribedTags).IsEmpty();
    }

    [Test]
    public async Task GetOpenApiDocument_FillsDocumentedResponsesWithoutProducesResponseType()
    {
        using var client = WebApplicationFactory.CreateClient();

        using var doc = JsonDocument.Parse(await client.GetStringAsync("/openapi/frontend.json"));

        // A documented <response code="500"> without a [ProducesResponseType]
        var linkShareCode = doc.RootElement.GetProperty("paths").GetProperty("/1/shares/code/{shareCodeId}").GetProperty("post");
        var description = linkShareCode.GetProperty("responses").GetProperty("500").GetProperty("description").GetString();
        await Assert.That(description).IsEqualTo("Error while linking share code to your account");
    }
}
