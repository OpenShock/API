namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// An ordered log of authority changes that keeps a limited number of recent entries. Each instance remembers the
/// position of the last entry it read, so an instance that was disconnected can read the entries it missed.
/// Implemented as a Redis stream, see <see cref="RedisAuthorityChangeLog"/>.
/// </summary>
public interface IAuthorityChangeLog
{
    /// <summary>
    /// Appends a change and notifies the instances that there is a new entry. Throws when Redis cannot be reached.
    /// Callers that must not fail should use <see cref="AuthorityChangeAnnouncer"/> instead.
    /// </summary>
    Task AppendAsync(AuthorityChange change);

    /// <summary>
    /// Appends a marker entry and returns its position. A reader starts reading after the marker. Because the
    /// marker is a real entry, the reader can later see whether the log has been trimmed past it.
    /// </summary>
    Task<LogPosition> MarkAsync();

    /// <summary>The position of the oldest entry still in the log. Null when the log is empty or does not exist.</summary>
    Task<LogPosition?> OldestAsync();

    /// <summary>Returns up to <paramref name="count"/> entries after <paramref name="position"/>, oldest first.</summary>
    Task<IReadOnlyList<LogEntry>> ReadAfterAsync(LogPosition position, int count);
}

/// <summary>The position of an entry in the log (a Redis stream id). A later entry has a greater position.</summary>
public readonly record struct LogPosition(long Milliseconds, long Sequence) : IComparable<LogPosition>
{
    public int CompareTo(LogPosition other)
    {
        var byTime = Milliseconds.CompareTo(other.Milliseconds);
        return byTime != 0 ? byTime : Sequence.CompareTo(other.Sequence);
    }

    public static bool TryParse(string? id, out LogPosition position)
    {
        position = default;
        if (id is null) return false;

        var dash = id.IndexOf('-');
        if (dash <= 0) return false;
        if (!long.TryParse(id.AsSpan(0, dash), out var milliseconds) || !long.TryParse(id.AsSpan(dash + 1), out var sequence)) return false;

        position = new LogPosition(milliseconds, sequence);
        return true;
    }

    public override string ToString() => $"{Milliseconds}-{Sequence}";
}

/// <summary>One entry of the log.</summary>
/// <param name="Position">The entry's position.</param>
/// <param name="Change">The change. Null for a marker, and for an entry that could not be deserialized.</param>
/// <param name="Unreadable">True when the entry is a change that could not be deserialized.</param>
public readonly record struct LogEntry(LogPosition Position, AuthorityChange? Change, bool Unreadable = false);
