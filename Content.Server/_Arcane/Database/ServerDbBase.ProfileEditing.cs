using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using Content.Shared.Preferences;
using Microsoft.EntityFrameworkCore;
using Robust.Shared.Network;

namespace Content.Server.Database;

public abstract partial class ServerDbBase
{
    private static IQueryable<Preference> QueryProfilePreferences(ServerDbContext context, int? slot = null)
    {
        return context.Preference
            .Include(p => p.Profiles.Where(profile => slot == null || profile.Slot == slot)).ThenInclude(p => p.Jobs)
            .Include(p => p.Profiles.Where(profile => slot == null || profile.Slot == slot)).ThenInclude(p => p.Antags)
            .Include(p => p.Profiles.Where(profile => slot == null || profile.Slot == slot)).ThenInclude(p => p.Traits)
            .Include(p => p.Profiles.Where(profile => slot == null || profile.Slot == slot)).ThenInclude(p => p.AltTitles)
            .Include(p => p.Profiles.Where(profile => slot == null || profile.Slot == slot))
                .ThenInclude(profile => profile.Loadouts)
                .ThenInclude(loadouts => loadouts.Groups)
                .ThenInclude(group => group.Loadouts)
            .AsSplitQuery();
    }

    private static async Task LockProfilePreferencesAsync(ServerDbContext context, NetUserId userId, CancellationToken cancel = default)
    {
        if (context.Database.IsNpgsql())
        {
            // Lock the account rather than the slot so concurrent inserts serialize too.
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
        var preferences = await QueryProfilePreferences(context, slot)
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
                ProfileEditMerger.Apply(current, baseline, proposed);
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

    private sealed class ProfileVersionRow
    {
        public int Slot { get; set; }
        public string Version { get; set; } = string.Empty;
    }

    private static async Task<Dictionary<int, string>> GetProfileVersionsAsync(ServerDbContext context,
        int preferenceId, CancellationToken cancel = default)
    {
        if (!context.Database.IsNpgsql())
            return new();
        var rows = await context.Database.SqlQuery<ProfileVersionRow>(
            $"SELECT slot AS \"Slot\", xmin::text AS \"Version\" FROM profile WHERE preference_id = {preferenceId}")
            .ToListAsync(cancel);
        return rows.ToDictionary(row => row.Slot, row => row.Version);
    }

    public async Task<ProfileSaveOutcome> TryDeleteCharacterSlotAsync(NetUserId userId, int slot,
        ProfileEditBaseline baseline)
    {
        await using var db = await GetDb();
        var context = db.DbContext;
        await using var transaction = await context.Database.BeginTransactionAsync();
        await LockProfilePreferencesAsync(context, userId);
        var preferences = await QueryProfilePreferences(context)
            .SingleAsync(p => p.UserId == userId.UserId);
        var current = preferences.Profiles.SingleOrDefault(p => p.Slot == slot);
        if (current == null)
            return ProfileSaveOutcome.Unchanged;
        if (current.Id != baseline.Stored.Id || preferences.Profiles.Count <= 1
            || !ProfileEditMerger.StoredMatches(current, baseline.Stored))
            return ProfileSaveOutcome.Conflict;
        if (context.Database.IsNpgsql())
        {
            var versions = await GetProfileVersionsAsync(context, preferences.Id);
            if (baseline.Version == null || versions.GetValueOrDefault(slot) != baseline.Version)
                return ProfileSaveOutcome.Conflict;
        }
        if (preferences.SelectedCharacterSlot == slot)
            preferences.SelectedCharacterSlot = preferences.Profiles.First(profile => profile.Slot != slot).Slot;
        context.Profile.Remove(current);
        await context.SaveChangesAsync();
        await transaction.CommitAsync();
        return ProfileSaveOutcome.Saved;
    }
}
