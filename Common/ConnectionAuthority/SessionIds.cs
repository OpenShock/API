using OpenShock.Common.Constants;
using OpenShock.Common.Utils;

namespace OpenShock.Common.ConnectionAuthority;

public static class SessionIds
{
    /// <summary>
    /// Returns the id a session is stored under in Redis. This is the hash of the session token. Tokens in the older
    /// format (a different length) are stored unhashed, so for those the id is the token itself.
    /// </summary>
    public static string FromToken(string sessionToken)
        => sessionToken.Length == AuthConstants.GeneratedTokenLength ? HashingUtils.HashToken(sessionToken) : sessionToken;
}
