using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.OpenApi;
using OpenShock.Common.Authentication;
using OpenShock.Common.Authentication.Attributes;

namespace OpenShock.Common.OpenApi;

/// <summary>
/// Who calls an endpoint. Decides whether it is in the SDK document; the frontend document has every documented endpoint.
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
/// Sets an endpoint's audience. Required on every documented anonymous endpoint, where nothing else says who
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
    /// <summary>
    /// Name of the complete document, every documented endpoint, which the frontend generates its client from. The SDK document,
    /// its third-party subset, is the default one, served at <see cref="OpenShockServiceHelper.OpenApiDocumentPath"/>.
    /// </summary>
    public const string FrontendDocumentName = "frontend";

    /// <summary>
    /// Serves the frontend document at <c>/openapi/frontend.json</c>. MapOpenApi only serves a non-default document through the
    /// <c>{documentName}</c> route value, so the path cannot be fixed.
    /// </summary>
    public const string DocumentPathPattern = "/openapi/{documentName}.json";

    /// <summary>
    /// <see cref="OpenShockServiceHelper.ConfigureOpenApi"/> for the SDK document: only <see cref="OpenApiAudience.Sdk"/> endpoints.
    /// Register it in the host (see ConfigureOpenApi) under <see cref="OpenShockServiceHelper.OpenApiDocumentName"/>.
    /// </summary>
    public static void ConfigureSdkDocument(OpenApiOptions options)
    {
        OpenShockServiceHelper.ConfigureOpenApi(options);
        options.ShouldInclude = description => Classify(description) == OpenApiAudience.Sdk;
    }

    /// <summary>
    /// <see cref="OpenShockServiceHelper.ConfigureOpenApi"/> for the frontend document: every documented endpoint. Each is still
    /// classified, so this document fails to generate on an unmarked anonymous endpoint just like the SDK one.
    /// Register it in the host (see ConfigureOpenApi) under <see cref="FrontendDocumentName"/>.
    /// </summary>
    public static void ConfigureFrontendDocument(OpenApiOptions options)
    {
        OpenShockServiceHelper.ConfigureOpenApi(options);
        options.ShouldInclude = description =>
        {
            Classify(description);
            return true;
        };
    }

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
