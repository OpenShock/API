using MessagePack;
using OpenShock.Common.Services.RedisPubSub;
using StackExchange.Redis;

namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// The log as a Redis stream. Unlike a pub/sub message, an entry stays until the stream is trimmed, so an
/// instance that was not listening reads it later.
/// </summary>
public sealed class RedisAuthorityChangeLog : IAuthorityChangeLog
{
    private static readonly RedisKey Key = "authority-changes";

    private const string ChangeField = "c";
    private const string MarkField = "m";

    /// <summary>
    /// How many entries are kept, roughly. An instance that falls further behind than this cannot tell what it
    /// missed and checks all its connections instead, see <see cref="AuthorityChangeReader"/>.
    /// </summary>
    private const int MaxLength = 10_000;

    private readonly IDatabase _db;
    private readonly ISubscriber _subscriber;
    private readonly ILogger<RedisAuthorityChangeLog> _logger;

    public RedisAuthorityChangeLog(IConnectionMultiplexer connectionMultiplexer, ILogger<RedisAuthorityChangeLog> logger)
    {
        _db = connectionMultiplexer.GetDatabase();
        _subscriber = connectionMultiplexer.GetSubscriber();
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task AppendAsync(AuthorityChange change)
    {
        await AddAsync(ChangeField, (RedisValue)new ReadOnlyMemory<byte>(MessagePackSerializer.Serialize(change)));

        try
        {
            // The entry is what carries the change. This only says there is something new to read, so that
            // nobody has to wait for their next look at the log.
            await _subscriber.PublishAsync(RedisChannels.AuthorityChanged, RedisValue.EmptyString);
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Failed to say that there is a new authority change; it is read a little later");
        }
    }

    /// <inheritdoc />
    public async Task<LogPosition> MarkAsync() => Parse(await AddAsync(MarkField, 1));

    /// <inheritdoc />
    public async Task<LogPosition?> OldestAsync()
    {
        var entries = await _db.StreamRangeAsync(Key, count: 1);
        return entries.Length == 0 ? null : Parse(entries[0].Id);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LogEntry>> ReadAfterAsync(LogPosition position, int count)
    {
        var entries = await _db.StreamReadAsync(Key, position.ToString(), count);

        var result = new LogEntry[entries.Length];
        for (var i = 0; i < entries.Length; i++)
        {
            result[i] = Read(entries[i]);
        }

        return result;
    }

    private Task<RedisValue> AddAsync(RedisValue field, RedisValue value) =>
        _db.StreamAddAsync(Key, field, value, maxLength: MaxLength, useApproximateMaxLength: true);

    private LogEntry Read(StreamEntry entry)
    {
        var position = Parse(entry.Id);

        var payload = entry[ChangeField];
        if (payload.IsNull) return new LogEntry(position, Change: null);

        AuthorityChange? change;
        try
        {
            change = MessagePackSerializer.Deserialize<AuthorityChange?>((ReadOnlyMemory<byte>)payload);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to read the authority change at [{Position}]", position);
            return new LogEntry(position, Change: null, Unreadable: true);
        }

        if (change is not null) return new LogEntry(position, change);

        // A kind of change this version does not know, written by a newer one: it reads as nothing, not as an error.
        _logger.LogWarning("The authority change at [{Position}] is of a kind this version does not know", position);
        return new LogEntry(position, Change: null, Unreadable: true);
    }

    private static LogPosition Parse(RedisValue id) =>
        LogPosition.TryParse(id, out var position) ? position : throw new FormatException($"Unexpected stream id '{id}'");
}
