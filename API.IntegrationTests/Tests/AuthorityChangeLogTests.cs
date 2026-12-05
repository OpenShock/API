using Microsoft.Extensions.DependencyInjection;
using OpenShock.Common.ConnectionAuthority;

namespace OpenShock.API.IntegrationTests.Tests;

/// <summary>
/// The authority change log against the real store. What a reader makes of the log is covered without a store
/// in the unit tests; this is about the stream commands doing what the log promises.
/// </summary>
public sealed class AuthorityChangeLogTests
{
    [ClassDataSource<WebApplicationFactory>(Shared = SharedType.PerTestSession)]
    public required WebApplicationFactory WebApplicationFactory { get; init; }

    private IAuthorityChangeLog Log => WebApplicationFactory.Services.GetRequiredService<IAuthorityChangeLog>();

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

        // Other tests announce changes into the same log, so look only at the ones made here.
        var mine = (await Log.ReadAfterAsync(mark, 10_000))
            .Where(entry => entry.Change == before || entry.Change == first || entry.Change == second)
            .ToArray();

        await Assert.That(mine.Select(entry => entry.Change!)).IsEquivalentTo(new[] { first, second });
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
