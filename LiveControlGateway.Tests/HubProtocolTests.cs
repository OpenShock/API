using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenShock.Common.Hubs;
using OpenShock.Common.Models;
using OpenShock.Common.Models.Services.Ota;
using OpenShock.Common.Models.WebSocket;
using OpenShock.Common.Models.WebSocket.User;
using OpenShock.Common.Services.Ota;
using OpenShock.LiveControlGateway.Controllers;
using OpenShock.LiveControlGateway.Mappers;
using OpenShock.Serialization.Types;
using ControlType = OpenShock.Common.OpenShockDb.ControlType;
using Model = OpenShock.Common.OpenShockDb.ShockerModelType;

namespace OpenShock.LiveControlGateway.Tests;

public sealed class HubProtocolTests
{
    [Test]
    public async Task OnlyLegacyPetrainerUsesShiftedRfId()
    {
        var command = new HubCommand(Model.Petrainer998DR, 123, ControlType.Vibrate, 10, 500);
        var legacy = FbsMapper.ToLegacyCommand(command);
        var current = FbsMapper.ToFbsShockerCommand(command);
        await Assert.That(legacy.Id).IsEqualTo((ushort)61);
        await Assert.That(current.Id).IsEqualTo((ushort)123);
        await Assert.That(legacy.Intensity).IsEqualTo(current.Intensity);
        await Assert.That(legacy.Duration).IsEqualTo(current.Duration);
        await Assert.That(legacy.Type).IsEqualTo(current.Type);
        await Assert.That(FbsMapper.ToLegacyCommand(command with { Model = Model.CaiXianlin }).Id)
            .IsEqualTo((ushort)123);
    }

    [Test]
    public async Task ProgressIsBroadcastEveryTimeButOnlyTransitionsTheMatchingUpdateOnce()
    {
        var receiver = new Receiver();
        await using var services = new ServiceCollection().AddSingleton<IOtaService>(receiver).BuildServiceProvider();
        var session = new HubOtaSession(Guid.NewGuid(), receiver, services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance);
        await session.Handle(new OtaEvent.Started(42, new SemVersion(1, 2, 3)), default);
        await session.Handle(new OtaEvent.Progress(41, default, 10), default);
        await session.Handle(new OtaEvent.Progress(42, default, 20), default);
        await session.Handle(new OtaEvent.Progress(42, default, 30), default);
        await Assert.That(receiver.Notifications).IsEqualTo(3);
        await Assert.That(receiver.Transitions).IsEquivalentTo(new[] { 42 });
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NormalBootOnlyReportsRollbackForUnfinishedUpdate(bool unfinished)
    {
        var receiver = new Receiver { Unfinished = unfinished };
        await using var services = new ServiceCollection().AddSingleton<IOtaService>(receiver).BuildServiceProvider();
        var session = new HubOtaSession(Guid.NewGuid(), receiver, services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance);
        await session.Handle(new OtaEvent.Boot(0, FirmwareBootType.Normal), default);
        await session.Handle(new OtaEvent.Boot(42, FirmwareBootType.Normal), default);
        await Assert.That(receiver.Rollbacks).IsEqualTo(unfinished ? 1 : 0);
        await Assert.That(receiver.Errors).IsEqualTo(receiver.Rollbacks);
    }

    private sealed class Receiver : IUserHub, IOtaService
    {
        public int Notifications, Rollbacks, Errors;
        public List<int> Transitions { get; } = [];
        public bool Unfinished { get; init; }

        public Task Progress(Guid hub, int id, CancellationToken ct) { Transitions.Add(id); return Task.CompletedTask; }
        public Task OtaInstallProgress(Guid hub, int id, OtaUpdateProgressTask task, float value) { Notifications++; return Task.CompletedTask; }
        public Task OtaRollback(Guid hub, int id) { Rollbacks++; return Task.CompletedTask; }
        public Task Error(Guid hub, int id, bool fatal, string message, CancellationToken ct) { Errors++; return Task.CompletedTask; }
        public Task<bool> UpdateUnfinished(Guid hub, int id, CancellationToken ct) => Task.FromResult(Unfinished);
        public Task Started(Guid hub, int id, SemVersion version, CancellationToken ct) => Task.CompletedTask;
        public Task OtaInstallStarted(Guid hub, int id, SemVersion version) => Task.CompletedTask;
        public Task<bool> Success(Guid hub, int id, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyCollection<OtaItem>> GetUpdates(Guid hub, CancellationToken ct) => throw new NotSupportedException();
        public Task OtaInstallFailed(Guid hub, int id, bool fatal, string message) => throw new NotSupportedException();
        public Task OtaInstallSucceeded(Guid hub, int id) => throw new NotSupportedException();
        public Task LiveControlActive(ControlLogSender sender, IEnumerable<LiveControlActivity> shockers) => throw new NotSupportedException();
        public Task Welcome(string connectionId) => throw new NotSupportedException();
        public Task DeviceStatus(IList<DeviceOnlineState> states) => throw new NotSupportedException();
        public Task Log(ControlLogSender sender, IEnumerable<ControlLog> logs) => throw new NotSupportedException();
        public Task DeviceUpdate(Guid hub, DeviceUpdateType type) => throw new NotSupportedException();
    }
}
