namespace OpenShock.Common.ConnectionAuthority;

/// <summary>Bound to <see cref="SectionName"/>, so each value can be set per environment.</summary>
public sealed class ConnectionAuthorityOptions
{
    public const string SectionName = "OpenShock:ConnectionAuthority";

    /// <summary>
    /// How long a connection's last successful check stays good when nothing was announced for it. Every change
    /// is announced and reaches a connection within seconds, and a grant that expires is checked when it does, so
    /// this is not what normally ends a connection. It is the backstop for a change that was never announced: one
    /// written past the application, or one still waiting to be announced when its process ended. Each open
    /// connection costs one lookup per interval.
    /// </summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The same as <see cref="Interval"/>, for live control connections. Shorter, because going on with authority
    /// that is gone means still controlling someone's shockers, and there are few of these connections.
    /// </summary>
    public TimeSpan LiveControlInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How often the log of announced changes is read when nothing said there was something new. Bounds how long
    /// a change waits when the message that says so was lost.
    /// </summary>
    public TimeSpan CatchUpInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long the log of announced changes may be out of reach before every connection on this instance is
    /// closed. Without the log nothing here can learn that a connection should end, so past this they are ended
    /// instead; clients connect again once it is back. Long enough to sit out a restart or failover of the store.
    /// Zero closes them at the first failed read.
    /// </summary>
    public TimeSpan CloseAfterLogUnreachable { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long a connection may stay open after a change was announced for it while the check that change calls
    /// for keeps failing. It may do nothing in that time, but is still sent what is pushed to its user or public
    /// share, and whether it still should be is exactly what cannot be looked up. Past this it is closed instead;
    /// the client connects again once the check can be made. Long enough to sit out a restart or failover of the
    /// database. Zero closes it at the first sweep after a failed check.
    /// </summary>
    public TimeSpan CloseAfterChangeUnchecked { get; set; } = TimeSpan.FromSeconds(15);
}
