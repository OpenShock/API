namespace OpenShock.Common.Options;

public sealed class FrontendOptions
{
    public IReadOnlyCollection<string> AdditionalOrigins { get; init; } = [];

    internal static string[] ReadAdditionalOrigins(IConfigurationSection frontend)
    {
        var values = (frontend["AdditionalOrigins"] ?? "").Split(',',
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return values.Select(value =>
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var url) ||
                url.Scheme is not ("https" or "http") || url.UserInfo.Length != 0 ||
                url.PathAndQuery != "/" || url.Fragment.Length != 0 || value.Contains('*'))
                throw new InvalidOperationException("Frontend AdditionalOrigins requires comma-separated HTTP(S) origins without paths or wildcards.");

            return url.GetLeftPart(UriPartial.Authority);
        }).ToArray();
    }

    public required Uri BaseUrl { get; init; }
    public required Uri ShortUrl { get; init; }
    public required IReadOnlyCollection<string> CookieDomains { get; init; }

    /// <summary>
    /// Whether <paramref name="origin"/> is the frontend, going by scheme, host and port. See
    /// <c>TrustedOriginAttribute</c>.
    /// </summary>
    public bool IsFrontendOrigin(Uri origin)
        => Uri.Compare(origin, BaseUrl, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0 ||
           AdditionalOrigins.Contains(origin.GetLeftPart(UriPartial.Authority), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the configured <see cref="BaseUrl"/> scheme calls for auth cookies to be flagged <c>Secure</c>.
    /// This is one of two signals - the request scheme is the other, and either being HTTPS is enough - so an
    /// <c>http://</c> base URL only yields non-secure cookies on a plain-HTTP request, as in dev and integration
    /// tests, where the browser must be able to store and resend them.
    /// </summary>
    public bool CookieSecure => BaseUrl.Scheme == Uri.UriSchemeHttps;
}
