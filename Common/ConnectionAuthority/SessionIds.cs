using OpenShock.Common.Constants;
using OpenShock.Common.Utils;

namespace OpenShock.Common.ConnectionAuthority;

public static class SessionIds
{
    /// <summary>The id a session is stored under in Redis: the hash of its token (old tokens are stored as they are).</summary>
    public static string FromToken(string sessionToken)
        => sessionToken.Length == AuthConstants.GeneratedTokenLength ? HashingUtils.HashToken(sessionToken) : sessionToken;
}
