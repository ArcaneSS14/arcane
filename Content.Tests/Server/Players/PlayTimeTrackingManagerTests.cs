// Arcane-Start
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Content.Server.Database;
using Content.Server.Players.PlayTimeTracking;
using Content.Shared.CCVar;
using Content.Shared.Players.PlayTimeTracking;
using Moq;
using NUnit.Framework;
using Robust.Shared.Asynchronous;
using Robust.Shared.Configuration;
using Robust.Shared.Exceptions;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.UnitTesting;

namespace Content.Tests.Server.Players;

[TestFixture, NonParallelizable]
public sealed class PlayTimeTrackingManagerTests
{
    private static readonly string Tracker = PlayTimeTrackingShared.TrackerOverall.Id;
    private Mock<IServerDbManager> _database = null!;
    private PlayTimeTrackingManager _manager = null!;
    private Mock<ICommonSession> _session = null!;
    private TimeSpan _now;
    private Task _shutdown = Task.CompletedTask;

    [SetUp]
    public void SetUp()
    {
        _now = TimeSpan.Zero;
        _shutdown = Task.CompletedTask;
        var dependencies = IoCManager.InitThread();
        dependencies.Clear();
        var timing = new Mock<IGameTiming>();
        timing.SetupGet(clock => clock.RealTime).Returns(() => _now);
        var log = new LogManager();
        var cfg = MockInterfaces.MakeConfigurationManager(timing.Object, log, loadCvarsFromTypes: [typeof(CCVars)]);
        cfg.SetCVar(CCVars.PlayTimeSaveInterval, 100000f);
        var taskManager = new Mock<ITaskManager>();
        taskManager.Setup(tasks => tasks.BlockWaitOnTask(It.IsAny<Task>())).Callback<Task>(task => _shutdown = task);
        _database = new Mock<IServerDbManager>();
        _database.Setup(db => db.GetPlayTimes(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PlayTime { Tracker = Tracker, TimeSpent = TimeSpan.FromSeconds(100) }]);
        _session = new Mock<ICommonSession>();
        _session.SetupGet(session => session.UserId).Returns(new NetUserId(Guid.NewGuid()));
        _session.SetupGet(session => session.Name).Returns("Playtime fixture");
        _session.SetupGet(session => session.Channel).Returns(new Mock<INetChannel>().Object);
        dependencies.RegisterInstance<ILogManager>(log);
        dependencies.RegisterInstance<IConfigurationManager>(cfg);
        dependencies.RegisterInstance<IGameTiming>(timing.Object);
        dependencies.RegisterInstance<IServerDbManager>(_database.Object);
        dependencies.RegisterInstance<IServerNetManager>(new Mock<IServerNetManager>().Object);
        dependencies.RegisterInstance<ITaskManager>(taskManager.Object);
        dependencies.RegisterInstance<IRuntimeLog>(new Mock<IRuntimeLog>().Object);
        dependencies.RegisterInstance<UserDbDataManager>(new UserDbDataManager());
        dependencies.BuildGraph();
        _manager = new PlayTimeTrackingManager();
        dependencies.InjectDependencies(_manager);
        _manager.Initialize();
        _manager.CalcTrackers += (_, trackers) => trackers.Add(Tracker);
    }

    private async Task LoadSession()
    {
        await _manager.LoadData(_session.Object, CancellationToken.None);
        _manager.Update();
    }

    private IReadOnlyList<PlayTimeUpdate> Acknowledge(int seconds)
    {
        return [new PlayTimeUpdate(_session.Object.UserId, Tracker, TimeSpan.FromSeconds(seconds))];
    }

