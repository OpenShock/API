namespace OpenShock.Common.ConnectionAuthority;

/// <summary>Settings for the connection authority, read from the <see cref="SectionName"/> configuration section.</summary>
public sealed class ConnectionAuthorityOptions
{
    public const string SectionName = "OpenShock:ConnectionAuthority";

    /// <summary>
    /// How often each connection is checked when no change arrived for it. One database lookup per open connection
    /// per interval.
    /// </summary>
    /// <remarks>
    /// This is a backstop and not the normal way a connection ends. Announced changes reach a connection within
    /// seconds, and expired grants are noticed when they expire. The interval only bounds how long a connection
    /// survives a change that was never announced: one written directly to the database, or one still waiting to be
    /// announced when its process died.
    /// </remarks>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The same as <see cref="Interval"/>, for live control connections. It is shorter because a live control
    /// connection that wrongly stays open can still control someone's shockers, and there are few of them.
    /// </summary>
    public TimeSpan LiveControlInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How often the change log is read when no "new entry" message arrived. If that message is lost, a change
    /// waits at most this long. At least one millisecond: the wait is measured in whole milliseconds, so anything
    /// shorter would make the reader loop without pause.
    /// </summary>
    public TimeSpan CatchUpInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long the change log may be unreadable before every connection on this instance is closed. Without the
    /// log, the instance cannot find out that a connection should end. Clients reconnect once Redis is back.
    /// The default is long enough to survive a Redis restart or failover. Zero closes the connections at the first
    /// failed read.
    /// </summary>
    public TimeSpan CloseAfterLogUnreachable { get; set; } = TimeSpan.FromSeconds(15);
}
