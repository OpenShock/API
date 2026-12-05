namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// Reads the <see cref="IAuthorityChangeLog"/> on from where this instance got to and signals each change to the
/// <see cref="ConnectionAuthorityRegistry"/>.
/// </summary>
/// <remarks>
/// It starts at a mark it puts at the end of the log. Changes from before that need no reading: a connection is
/// checked when it registers. While the mark, or whatever was read last, is still in the log, nothing after it
/// was trimmed away and reading on misses nothing. Once it is not (this instance fell too far behind, or the log
/// was lost with the store), what was missed is unknown, so every connection is checked and reading starts over
/// from a new mark.
/// </remarks>
public sealed class AuthorityChangeReader
{
    private const int BatchSize = 256;

    private readonly IAuthorityChangeLog _log;
    private readonly ConnectionAuthorityRegistry _registry;
    private readonly ILogger<AuthorityChangeReader> _logger;

    private LogPosition _position;

    public AuthorityChangeReader(IAuthorityChangeLog log, ConnectionAuthorityRegistry registry, ILogger<AuthorityChangeReader> logger)
    {
        _log = log;
        _registry = registry;
        _logger = logger;
    }

    /// <summary>Decide where reading starts. Call once, before any connection is tracked.</summary>
    public async Task StartAsync() => _position = await _log.MarkAsync();

    /// <summary>
    /// Signal everything announced since the last call. Not safe to call concurrently. Throws when the log cannot
    /// be reached; calling again later carries on from the same place.
    /// </summary>
    public async Task CatchUpAsync()
    {
        var oldest = await _log.OldestAsync();
        if (oldest is not { } oldestPosition || oldestPosition.CompareTo(_position) > 0)
        {
            _logger.LogWarning("The authority change log no longer reaches back to where this instance read to, checking {Count} open connection(s)", _registry.Count);

            // The mark first: a change announced from here on is read, and one from before it is seen by the
            // checks, which start after this.
            _position = await _log.MarkAsync();
            _registry.SignalAll();
            return;
        }

        IReadOnlyList<LogEntry> entries;
        do
        {
            entries = await _log.ReadAfterAsync(_position, BatchSize);

            foreach (var entry in entries)
            {
                if (entry.Change is { } change)
                {
                    _registry.Signal(change);
                }
                else if (entry.Unreadable)
                {
                    // What changed is unknown, so anything may have.
                    _registry.SignalAll();
                }

                _position = entry.Position;
            }
        } while (entries.Count == BatchSize);
    }
}
