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
}
