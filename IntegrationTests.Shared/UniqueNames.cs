namespace OpenShock.IntegrationTests.Shared;

/// <summary>
/// Names that cannot collide with another test's, since every test in a session shares one database.
/// </summary>
public static class UniqueNames
{
    /// <summary>Format: <c>{prefix}-{8hex}@test.org</c>.</summary>
    public static string Email(string prefix) => $"{prefix}-{Suffix()}@test.org";

    /// <summary>Lowercase <c>{prefix}{8hex}</c>.</summary>
    public static string Username(string prefix) => $"{prefix}{Suffix()}".ToLowerInvariant();

    private static string Suffix() => Guid.NewGuid().ToString("N")[..8];
}