    [Test]
    public async Task OverlappingSnapshotsKeepPendingTimeAndRefreshTheSharedTotal()
    {
        var firstAck = new TaskCompletionSource<IReadOnlyList<PlayTimeUpdate>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondAck = new TaskCompletionSource<IReadOnlyList<PlayTimeUpdate>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new List<PlayTimeWrite>();
        _database.Setup(db => db.ApplyPlayTimeWrites(It.IsAny<IReadOnlyCollection<PlayTimeWrite>>()))
            .Returns((IReadOnlyCollection<PlayTimeWrite> values) =>
            {
                foreach (var value in values)
                    writes.Add(value);
                if (writes.Count == 1)
                    return firstAck.Task;
                secondSent.SetResult();
                return secondAck.Task;
            });
        await LoadSession();
        _now = TimeSpan.FromSeconds(10);
        _manager.SaveSession(_session.Object);
        _now = TimeSpan.FromSeconds(20);
        _manager.SaveSession(_session.Object);
        Assert.That(writes, Has.Count.EqualTo(1), "The second snapshot waits for the first acknowledgement.");
        Assert.That(writes[0].Value, Is.EqualTo(TimeSpan.FromSeconds(10)), "The persisted value excludes the loaded baseline.");
        firstAck.SetResult(Acknowledge(130));
        await secondSent.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Multiple(() =>
        {
            Assert.That(writes[1].OperationId, Is.EqualTo(writes[0].OperationId));
            Assert.That(writes[1].Sequence, Is.GreaterThan(writes[0].Sequence));
            Assert.That(writes[1].Value, Is.EqualTo(TimeSpan.FromSeconds(20)));
            Assert.That(_manager.GetOverallPlaytime(_session.Object), Is.EqualTo(TimeSpan.FromSeconds(140)));
        });
        _manager.Shutdown();
        Assert.That(_shutdown.IsCompleted, Is.False);
        secondAck.SetResult(Acknowledge(140));
        await _shutdown.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.That(_manager.GetOverallPlaytime(_session.Object), Is.EqualTo(TimeSpan.FromSeconds(140)));
    }

    [Test]
    public async Task DisconnectRetainsTheSameSnapshotForRetryAndShutdown()
    {
        var retrySent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalAck = new TaskCompletionSource<IReadOnlyList<PlayTimeUpdate>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<IReadOnlyCollection<PlayTimeWrite>>();
        _database.Setup(db => db.ApplyPlayTimeWrites(It.IsAny<IReadOnlyCollection<PlayTimeWrite>>()))
            .Returns((IReadOnlyCollection<PlayTimeWrite> values) =>
            {
                requests.Add(values);
                if (requests.Count == 1)
                    return Task.FromException<IReadOnlyList<PlayTimeUpdate>>(new IOException("Lost acknowledgement"));
                retrySent.TrySetResult();
                return finalAck.Task;
            });
        await LoadSession();
        _now = TimeSpan.FromSeconds(10);
        _manager.ClientDisconnected(_session.Object);
        _manager.Shutdown();
        Assert.That(_shutdown.IsCompleted, Is.False);
        await retrySent.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Multiple(() =>
        {
            Assert.That(requests, Has.Count.EqualTo(2));
            Assert.That(requests[1], Is.SameAs(requests[0]));
        });
        finalAck.SetResult(Acknowledge(110));
        await _shutdown.WaitAsync(TimeSpan.FromSeconds(15));
        _database.Verify(db => db.ApplyPlayTimeWrites(It.IsAny<IReadOnlyCollection<PlayTimeWrite>>()), Times.Exactly(2));
    }

