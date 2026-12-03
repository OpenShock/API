using OpenShock.Common.Constants;

namespace OpenShock.Common.Validation;

/// <summary>
/// Public share slugs: lowercase ASCII letters, digits and single hyphens, not starting or ending with a hyphen.
/// </summary>
public static class SlugValidator
{
    /// <summary>
    /// Mirrored by the ck_public_shares_slug database constraint.
    /// </summary>
    public const string PostgresPattern = "^[a-z0-9]+(-[a-z0-9]+)*$";

    public static bool IsValid(ReadOnlySpan<char> slug)
    {
        if (slug.Length is < ApiHardLimits.PublicShareSlugMinLength or > ApiHardLimits.PublicShareSlugMaxLength) return false;
        if (slug[0] == '-' || slug[^1] == '-') return false;

        var previousHyphen = false;
        foreach (var c in slug)
        {
            if (c == '-')
            {
                if (previousHyphen) return false;
                previousHyphen = true;
                continue;
            }

            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9'))) return false;
            previousHyphen = false;
        }

        return true;
    }
}
