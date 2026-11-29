using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using OpenShock.Common.Constants;

namespace OpenShock.Common.Utils;

/// <summary>
/// The short code mailed to complete a signup: two groups of four uppercase letters and digits, like
/// <c>ABCD-1234</c>. It is typed into a browser that holds the signup, so it only has to be unguessable
/// within the few attempts a signup gets (<see cref="AuthConstants.SignupCodeMaxAttempts"/> per mailed
/// code), not on its own.
/// </summary>
public static class SignupCode
{
    /// <summary>Characters a code is made of.</summary>
    public const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    /// <summary>Characters in each of the two groups.</summary>
    public const int GroupLength = 4;

    public const char Separator = '-';

    /// <summary>Length of a code as mailed and stored, separator included.</summary>
    public const int Length = GroupLength * 2 + 1;

    /// <summary>
    /// What a code looks like as typed. Lowercase and a left out separator are accepted here and put right
    /// by <see cref="TryNormalize"/>: both are how people copy a code off another screen.
    /// </summary>
    public const string InputPattern = "^[A-Za-z0-9]{4}-?[A-Za-z0-9]{4}$";

    public const string Example = "ABCD-1234";

    public static string Generate()
    {
        var characters = RandomNumberGenerator.GetString(Alphabet, GroupLength * 2);
        return string.Concat(characters.AsSpan(0, GroupLength), [Separator], characters.AsSpan(GroupLength));
    }

    /// <summary>
    /// Brings a code as typed into the form it was mailed in: uppercase, with the separator. False when
    /// it is not a code at all.
    /// </summary>
    public static bool TryNormalize(string? input, [NotNullWhen(true)] out string? code)
    {
        code = null;
        if (input is null) return false;

        var typed = input.AsSpan().Trim();
        if (typed.Length == Length)
        {
            if (typed[GroupLength] != Separator) return false;
        }
        else if (typed.Length != GroupLength * 2)
        {
            return false;
        }

        Span<char> normalized = stackalloc char[Length];
        var written = 0;
        for (var i = 0; i < typed.Length; i++)
        {
            if (typed.Length == Length && i == GroupLength) continue;

            var character = char.ToUpperInvariant(typed[i]);
            if (!char.IsAsciiLetterUpper(character) && !char.IsAsciiDigit(character)) return false;

            if (written == GroupLength) normalized[written++] = Separator;
            normalized[written++] = character;
        }

        code = new string(normalized);
        return true;
    }

    /// <summary>
    /// Hash stored for a code, which must be in its mailed form (see <see cref="TryNormalize"/>). Bound to
    /// the signup it was mailed for, so a hash says nothing about any other signup.
    /// </summary>
    public static string Hash(Guid pendingSignupId, string code)
        => HashingUtils.HashToken($"{pendingSignupId:N}:{code}");
}
