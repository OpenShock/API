namespace OpenShock.Common.Options;

public sealed class FrontendOptions
{
    public required Uri BaseUrl { get; init; }
    public required Uri ShortUrl { get; init; }
    public required IReadOnlyCollection<string> CookieDomains { get; init; }

    /// <summary>
    /// Origins besides <see cref="BaseUrl"/> whose pages may call the endpoints that hand a browser a
    /// credential, see <c>TrustedOriginAttribute</c>. For a second frontend host; empty otherwise.
    /// </summary>
    public IReadOnlyCollection<Uri> AdditionalTrustedOrigins { get; init; } = [];

    /// <summary>Whether <paramref name="origin"/> is the frontend, going by scheme, host and port.</summary>
    public bool IsTrustedOrigin(Uri origin)
        => IsSameOrigin(origin, BaseUrl) || AdditionalTrustedOrigins.Any(trusted => IsSameOrigin(origin, trusted));

    private static bool IsSameOrigin(Uri a, Uri b)
        => Uri.Compare(a, b, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;

    /// <summary>
    /// Whether the configured <see cref="BaseUrl"/> scheme calls for auth cookies to be flagged <c>Secure</c>.
    /// This is one of two signals - the request scheme is the other, and either being HTTPS is enough - so an
    /// <c>http://</c> base URL only yields non-secure cookies on a plain-HTTP request, as in dev and integration
    /// tests, where the browser must be able to store and resend them.
    /// </summary>
    public bool CookieSecure => BaseUrl.Scheme == Uri.UriSchemeHttps;
}
