namespace OpenShock.Common.ConnectionAuthority;

public sealed class ConnectionAuthorityOptions
{
    /// <summary>
    /// How long a connection's last successful check stays good. Changes normally reach a connection at once
    /// through Redis; this bounds how long one can go on, or an idle one stay open, when that message was lost.
    /// </summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How often the log of announced changes is read when nothing said there was something new. Bounds how long
    /// a change waits when the message that says so was lost.
    /// </summary>
    public TimeSpan CatchUpInterval { get; set; } = TimeSpan.FromSeconds(5);
}
