// Arcane-Start
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Content.Server.Database;
using Robust.Shared.Player;

namespace Content.Server.Players.PlayTimeTracking;

public sealed partial class PlayTimeTrackingManager
{
    private const int ShutdownPlayTimeAttempts = 4;
    private volatile bool _stoppingPlayTime;

    private Task QueueContributionSnapshot(ICommonSession session, PlayTimeData data)
    {
        var writes = new List<PlayTimeWrite>();
        foreach (var tracker in data.DbTrackersDirty)
        {
            var sequence = data.Sequences[tracker];
            if (sequence <= data.QueuedSequences.GetValueOrDefault(tracker))
                continue;

            writes.Add(new PlayTimeWrite(session.UserId, tracker, data.ContributionId,
                PlayTimeWriteKind.Contribution, sequence, data.ContributionTimes[tracker]));
            data.QueuedSequences[tracker] = sequence;
        }

        return writes.Count == 0 ? Task.CompletedTask : QueuePlayTimeWrites(session, data, writes.ToArray());
    }

    /// <summary>
    /// Apply one administrative action to one player's trackers, including signed adjustments.
    /// Its immutable payload and operation ID survive retries independently of the player session.
    /// </summary>
    public Task AdjustPlayTimes(IReadOnlyCollection<PlayTimeUpdate> updates, bool overwrite)
    {
        if (updates.Count == 0)
            return Task.CompletedTask;

        var user = updates.First().User;
        if (updates.Any(update => update.User != user))
            throw new ArgumentException("One administrative playtime action targets one player.");

        var operation = Guid.NewGuid();
        var kind = overwrite ? PlayTimeWriteKind.Set : PlayTimeWriteKind.Add;
        // Several jobs can share one tracker. Preserve the existing administrative last-value behavior.
        var writes = updates.GroupBy(update => update.Tracker, StringComparer.Ordinal)
            .Select(group => group.Last())
            .Select(update => new PlayTimeWrite(user, update.Tracker, operation, kind, 0, update.Time)).ToArray();

        foreach (var (session, data) in _playTimeData)
        {
            if (session.UserId != user || !data.Initialized)
                continue;

            FlushSingleTracker(data, _timing.RealTime);
            TrackPending(QueueContributionSnapshot(session, data));
            var queued = QueuePlayTimeWrites(session, data, writes);
            TrackPending(queued);
            return queued;
        }

        var standalone = PersistPlayTimeWrites(null, null, Task.CompletedTask, writes);
        TrackPending(standalone);
        return standalone;
    }

    private Task QueuePlayTimeWrites(ICommonSession session, PlayTimeData data, PlayTimeWrite[] writes)
    {
        var queued = PersistPlayTimeWrites(session, data, data.SaveTail, writes);
        data.SaveTail = queued;
        return queued;
    }

    private async Task PersistPlayTimeWrites(
        ICommonSession? session,
        PlayTimeData? data,
        Task previous,
        PlayTimeWrite[] writes)
    {
        await previous.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);

        IReadOnlyList<PlayTimeUpdate> totals;
        var attempts = 0;
        var retryDelaySeconds = 1;
        while (true)
        {
            try
            {
                attempts = Math.Min(attempts + 1, ShutdownPlayTimeAttempts);
                totals = await _db.ApplyPlayTimeWrites(writes);
                break;
            }
            catch (Exception exception) when (IsRetryablePlayTimeFailure(exception)
                && (!_stoppingPlayTime || attempts < ShutdownPlayTimeAttempts))
            {
                if (attempts == 1)
                    _sawmill.Warning($"Playtime write {writes[0].OperationId} will retry: {exception.Message}");

                // The database may have committed before the connection failed. Keep the operation ID.
                await Task.Delay(TimeSpan.FromSeconds(retryDelaySeconds));
                retryDelaySeconds = Math.Min(retryDelaySeconds * 2, 30);
            }
            catch
            {
                if (data != null)
                {
                    foreach (var write in writes)
                    {
                        if (write.Kind == PlayTimeWriteKind.Contribution
                            && data.QueuedSequences.GetValueOrDefault(write.Tracker) == write.Sequence)
                            data.QueuedSequences.Remove(write.Tracker);
                    }
                }
                throw;
            }
        }

        if (data == null)
            return;

        foreach (var write in writes)
        {
            if (write.Kind != PlayTimeWriteKind.Contribution)
                continue;
            data.AcceptedContributions[write.Tracker] = write.Value;
            if (data.Sequences[write.Tracker] == write.Sequence)
                data.DbTrackersDirty.Remove(write.Tracker);
        }

        foreach (var total in totals)
        {
            var pending = data.ContributionTimes.GetValueOrDefault(total.Tracker)
                          - data.AcceptedContributions.GetValueOrDefault(total.Tracker);
            data.TrackerTimes[total.Tracker] = total.Time + pending;
        }
        if (session != null && _playTimeData.TryGetValue(session, out var current) && ReferenceEquals(current, data))
            QueueSendTimers(session);
    }

    private static bool IsRetryablePlayTimeFailure(Exception exception)
    {
        return exception switch
        {
            DbException { IsTransient: true } or IOException or TimeoutException => true,
            DbException => false,
            _ when exception.InnerException is { } cause => IsRetryablePlayTimeFailure(cause),
            _ => false,
        };
    }
}
// Arcane-End
