using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.OpenApi;
using OpenShock.Common.Authentication;
using OpenShock.Common.Authentication.Attributes;

namespace OpenShock.Common.OpenApi;

/// <summary>
/// Which OpenAPI document an endpoint is documented in. Every documented endpoint is in exactly one.
/// </summary>
public enum OpenApiAudience
{
    /// <summary>What a third-party client calls: endpoints taking an API or hub token, and anonymous endpoints marked public.</summary>
    Sdk,

    /// <summary>
    /// What only the OpenShock frontend calls: session-only endpoints (admin ones included) and the signup, login and OAuth flows.
    /// </summary>
    Frontend
}

/// <summary>
/// Puts an endpoint in the given OpenAPI document. Required on every documented anonymous endpoint, where nothing else says who
/// calls it. On an authenticated endpoint it overrides the audience its authentication schemes imply. The action's wins over the
/// controller's.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class OpenApiAudienceAttribute(OpenApiAudience audience) : Attribute
{
    public OpenApiAudience Audience { get; } = audience;
}

public static class OpenApiAudiences
{
    /// <summary>The SDK document is the default one, served at <see cref="OpenShockServiceHelper.OpenApiDocumentPath"/>.</summary>
    public const string FrontendDocumentName = "frontend";

    /// <summary>
    /// Serves the frontend document at <c>/openapi/frontend.json</c>. MapOpenApi only serves a non-default document through the
    /// <c>{documentName}</c> route value, so the path cannot be fixed.
    /// </summary>
    public const string DocumentPathPattern = "/openapi/{documentName}.json";

    public static string DocumentName(OpenApiAudience audience) => audience switch
    {
        OpenApiAudience.Sdk => OpenShockServiceHelper.OpenApiDocumentName,
        OpenApiAudience.Frontend => FrontendDocumentName,
        _ => throw new ArgumentOutOfRangeException(nameof(audience), audience, null)
    };

    /// <summary>
    /// <see cref="OpenShockServiceHelper.ConfigureOpenApi"/> restricted to the endpoints of one audience. Register one document per
    /// audience with <c>services.AddOpenApi(DocumentName(audience), Configure(audience))</c>, in the host (see ConfigureOpenApi).
    /// </summary>
    public static Action<OpenApiOptions> Configure(OpenApiAudience audience) => options =>
    {
        OpenShockServiceHelper.ConfigureOpenApi(options);
        options.ShouldInclude = description => Classify(description) == audience;
    };

    public static OpenApiAudience Classify(ApiDescription description)
        => Classify(description.ActionDescriptor.EndpointMetadata, $"{description.HttpMethod} /{description.RelativePath}");

    /// <summary>
    /// Classifies an endpoint by its metadata, ordered controller first and action last as MVC builds it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The endpoint is anonymous and carries no <see cref="OpenApiAudienceAttribute"/>.</exception>
    public static OpenApiAudience Classify(IList<object> metadata, string endpoint)
    {
        var lastAuthorize = -1;
        var lastAllowAnonymous = -1;
        for (var i = 0; i < metadata.Count; i++)
        {
            if (metadata[i] is IAuthorizeData) lastAuthorize = i;
            if (metadata[i] is IAllowAnonymous) lastAllowAnonymous = i;
        }

        // [AllowAnonymous] is ignored when a more specific [Authorize] follows it
        var anonymous = lastAuthorize < 0 || lastAllowAnonymous > lastAuthorize;
        var authorize = anonymous ? [] : metadata.OfType<IAuthorizeData>().ToArray();

        if (metadata.OfType<TrustedOriginAttribute>().Any()) return OpenApiAudience.Frontend;
        if (metadata.OfType<OpenApiAudienceAttribute>().LastOrDefault() is { } marked) return marked.Audience;

        if (anonymous)
            throw new InvalidOperationException(
                $"Anonymous endpoint {endpoint} has no [OpenApiAudience]: mark it Sdk if a third-party client would call it, Frontend otherwise.");

        // Stacked [Authorize] attributes accept the union of their schemes; none named means the default, the session cookie
        var schemes = authorize.SelectMany(data => Split(data.AuthenticationSchemes)).ToArray();
        return schemes.Any(scheme => scheme is OpenShockAuthSchemes.ApiToken or OpenShockAuthSchemes.HubToken)
            ? OpenApiAudience.Sdk
            : OpenApiAudience.Frontend;
    }

    private static IEnumerable<string> Split(string? list)
        => string.IsNullOrEmpty(list) ? [] : list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
}
