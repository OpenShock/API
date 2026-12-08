using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.IntegrationTests.Shared;
using StackExchange.Redis;
using TUnit.Assertions.Enums;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// Tests <see cref="RedisAuthorityChangeLog"/> against a real Redis-compatible store: the stream commands must
/// behave as <see cref="IAuthorityChangeLog"/> describes. How a reader reacts to the log is covered by the unit
/// tests, without a store.
/// </summary>
/// <remarks>
/// These tests use their own Redis database, not the one the application hosts read. They write entries (an
/// unreadable one in particular) that would make the hosts check every open connection. A test elsewhere that
/// expects a connection to close could then pass because of that check and not because of what it tests.
/// </remarks>
public sealed class AuthorityChangeLogTests
{
    /// <summary>A Redis database other than the default (0), which the hosts use.</summary>
    private const int IsolatedDatabase = 1;

    [ClassDataSource<RedisFixture>(Shared = SharedType.PerTestSession)]
    public required RedisFixture Redis { get; init; }

    private ConnectionMultiplexer _connection = null!;

    private IAuthorityChangeLog Log { get; set; } = null!;

    [Before(Test)]
    public async Task ConnectToTheIsolatedDatabase()
    {
        var options = ConfigurationOptions.Parse(Redis.Container.GetConnectionString());
        options.DefaultDatabase = IsolatedDatabase;

        _connection = await ConnectionMultiplexer.ConnectAsync(options);
        Log = new RedisAuthorityChangeLog(_connection, NullLogger<RedisAuthorityChangeLog>.Instance);
    }

    [After(Test)]
    public async Task Disconnect() => await _connection.DisposeAsync();

    [Test]
    public async Task ReadAfter_ReturnsWhatWasAppendedSince_InOrder_AndNothingFromBefore()
    {
        var before = AuthorityChange.Device(Guid.NewGuid());
        var first = AuthorityChange.Session("stored-id-" + Guid.NewGuid());
        var second = AuthorityChange.ApiToken(Guid.NewGuid());

        await Log.AppendAsync(before);
        var mark = await Log.MarkAsync();
        await Log.AppendAsync(first);
        await Log.AppendAsync(second);

        // Other tests in this class write to the same log, so keep only the changes this test wrote.
        var mine = (await Log.ReadAfterAsync(mark, 10_000))
            .Where(entry => entry.Change == before || entry.Change == first || entry.Change == second)
            .ToArray();

        await Assert.That(mine.Select(entry => entry.Change!)).IsEquivalentTo(new[] { first, second }, CollectionOrdering.Matching);
        await Assert.That(mine[0].Position.CompareTo(mine[1].Position)).IsLessThan(0);
        await Assert.That(mine[0].Position.CompareTo(mark)).IsGreaterThan(0);
    }

    [Test]
    public async Task ReadAfter_StopsAtTheCount_AndCarriesOnFromTheLastEntry()
    {
        var mark = await Log.MarkAsync();
        var changes = Enumerable.Range(0, 5).Select(_ => AuthorityChange.PublicShare(Guid.NewGuid())).ToArray();
        foreach (var change in changes) await Log.AppendAsync(change);

        var seen = new List<AuthorityChange>();
        var position = mark;
        while (true)
        {
            var batch = await Log.ReadAfterAsync(position, 2);
            await Assert.That(batch.Count).IsLessThanOrEqualTo(2);
            if (batch.Count == 0) break;

            seen.AddRange(batch.Where(entry => entry.Change is not null).Select(entry => entry.Change!));
            position = batch[^1].Position;
        }

        await Assert.That(seen.Where(changes.Contains)).IsEquivalentTo(changes);
    }

    /// <summary>
    /// A newer version can write a kind of change this version does not know. MessagePack deserializes it to null
    /// without an error. It must be reported as unreadable and not as a marker, so the reader checks every connection.
    /// </summary>
    [Test]
    public async Task ReadAfter_ChangeOfAnUnknownKind_IsUnreadable()
    {
        var mark = await Log.MarkAsync();

        // MessagePack writes a union as [key, value]. 250 is a key no AuthorityChange uses.
        var payload = MessagePackSerializer.Serialize(new object[] { 250, new object[] { Guid.NewGuid() } });
        var id = await _connection.GetDatabase().StreamAddAsync("authority-changes", "c", (RedisValue)new ReadOnlyMemory<byte>(payload));

        var entry = (await Log.ReadAfterAsync(mark, 10_000)).Single(entry => entry.Position.ToString() == id.ToString());

        await Assert.That(entry.Change).IsNull();
        await Assert.That(entry.Unreadable).IsTrue();
    }

    [Test]
    public async Task Mark_IsAnEntryWithoutAChange_AndTheLogReachesBackToIt()
    {
        var earlier = await Log.MarkAsync();
        var mark = await Log.MarkAsync();

        var entries = await Log.ReadAfterAsync(earlier, 10_000);
        var marked = entries.Single(entry => entry.Position == mark);
        await Assert.That(marked.Change).IsNull();
        await Assert.That(marked.Unreadable).IsFalse();

        var oldest = await Log.OldestAsync();
        await Assert.That(oldest).IsNotNull();
        await Assert.That(oldest!.Value.CompareTo(mark)).IsLessThanOrEqualTo(0);
    }
}
