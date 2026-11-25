using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using Content.Shared.Preferences;
using Microsoft.EntityFrameworkCore;
using Robust.Shared.Network;

namespace Content.Server.Database;

public abstract partial class ServerDbBase
{
    private static async Task LockProfilePreferencesAsync(ServerDbContext context, NetUserId userId, CancellationToken cancel = default)
    {
        if (context.Database.IsNpgsql())
        {
            // The parent also exists when the chosen character slot is empty.
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT preference_id FROM preference WHERE user_id = {userId.UserId} FOR UPDATE", cancel);
        }
    }

    public async Task<ProfileSaveOutcome> TrySaveCharacterSlotAsync(NetUserId userId, HumanoidCharacterProfile profile,
        int slot, ProfileEditBaseline? baseline)
    {
        await using var db = await GetDb();
        var context = db.DbContext;
        await using var transaction = await context.Database.BeginTransactionAsync();
        await LockProfilePreferencesAsync(context, userId);
        var preferences = await context.Preference
            .Include(p => p.Profiles).ThenInclude(p => p.Jobs)
            .Include(p => p.Profiles).ThenInclude(p => p.Antags)
            .Include(p => p.Profiles).ThenInclude(p => p.Traits)
            .Include(p => p.Profiles).ThenInclude(p => p.AltTitles)
            .Include(p => p.Profiles).ThenInclude(p => p.Loadouts).ThenInclude(p => p.Groups).ThenInclude(p => p.Loadouts)
            .AsSplitQuery()
            .SingleAsync(p => p.UserId == userId.UserId);
        var current = preferences.Profiles.SingleOrDefault(p => p.Slot == slot);
        var proposed = ConvertProfiles(profile, slot);

        if (baseline == null)
        {
            if (current != null)
                return ProfileSaveOutcome.Conflict;
            preferences.Profiles.Add(proposed);
        }
        else
        {
            if (current == null || current.Id != baseline.Stored.Id)
                return ProfileSaveOutcome.Conflict;
            try
            {
                ProfileEditMerger.Apply(context, current, baseline, proposed);
            }
            catch (ProfileEditConflictException)
            {
                return ProfileSaveOutcome.Conflict;
            }
        }

        var changed = await context.SaveChangesAsync();
        await transaction.CommitAsync();
        return changed == 0 ? ProfileSaveOutcome.Unchanged : ProfileSaveOutcome.Saved;
    }
}
