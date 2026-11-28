using System.Security.Cryptography;
using OpenShock.Common.Constants;

namespace OpenShock.Common.Utils;

/// <summary>
/// The short numeric code mailed to complete a signup. It is typed into a browser that holds the signup,
/// so it only has to be unguessable within the few attempts a signup gets
/// (<see cref="AuthConstants.ActivationCodeMaxAttempts"/> per mailed code), not on its own.
/// </summary>
public static class ActivationCode
{
    private static readonly int Exclusive = (int)Math.Pow(10, AuthConstants.ActivationCodeLength);

    public static string Generate()
        => RandomNumberGenerator.GetInt32(Exclusive).ToString($"D{AuthConstants.ActivationCodeLength}");

    /// <summary>
    /// Hash stored for a code. Bound to the signup it was mailed for: with so few possible codes, a bare
    /// hash would be the same for every signup that happened to get the same digits.
    /// </summary>
    public static string Hash(Guid pendingSignupId, string code)
        => HashingUtils.HashToken($"{pendingSignupId:N}:{code}");

    /// <summary>Whether <paramref name="code"/> has the shape of a code at all, before anything is looked up.</summary>
    public static bool IsWellFormed(string? code)
        => code is { Length: AuthConstants.ActivationCodeLength } && code.All(char.IsAsciiDigit);
}
