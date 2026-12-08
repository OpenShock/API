using MessagePack;
using OpenShock.Common.Services.RedisPubSub;
using StackExchange.Redis;

namespace OpenShock.Common.ConnectionAuthority;

/// <summary>
/// The change log as a Redis stream. A pub/sub message is lost if nobody is listening when it is sent. A stream
/// entry stays until the stream is trimmed, so an instance that was disconnected can still read it.
/// </summary>
public sealed class RedisAuthorityChangeLog : IAuthorityChangeLog
{
    private static readonly RedisKey Key = "authority-changes";

    private const string ChangeField = "c";
    private const string MarkField = "m";

    /// <summary>
    /// The approximate number of entries the stream keeps. An instance that falls further behind than this cannot
    /// know which changes it missed, so it checks all its connections, see <see cref="AuthorityChangeReader"/>.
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
            // The stream entry holds the change. This pub/sub message is only a wake-up, so instances read the
            // stream now and do not wait for their next timed read.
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

        // The entry deserialized to null: a kind of change added by a newer version that this version does not know.
        // It is reported as unreadable, which makes the reader check every connection.
        _logger.LogWarning("The authority change at [{Position}] is of a kind this version does not know", position);
        return new LogEntry(position, Change: null, Unreadable: true);
    }

    private static LogPosition Parse(RedisValue id) =>
        LogPosition.TryParse(id, out var position) ? position : throw new FormatException($"Unexpected stream id '{id}'");
}
