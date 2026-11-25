using System.Linq;
using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Content.Server.Database;

internal sealed class ProfileEditConflictException : Exception
{
}

/// <summary>
/// Applies only fields changed in the editor, retaining unrecognized stored values.
/// </summary>
internal sealed class ProfileEditMerger
{
    private readonly ServerDbContext _context;
    private readonly Profile _current;
    private readonly Profile _stored;
    private readonly Profile _presented;
    private readonly Profile _proposed;

    private ProfileEditMerger(ServerDbContext context, Profile current, ProfileEditBaseline baseline, Profile proposed)
    {
        _context = context;
        _current = current;
        _stored = baseline.Stored;
        _presented = baseline.Presented;
        _proposed = proposed;
    }

    public static void Apply(ServerDbContext context, Profile current, ProfileEditBaseline baseline, Profile proposed)
    {
        var merger = new ProfileEditMerger(context, current, baseline, proposed);
        merger.Apply();
    }

    private void Apply()
    {
        Scalar(profile => profile.CharacterName);
        Scalar(profile => profile.FlavorText);
        Scalar(profile => profile.OOCFlavorText);
        Scalar(profile => profile.CharacterFlavorText);
        Scalar(profile => profile.GreenFlavorText);
        Scalar(profile => profile.YellowFlavorText);
        Scalar(profile => profile.RedFlavorText);
        Scalar(profile => profile.TagsFlavorText);
        Scalar(profile => profile.LinksFlavorText);
        Scalar(profile => profile.NSFWFlavorText);
        Scalar(profile => profile.NSFWOOCFlavorText);
        Scalar(profile => profile.NSFWLinksFlavorText);
        Scalar(profile => profile.NSFWTagsFlavorText);
        Scalar(profile => profile.Age);
        Scalar(profile => profile.Sex);
        Scalar(profile => profile.Gender);
        Scalar(profile => profile.Species);
        Scalar(profile => profile.CustomSpeciesName);
        Scalar(profile => profile.Height);
        Scalar(profile => profile.Width);
        Scalar(profile => profile.Voice);
        Scalar(profile => profile.BarkVoice);
        Scalar(profile => profile.ErpPreference);
        Scalar(profile => profile.EarsAboveHair);
        Scalar(profile => profile.HairName);
        Scalar(profile => profile.HairColor);
        Scalar(profile => profile.HairGradientEnabled);
        Scalar(profile => profile.HairGradientData);
        Scalar(profile => profile.FacialHairName);
        Scalar(profile => profile.FacialHairColor);
        Scalar(profile => profile.EyeColor);
        Scalar(profile => profile.SkinColor);
        Scalar(profile => profile.SpawnPriority);
        Scalar(profile => profile.PreferenceUnavailable);

        Rows(_current.Jobs, _stored.Jobs, _presented.Jobs, _proposed.Jobs, row => row.JobName, row => row.Priority);
        Rows(_current.Antags, _stored.Antags, _presented.Antags, _proposed.Antags, row => row.AntagName, row => row.AntagName);
        Rows(_current.Traits, _stored.Traits, _presented.Traits, _proposed.Traits, row => row.TraitName, row => row.TraitName);
        _current.AltTitles.Sort((left, right) => left.Id.CompareTo(right.Id));
        Rows(_current.AltTitles, _stored.AltTitles.OrderBy(row => row.Id), _presented.AltTitles, _proposed.AltTitles,
            row => row.RoleName, row => row.AlternateTitle);
        if (_current.Jobs.Count(job => job.Priority == DbJobPriority.High) > 1)
            throw new ProfileEditConflictException();
        MergeMarkings();
        MergeLoadouts();
    }

    private void Scalar<T>(Expression<Func<Profile, T>> field)
    {
        var read = field.Compile();
        var shown = read(_presented);
        var desired = read(_proposed);
        if (EqualityComparer<T>.Default.Equals(shown, desired))
            return;
        var value = MergeValue(read(_current), read(_stored), shown, desired);
        _context.Entry(_current).Property(field).CurrentValue = value;
    }

    private static T MergeValue<T>(T current, T stored, T presented, T proposed)
    {
        var equal = EqualityComparer<T>.Default;
        if (equal.Equals(presented, proposed))
            return current;
        if (!equal.Equals(current, stored) && !equal.Equals(current, proposed))
            throw new ProfileEditConflictException();
        return proposed;
    }

    private static Dictionary<string, T> Index<T>(IEnumerable<T> rows, Func<T, string> key)
    {
        return rows.GroupBy(key).ToDictionary(group => group.Key, group => group.Last());
    }

