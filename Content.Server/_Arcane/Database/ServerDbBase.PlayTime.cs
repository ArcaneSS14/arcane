// Arcane-Start
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Content.Server.Database;

public abstract partial class ServerDbBase
{
    public async Task<IReadOnlyList<PlayTimeUpdate>> ApplyPlayTimeWrites(IReadOnlyCollection<PlayTimeWrite> updates)
    {
        foreach (var update in updates)
        {
            ArgumentNullException.ThrowIfNull(update.Tracker);
            if (update.OperationId == Guid.Empty || !Enum.IsDefined(update.Kind))
                throw new ArgumentException("Playtime writes require an operation ID and a known operation kind.");
            if (update.Kind == PlayTimeWriteKind.Contribution)
            {
                if (update.Sequence <= 0 || update.Value < TimeSpan.Zero)
                    throw new ArgumentException("Session contributions require a positive sequence and nonnegative cumulative time.");
            }
            else if (update.Sequence != 0)
                throw new ArgumentException("Administrative playtime writes do not use session sequences.");
        }

        if (updates.Count == 0)
            return Array.Empty<PlayTimeUpdate>();

        await using var db = await GetDb();
        var context = db.DbContext;
        var ticksPerStoredUnit = context is PostgresServerDbContext ? 10 : 1;
        await using var transaction = await context.Database.BeginTransactionAsync();
        var totals = new Dictionary<(Guid Player, string Tracker), PlayTimeUpdate>();

        // Both providers acquire the total before its receipt, and batches take totals in the same order.
        // LINQ's stable sort retains the submitted order of actions for the same tracker.
        foreach (var update in updates.OrderBy(update => update.User.UserId)
                     .ThenBy(update => update.Tracker, StringComparer.Ordinal))
        {
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO play_time (player_id, tracker, time_spent)
                VALUES ({update.User.UserId}, {update.Tracker}, {TimeSpan.Zero})
                ON CONFLICT (player_id, tracker) DO NOTHING
                """);

            // SQLite's write transaction already serializes writers after the INSERT.
            var total = context is PostgresServerDbContext
                ? await context.PlayTime.FromSqlInterpolated($"""
                    SELECT * FROM play_time
                    WHERE player_id = {update.User.UserId} AND tracker = {update.Tracker}
                    FOR UPDATE
                    """).SingleAsync()
                : await context.PlayTime.SingleAsync(time => time.PlayerId == update.User.UserId && time.Tracker == update.Tracker);

            var receipt = await context.PlayTimeReceipts.SingleOrDefaultAsync(value =>
                value.OperationId == update.OperationId && value.Tracker == update.Tracker);
            if (receipt != null && (receipt.PlayerId != update.User.UserId || receipt.Kind != (int) update.Kind))
                throw new InvalidOperationException("A playtime operation ID cannot be rebound to another user or operation kind.");

            var apply = true;
            if (receipt != null)
            {
                if (update.Sequence == receipt.Sequence)
                {
                    if (update.Value.Ticks != receipt.ValueTicks)
                        throw new InvalidOperationException("A playtime operation was retried with a different payload.");
                    apply = false;
                }
                else if (update.Sequence < receipt.Sequence)
                {
                    apply = false;
                }
                else if (update.Value.Ticks < receipt.ValueTicks)
                {
                    throw new InvalidOperationException("A session's cumulative contribution cannot decrease.");
                }
            }

            if (apply)
            {
                // PostgreSQL intervals store microseconds. Round cumulative values before subtracting
                // so sub-microsecond contributions carry into a later snapshot of the same session.
                var storedValue = TimeSpan.FromTicks(update.Value.Ticks / ticksPerStoredUnit * ticksPerStoredUnit);
                switch (update.Kind)
                {
                    case PlayTimeWriteKind.Contribution:
                        total.TimeSpent += storedValue - TimeSpan.FromTicks(
                            (receipt?.ValueTicks ?? 0) / ticksPerStoredUnit * ticksPerStoredUnit);
                        break;
                    case PlayTimeWriteKind.Add:
                        total.TimeSpent += storedValue;
                        break;
                    case PlayTimeWriteKind.Set:
                        total.TimeSpent = storedValue;
                        break;
                }

                if (receipt == null)
                {
                    receipt = new PlayTimeReceipt
                    {
                        OperationId = update.OperationId,
                        Tracker = update.Tracker,
                        PlayerId = update.User.UserId,
                        Kind = (int) update.Kind,
                    };
                    context.PlayTimeReceipts.Add(receipt);
                }
                receipt.Sequence = update.Sequence;
                receipt.ValueTicks = update.Value.Ticks;
                await context.SaveChangesAsync();
            }

            totals[(update.User.UserId, update.Tracker)] = new PlayTimeUpdate(update.User, update.Tracker, total.TimeSpent);
        }

        await transaction.CommitAsync();
        return totals.Values.ToArray();
    }
}
// Arcane-End
