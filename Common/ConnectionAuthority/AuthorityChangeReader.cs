using System.Diagnostics;

namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// Reads new entries from the <see cref="IAuthorityChangeLog"/> and passes each change to the
/// <see cref="ConnectionAuthorityRegistry"/>. It remembers the position of the last entry it read.
/// </summary>
/// <remarks>
/// <para>
/// At startup it writes a marker entry at the end of the log and reads from there. Older entries are not
/// needed, because every connection is checked when it registers.
/// </para>
/// <para>
/// The log is trimmed to a maximum length. As long as the entry at the remembered position is still in the log,
/// nothing after it was trimmed and no change was missed. If that entry is gone (this instance fell too far
/// behind, or Redis lost the log), changes may have been missed. Every connection is then checked, and reading
/// starts again from a new marker.
/// </para>
/// <para>
/// While the log cannot be read at all, this instance cannot find out that a connection should end. After
/// <see cref="ConnectionAuthorityOptions.CloseAfterLogUnreachable"/> of that, every connection is closed. This
/// repeats on every further failed read, for connections opened in the meantime.
/// </para>
/// </remarks>
public sealed class AuthorityChangeReader
{
    private const int BatchSize = 256;

    private readonly IAuthorityChangeLog _log;
    private readonly ConnectionAuthorityRegistry _registry;
    private readonly ILogger<AuthorityChangeReader> _logger;

    private LogPosition _position;

    /// <summary>The timestamp of the first failed read in the current run of failures. Null when the last read succeeded.</summary>
    private long? _unreachableSince;

    public AuthorityChangeReader(IAuthorityChangeLog log, ConnectionAuthorityRegistry registry, ILogger<AuthorityChangeReader> logger)
    {
        _log = log;
        _registry = registry;
        _logger = logger;
    }

    /// <summary>Writes the starting marker and remembers its position. Call once, before any connection is tracked.</summary>
    public async Task StartAsync() => _position = await _log.MarkAsync();

    /// <summary>
    /// Reads every entry added since the last call and signals the changes. Not safe to call concurrently. Throws
    /// when the log cannot be read; the next call continues from the same position.
    /// </summary>
    public async Task CatchUpAsync()
    {
        try
        {
            await ReadOnAsync();
            _unreachableSince = null;
        }
        catch
        {
            _unreachableSince ??= Stopwatch.GetTimestamp();

            if (Stopwatch.GetElapsedTime(_unreachableSince.Value) >= _registry.CloseAfterLogUnreachable)
            {
                // CloseAll does not wait for the connections to close, so this loop is not held up by them.
                _registry.CloseAll();
            }

            throw;
        }
    }

    private async Task ReadOnAsync()
    {
        IReadOnlyList<LogEntry> entries;
        do
        {
            entries = await _log.ReadAfterAsync(_position, BatchSize);

            // Check for trimming after every read, not before: the log can be trimmed at any moment. If the entry at
            // our position is still in the log, the entries we just read are everything that was added after it.
            var oldest = await _log.OldestAsync();
            if (oldest is not LogPosition oldestPosition || oldestPosition.CompareTo(_position) > 0)
            {
                _logger.LogWarning("The authority change log no longer reaches back to where this instance read to, checking {Count} open connection(s)", _registry.Count);

                // Write the new marker before signalling. Changes after the marker will be read from the log. Changes
                // before it are covered by the checks that SignalAll starts, because those checks begin after this point.
                _position = await _log.MarkAsync();
                _registry.SignalAll();
                return;
            }

            foreach (var entry in entries)
            {
                if (entry.Change is not null)
                {
                    _registry.Signal(entry.Change);
                }
                else if (entry.Unreadable)
                {
                    // The entry is a change but could not be deserialized, so we do not know which connections it affects.
                    _registry.SignalAll();
                }

                _position = entry.Position;
            }
        } while (entries.Count == BatchSize);
    }
}