    private static void Rows<T, TValue>(List<T> current, IEnumerable<T> stored, IEnumerable<T> presented,
        IEnumerable<T> proposed, Func<T, string> key, Func<T, TValue> value)
    {
        var original = Index(stored, key);
        var shown = Index(presented, key);
        var desired = Index(proposed, key);
        var existing = Index(current, key);
        var equal = EqualityComparer<TValue>.Default;

        bool Same(Dictionary<string, T> left, Dictionary<string, T> right, string id)
        {
            var hasLeft = left.TryGetValue(id, out var a);
            var hasRight = right.TryGetValue(id, out var b);
            return hasLeft == hasRight && (!hasLeft || equal.Equals(value(a!), value(b!)));
        }

        foreach (var id in shown.Keys.Union(desired.Keys))
        {
            if (Same(shown, desired, id))
                continue;
            if (!Same(existing, original, id) && !Same(existing, desired, id))
                throw new ProfileEditConflictException();

            if (Same(existing, desired, id))
                continue;
            var position = current.FindIndex(row => key(row) == id);
            current.RemoveAll(row => key(row) == id);
            if (desired.TryGetValue(id, out var replacement))
                current.Insert(position < 0 ? current.Count : Math.Min(position, current.Count), replacement);
        }
    }

    private static List<string> Markings(Profile profile)
    {
        return profile.Markings?.Deserialize<List<string>>() ?? new List<string>();
    }

    private static string MarkingId(string marking)
    {
        var separator = marking.IndexOf('@');
        return separator < 0 ? marking : marking[..separator];
    }

    private void MergeMarkings()
    {
        var shown = Markings(_presented);
        var desired = Markings(_proposed);
        if (shown.SequenceEqual(desired))
            return;

        var stored = Markings(_stored);
        var current = Markings(_current);
        var before = current.ToArray();
        var visibleIds = shown.Concat(desired).Select(MarkingId).ToHashSet();
        var oldOrder = stored.Select(MarkingId).Where(visibleIds.Contains).ToList();
        var currentOrder = current.Select(MarkingId).Where(visibleIds.Contains).ToList();
        var desiredOrder = desired.Select(MarkingId).ToList();
        if (!shown.Select(MarkingId).SequenceEqual(desiredOrder)
            && !currentOrder.SequenceEqual(oldOrder) && !currentOrder.SequenceEqual(desiredOrder))
            throw new ProfileEditConflictException();

        Rows(current, stored, shown, desired, MarkingId, marking => marking);
        var mergedIndex = Index(current, MarkingId);
        var ordered = desiredOrder.Distinct().Where(mergedIndex.ContainsKey).Select(id => mergedIndex[id]).ToArray();
        var next = 0;
        for (var i = 0; i < current.Count; i++)
        {
            if (visibleIds.Contains(MarkingId(current[i])) && next < ordered.Length)
                current[i] = ordered[next++];
        }
        if (!current.SequenceEqual(before))
            _current.Markings = JsonSerializer.SerializeToDocument(current);
    }

    private void MergeLoadouts()
    {
        var stored = Index(_stored.Loadouts, role => role.RoleName);
        var shown = Index(_presented.Loadouts, role => role.RoleName);
        var desired = Index(_proposed.Loadouts, role => role.RoleName);
        var existing = Index(_current.Loadouts, role => role.RoleName);
        foreach (var id in shown.Keys.Union(desired.Keys))
        {
            stored.TryGetValue(id, out var oldRole);
            shown.TryGetValue(id, out var shownRole);
            desired.TryGetValue(id, out var desiredRole);
            existing.TryGetValue(id, out var currentRole);
            var target = currentRole ?? new ProfileRoleLoadout { RoleName = id };
            target.EntityName = MergeValue(target.EntityName, oldRole?.EntityName, shownRole?.EntityName, desiredRole?.EntityName);

            var oldGroups = Index(oldRole?.Groups ?? new(), group => group.GroupName);
            var shownGroups = Index(shownRole?.Groups ?? new(), group => group.GroupName);
            var desiredGroups = Index(desiredRole?.Groups ?? new(), group => group.GroupName);
            foreach (var groupId in shownGroups.Keys.Union(desiredGroups.Keys))
            {
                oldGroups.TryGetValue(groupId, out var oldGroup);
                shownGroups.TryGetValue(groupId, out var shownGroup);
                desiredGroups.TryGetValue(groupId, out var desiredGroup);
                var currentGroup = target.Groups.SingleOrDefault(group => group.GroupName == groupId);
                var targetGroup = currentGroup ?? new ProfileLoadoutGroup { GroupName = groupId };
                Rows(targetGroup.Loadouts, oldGroup?.Loadouts ?? new(), shownGroup?.Loadouts ?? new(), desiredGroup?.Loadouts ?? new(),
                    row => row.LoadoutName, row => row.LoadoutName);
                if (targetGroup.Loadouts.Count == 0 && desiredGroup == null)
                    target.Groups.Remove(targetGroup);
                else if (currentGroup == null && targetGroup.Loadouts.Count > 0)
                    target.Groups.Add(targetGroup);
            }

            if (target.Groups.Count == 0 && string.IsNullOrEmpty(target.EntityName) && desiredRole == null)
                _current.Loadouts.Remove(target);
            else if (currentRole == null && (target.Groups.Count > 0 || !string.IsNullOrEmpty(target.EntityName)))
                _current.Loadouts.Add(target);
        }
    }
}
