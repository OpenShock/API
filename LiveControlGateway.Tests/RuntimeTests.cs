using System.Collections.Frozen;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenShock.Common.ConnectionAuthority;
using OpenShock.Common.Models;
using OpenShock.Common.OpenShockDb;
using OpenShock.LiveControlGateway.LifetimeManager;

namespace OpenShock.LiveControlGateway.Tests;

public sealed class RuntimeTests
{
    [Test]
    public async Task RenamePreservesExclusivityButReroutingDoesNot()
    {
        var config = new ShockerConfiguration(Guid.NewGuid(), Guid.NewGuid(), "old", 1, ShockerModelType.PetTrainer);
        var before = ShockerState.Reconcile(config, null);
        var now = DateTimeOffset.UtcNow;
        before.Runtime.ApplyCommand(ControlType.Vibrate, true, 500, now);
        var renamed = ShockerState.Reconcile(config with { Name = "new" }, before);
        await Assert.That(renamed.Runtime.ExclusiveUntil).IsEqualTo(now.AddMilliseconds(500));
        foreach (var next in new[] { config with { RfId = 2 }, config with { OwnerId = Guid.NewGuid() },
                     config with { Model = ShockerModelType.CaiXianlin } })
            await Assert.That(ShockerState.Reconcile(next, before).Runtime.ExclusiveUntil).IsEqualTo(DateTimeOffset.MinValue);
    }

    private sealed class Resolver : IGrantResolver, IAuthorizedConnection
    {
        public Grant Current { get; set; } = Grant.Empty;
        public Task<Grant?> ResolveAsync(ConnectionSubject subject, CancellationToken ct) => Task.FromResult<Grant?>(Current);
        public Task CloseAsync(RevokeReason reason) => Task.CompletedTask;
    }

    [Test]
    public async Task CachedFrameSurvivesEquivalentRefreshButNotStopOrRevocation()
    {
        var resolver = new Resolver();
        await using var services = new ServiceCollection().AddSingleton<IGrantResolver>(resolver).BuildServiceProvider();
        var registry = new ConnectionAuthorityRegistry(services.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Options.Options.Create(new ConnectionAuthorityOptions
            {
                Interval = TimeSpan.FromMinutes(1), LiveControlInterval = TimeSpan.FromMinutes(1)
            }), NullLogger<ConnectionAuthorityRegistry>.Instance);
        var id = Guid.NewGuid();
        var account = Guid.NewGuid();
        using var handle = registry.Track(new LiveControlSubject(new SessionCredential(account, "test"),
            Guid.NewGuid(), Guid.NewGuid()), resolver);
        var access = new ShockerGrant(false, new SharePermsAndLimits
        {
            Shock = false, Vibrate = true, Sound = false, Live = true, Duration = null, Intensity = null
        });
        var allowed = new Grant
        {
            Shockers = new Dictionary<Guid, ShockerGrant> { [id] = access }.ToFrozenDictionary()
        };
        resolver.Current = allowed;
        await handle.RefreshAsync();
        var now = DateTimeOffset.UtcNow;
        var sender = new ControlLogSender
        {
            Id = account, ConnectionId = "test", Name = "test", CustomName = null,
            Image = new Uri("https://example.org"), AdditionalItems = []
        };
        var state = new ShockerRuntimeState();
        var frame = new LiveFrame(ControlType.Vibrate, 10, sender, now.AddSeconds(1), handle,
            new ShockerGrant(false, access.PermsAndLimits with { }), null);
        state.SetFrame(frame);
        await Assert.That(state.ReadFrame(id, now)).IsNotNull();
        state.ApplyCommand(ControlType.Stop, false, 300, now);
        await Assert.That(state.ReadFrame(id, now)).IsNull();
        state.SetFrame(frame);
        resolver.Current = Grant.Empty;
        await handle.RefreshAsync();
        await Assert.That(state.ReadFrame(id, now)).IsNull();
        resolver.Current = allowed;
        await handle.RefreshAsync();
        await Assert.That(state.ReadFrame(id, now)).IsNull();
    }
}
