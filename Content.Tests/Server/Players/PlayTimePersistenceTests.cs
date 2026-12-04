// Arcane-Start
#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Content.Server.Database;
using Content.Shared.CCVar;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Moq;
using NUnit.Framework;
using Robust.Shared.Configuration;
using Robust.Shared.Log;
using Robust.Shared.Network;

namespace Content.Tests.Server.Players;

[TestFixture, NonParallelizable]
public sealed class PlayTimePersistenceTests
{
    private readonly List<string> _files = new();
    private static readonly NetUserId User = new(new Guid("11111111-1111-4111-8111-111111111111"));
    private const string Tracker = "FixtureUnknownTracker";

    [OneTimeSetUp]
    public void SetUpProvider()
    {
#if USE_SYSTEM_SQLITE
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
#else
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_e_sqlite3());
#endif
    }

    [TearDown]
    public void CleanUp()
    {
        foreach (var file in _files)
            File.Delete(file);
        _files.Clear();
    }

    private string NewFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"arcane-playtime-{Guid.NewGuid()}.db");
        _files.Add(path);
        return path;
    }

    private static DbContextOptions<SqliteServerDbContext> Options(string path, DbTransactionInterceptor? interceptor = null)
    {
        var builder = new DbContextOptionsBuilder<SqliteServerDbContext>()
            .UseSqlite($"Data Source={path};Pooling=False");
        if (interceptor != null)
            builder.AddInterceptors(interceptor);
        return builder.Options;
    }

    private static ServerDbSqlite CreateDb(string path, DbTransactionInterceptor? interceptor = null)
    {
        var cfg = new Mock<IConfigurationManager>();
        cfg.Setup(config => config.GetCVar(CCVars.DatabaseSqliteConcurrency)).Returns(1);
        var options = Options(path, interceptor);
        return new ServerDbSqlite(() => options, false, cfg.Object, true,
            new Mock<ISawmill>().Object);
    }

    private static PlayTimeWrite Contribution(Guid id, long sequence, double seconds, string tracker = Tracker)
    {
        return new PlayTimeWrite(User, tracker, id, PlayTimeWriteKind.Contribution, sequence, TimeSpan.FromSeconds(seconds));
    }

    private static PlayTimeWrite Administration(PlayTimeWriteKind kind, double seconds)
    {
        return new PlayTimeWrite(User, Tracker, Guid.NewGuid(), kind, 0, TimeSpan.FromSeconds(seconds));
    }

    private static async Task AssertTotal(ServerDbBase db, double seconds)
    {
        var times = await db.GetPlayTimes(User.UserId, CancellationToken.None);
        Assert.That(times.Single(time => time.Tracker == Tracker).TimeSpent, Is.EqualTo(TimeSpan.FromSeconds(seconds)));
    }

    [Test]
    public async Task TwoWritersAddIndependentContributionsAndDeduplicateRetries()
    {
        var path = NewFile();
        var first = CreateDb(path);
        var second = CreateDb(path);
        await first.ApplyPlayTimeWrites([Administration(PlayTimeWriteKind.Set, 100)]);
        var oldContribution = Contribution(Guid.NewGuid(), 1, 10);
        var newContribution = Contribution(Guid.NewGuid(), 1, 20);
        await Task.WhenAll(
            Task.Run(() => first.ApplyPlayTimeWrites([oldContribution])),
            Task.Run(() => second.ApplyPlayTimeWrites([newContribution])));
        await AssertTotal(first, 130);
        await first.ApplyPlayTimeWrites([oldContribution]);
        await second.ApplyPlayTimeWrites([newContribution]);
        await AssertTotal(CreateDb(path), 130);
    }

    [Test]
    public async Task ConcurrentSnapshotsOfOneContributionCreateAnUnknownTrackerOnce()
    {
        var path = NewFile();
        var first = CreateDb(path);
        var second = CreateDb(path);
        var older = Contribution(Guid.NewGuid(), 1, 10, "FixtureConcurrentCumulative");
        var newer = older with { Sequence = 2, Value = TimeSpan.FromSeconds(20) };
        await Task.WhenAll(
            Task.Run(() => first.ApplyPlayTimeWrites([older])),
            Task.Run(() => second.ApplyPlayTimeWrites([newer])));
        await first.ApplyPlayTimeWrites([older, newer]);
        var times = await CreateDb(path).GetPlayTimes(User.UserId, CancellationToken.None);
        Assert.That(times.Single(time => time.Tracker == older.Tracker).TimeSpent, Is.EqualTo(TimeSpan.FromSeconds(20)));
    }

    [Test]
    public async Task OutOfOrderSnapshotsIgnoreOlderSequencesAndRejectConflictsAtomically()
    {
        var path = NewFile();
        var db = CreateDb(path);
        var stream = Guid.NewGuid();
        var newest = Contribution(stream, 2, 20);
        await db.ApplyPlayTimeWrites([newest]);
        await db.ApplyPlayTimeWrites([Contribution(stream, 1, 10), newest]);
        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await db.ApplyPlayTimeWrites([Contribution(stream, 2, 21)]));
        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await db.ApplyPlayTimeWrites([Contribution(stream, 3, 19)]));
        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await db.ApplyPlayTimeWrites([newest with { User = new NetUserId(Guid.NewGuid()) }]));
        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await db.ApplyPlayTimeWrites([newest with { Kind = PlayTimeWriteKind.Add, Sequence = 0 }]));
        Assert.ThrowsAsync<ArgumentException>(async () =>
            await db.ApplyPlayTimeWrites([Contribution(stream, 3, -1)]));

        var rolledBack = Contribution(Guid.NewGuid(), 1, 30, "FixtureBeforeConflict");
        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await db.ApplyPlayTimeWrites([rolledBack, Contribution(stream, 2, 21)]));
        await AssertTotal(db, 20);
        var times = await db.GetPlayTimes(User.UserId, CancellationToken.None);
        Assert.That(times.Select(time => time.Tracker), Does.Not.Contain(rolledBack.Tracker));
        await using var context = new SqliteServerDbContext(Options(path));
        Assert.That(await context.PlayTimeReceipts.AnyAsync(receipt => receipt.OperationId == rolledBack.OperationId), Is.False);
    }

    [Test]
    public async Task SignedAddAndSetFollowCommitOrderWhileLaterGameTimeStillAccrues()
    {
        var db = CreateDb(NewFile());
        var stream = Guid.NewGuid();
        var signedAdd = Administration(PlayTimeWriteKind.Add, -15);
        var set = Administration(PlayTimeWriteKind.Set, 50);
        await db.ApplyPlayTimeWrites([Administration(PlayTimeWriteKind.Set, 100)]);
        await db.ApplyPlayTimeWrites([Contribution(stream, 1, 10)]);
        await db.ApplyPlayTimeWrites([signedAdd]);
        await AssertTotal(db, 95);
        await db.ApplyPlayTimeWrites([set]);
        await db.ApplyPlayTimeWrites([Contribution(stream, 2, 15)]);
        await AssertTotal(db, 55);
        await db.ApplyPlayTimeWrites([signedAdd, set, Contribution(stream, 1, 10)]);
        await AssertTotal(db, 55);

        var fractional = new PlayTimeWrite(User, "FractionalFixture", Guid.NewGuid(), PlayTimeWriteKind.Contribution, 1, TimeSpan.FromTicks(9));
        await db.ApplyPlayTimeWrites([fractional, fractional with { Sequence = 2, Value = TimeSpan.FromTicks(19) }]);
        var times = await db.GetPlayTimes(User.UserId, CancellationToken.None);
        Assert.That(times.Single(time => time.Tracker == fractional.Tracker).TimeSpent, Is.EqualTo(TimeSpan.FromTicks(19)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task FailedCommitOrLostAcknowledgementCanRetryTheSamePayload(bool afterCommit)
    {
        var path = NewFile();
        var fault = new CommitFault(afterCommit);
        var db = CreateDb(path, fault);
        await db.ApplyPlayTimeWrites([Administration(PlayTimeWriteKind.Set, 100)]);
        var contribution = Contribution(Guid.NewGuid(), 1, 10);
        fault.Armed = true;
        Assert.ThrowsAsync<IOException>(async () => await db.ApplyPlayTimeWrites([contribution]));
        Assert.That(fault.WasInjected, Is.True);
        await AssertTotal(CreateDb(path), afterCommit ? 110 : 100);
        await db.ApplyPlayTimeWrites([contribution]);
        await AssertTotal(db, 110);
        await using var context = new SqliteServerDbContext(Options(path));
        var receipt = await context.PlayTimeReceipts.SingleAsync(value => value.OperationId == contribution.OperationId);
        Assert.Multiple(() =>
        {
            Assert.That(receipt.Sequence, Is.EqualTo(contribution.Sequence));
            Assert.That(receipt.ValueTicks, Is.EqualTo(contribution.Value.Ticks));
        });
    }

    private sealed class CommitFault(bool afterCommit) : DbTransactionInterceptor
    {
        public bool Armed;
        public bool WasInjected;
        private DbConnection? _connection;

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (Armed)
            {
                _connection = transaction.Connection;
                if (!afterCommit)
                {
                    Armed = false;
                    WasInjected = true;
                    throw new IOException("Playtime transaction interrupted before commit.");
                }
            }
            return base.TransactionCommittingAsync(transaction, eventData, result, cancellationToken);
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Armed && afterCommit)
            {
                Armed = false;
                WasInjected = true;
                _connection?.Close();
                throw new IOException("Playtime connection closed after commit, before acknowledgement.");
            }
            return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        }
    }

    [Test]
    public async Task UpgradeAndRestoreKeepExistingTotalsAndReceiptHistoryTogether()
    {
        var path = NewFile();
        await using (var legacy = new SqliteServerDbContext(Options(path)))
        {
            await legacy.GetService<IMigrator>().MigrateAsync("20261011201401_Achievements");
            legacy.PlayTime.Add(new PlayTime { PlayerId = User.UserId, Tracker = Tracker, TimeSpent = TimeSpan.FromSeconds(100) });
            await legacy.SaveChangesAsync();
        }
        var db = CreateDb(path);
        await AssertTotal(db, 100);
        var contribution = Contribution(Guid.NewGuid(), 1, 10);
        await db.ApplyPlayTimeWrites([contribution]);
        await AssertTotal(CreateDb(path), 110);
        var restoredPath = NewFile();
        File.Copy(path, restoredPath);
        var restored = CreateDb(restoredPath);
        await restored.ApplyPlayTimeWrites([contribution]);
        await AssertTotal(restored, 110);
        await restored.ApplyPlayTimeWrites([contribution with { Sequence = 2, Value = TimeSpan.FromSeconds(20) }]);
        await AssertTotal(restored, 120);
    }
}
// Arcane-End
