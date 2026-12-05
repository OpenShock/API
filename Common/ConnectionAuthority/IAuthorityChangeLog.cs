namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// The changes in authority that were announced, in order, kept for a while. What makes an announcement reach an
/// instance that was not listening when it was made: every instance reads on from where it got to.
/// </summary>
public interface IAuthorityChangeLog
{
    /// <summary>
    /// Add a change and tell everyone reading that there is something new. Throws when the log cannot be reached;
    /// to announce a change without having to handle that, use <see cref="AuthorityChangeAnnouncer"/>.
    /// </summary>
    Task AppendAsync(AuthorityChange change);

    /// <summary>
    /// Put a mark at the end of the log and return where it is, as a place to read on from. A mark is an entry
    /// like any other, so it also tells a reader later whether the log still reaches back that far.
    /// </summary>
    Task<LogPosition> MarkAsync();

    /// <summary>Where the oldest entry still in the log is, null when the log is empty or gone.</summary>
    Task<LogPosition?> OldestAsync();

    /// <summary>Up to <paramref name="count"/> entries after <paramref name="position"/>, oldest first.</summary>
    Task<IReadOnlyList<LogEntry>> ReadAfterAsync(LogPosition position, int count);
}

/// <summary>A place in the log. Later entries compare greater.</summary>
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
/// <param name="Position">Where the entry is.</param>
/// <param name="Change">The change it announces, null for a mark and for an entry that could not be read.</param>
/// <param name="Unreadable">The entry announces a change, but which one could not be read.</param>
public readonly record struct LogEntry(LogPosition Position, AuthorityChange? Change, bool Unreadable = false);