    [Test]
    public async Task RejectedPlaytimeWriteDoesNotBlockLaterWritesOrShutdown()
    {
        var requests = 0;
        var firstWrite = new TaskCompletionSource<IReadOnlyList<PlayTimeUpdate>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _database.Setup(db => db.ApplyPlayTimeWrites(It.IsAny<IReadOnlyCollection<PlayTimeWrite>>()))
            .Returns(() => ++requests == 1
                ? firstWrite.Task
                : Task.FromResult(Acknowledge(120)));
        await LoadSession();

        var update = new PlayTimeUpdate(_session.Object.UserId, Tracker, TimeSpan.FromSeconds(20));
        var rejected = _manager.AdjustPlayTimes([update], overwrite: false);
        _manager.Shutdown();
        Assert.That(_shutdown.IsCompleted, Is.False);

        firstWrite.SetException(new ArgumentException("Invalid adjustment"));
        var finished = await Task.WhenAny(rejected, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.That(finished, Is.SameAs(rejected));
        Assert.That(rejected.Exception?.GetBaseException(), Is.TypeOf<ArgumentException>());
        await _shutdown.WaitAsync(TimeSpan.FromSeconds(5));

        await _manager.AdjustPlayTimes([update], overwrite: false).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(requests, Is.EqualTo(2));
        Assert.That(_manager.GetOverallPlaytime(_session.Object), Is.EqualTo(TimeSpan.FromSeconds(120)));
    }

    [Test]
    public async Task SignedAdministrationAndSetStaySeparateFromSessionContributions()
    {
        var acknowledgedTotals = new Queue<int>([110, 95, 50, 55]);
        var writes = new List<PlayTimeWrite>();
        _database.Setup(db => db.ApplyPlayTimeWrites(It.IsAny<IReadOnlyCollection<PlayTimeWrite>>()))
            .Returns((IReadOnlyCollection<PlayTimeWrite> values) =>
            {
                foreach (var value in values)
                    writes.Add(value);
                return Task.FromResult(Acknowledge(acknowledgedTotals.Count > 0 ? acknowledgedTotals.Dequeue() : 55));
            });
        await LoadSession();
        _now = TimeSpan.FromSeconds(10);
        await _manager.AddTimeToOverallPlaytime(_session.Object, TimeSpan.FromSeconds(-15));
        Assert.That(_manager.GetOverallPlaytime(_session.Object), Is.EqualTo(TimeSpan.FromSeconds(95)));
        await _manager.AdjustPlayTimes([new PlayTimeUpdate(_session.Object.UserId, Tracker, TimeSpan.FromSeconds(50))], overwrite: true);
        Assert.That(_manager.GetOverallPlaytime(_session.Object), Is.EqualTo(TimeSpan.FromSeconds(50)));
        _now = TimeSpan.FromSeconds(15);
        _manager.Shutdown();
        await _shutdown.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Multiple(() =>
        {
            Assert.That(writes, Has.Count.EqualTo(4));
            Assert.That(writes[1].Kind, Is.EqualTo(PlayTimeWriteKind.Add));
            Assert.That(writes[1].Value, Is.EqualTo(TimeSpan.FromSeconds(-15)));
            Assert.That(writes[2].Kind, Is.EqualTo(PlayTimeWriteKind.Set));
            Assert.That(writes[2].Value, Is.EqualTo(TimeSpan.FromSeconds(50)));
            Assert.That(writes[3].Kind, Is.EqualTo(PlayTimeWriteKind.Contribution));
            Assert.That(writes[3].Value, Is.EqualTo(TimeSpan.FromSeconds(15)));
            Assert.That(writes[3].OperationId, Is.EqualTo(writes[0].OperationId));
            Assert.That(_manager.GetOverallPlaytime(_session.Object), Is.EqualTo(TimeSpan.FromSeconds(55)));
        });
    }

    [Test]
    public async Task AdministrativeJobsSharingATrackerKeepTheLastSelectedValue()
    {
        IReadOnlyCollection<PlayTimeWrite> sent = null!;
        _database.Setup(db => db.ApplyPlayTimeWrites(It.IsAny<IReadOnlyCollection<PlayTimeWrite>>()))
            .Returns((IReadOnlyCollection<PlayTimeWrite> values) =>
            {
                sent = values;
                return Task.FromResult(Acknowledge(120));
            });
        // Offline actions use the same queue owner without requiring a loaded player session.
        await _manager.AdjustPlayTimes([
            new PlayTimeUpdate(_session.Object.UserId, Tracker, TimeSpan.FromSeconds(10)),
            new PlayTimeUpdate(_session.Object.UserId, Tracker, TimeSpan.FromSeconds(20))], overwrite: false);
        Assert.That(sent, Has.Count.EqualTo(1));
        Assert.That(sent, Has.One.Matches<PlayTimeWrite>(write =>
            write.Kind == PlayTimeWriteKind.Add && write.Value == TimeSpan.FromSeconds(20)));
    }

}
// Arcane-End
