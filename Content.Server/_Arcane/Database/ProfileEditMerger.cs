using System.Linq;
using System.Text.Json;
using Content.Shared.Humanoid.Markings;

namespace Content.Server.Database;

internal sealed class ProfileEditConflictException : Exception
{
}

/// <summary>
/// Applies only fields changed in the editor, retaining unrecognized stored values.
/// </summary>
internal sealed class ProfileEditMerger
{
    private readonly Profile _current;
    private readonly Profile _stored;
    private readonly Profile _presented;
    private readonly Profile _proposed;

    private ProfileEditMerger(Profile current, ProfileEditBaseline baseline, Profile proposed)
    {
        _current = current;
        _stored = baseline.Stored;
        _presented = baseline.Presented;
        _proposed = proposed;
    }

    public static void Apply(Profile current, ProfileEditBaseline baseline, Profile proposed)
    {
        var merger = new ProfileEditMerger(current, baseline, proposed);
        merger.Apply();
    }

    public static bool StoredMatches(Profile left, Profile right)
    {
        return left.CharacterName == right.CharacterName
            && left.FlavorText == right.FlavorText
            && left.OOCFlavorText == right.OOCFlavorText
            && left.CharacterFlavorText == right.CharacterFlavorText
            && left.GreenFlavorText == right.GreenFlavorText
            && left.YellowFlavorText == right.YellowFlavorText
            && left.RedFlavorText == right.RedFlavorText
            && left.TagsFlavorText == right.TagsFlavorText
            && left.LinksFlavorText == right.LinksFlavorText
            && left.NSFWFlavorText == right.NSFWFlavorText
            && left.NSFWOOCFlavorText == right.NSFWOOCFlavorText
            && left.NSFWLinksFlavorText == right.NSFWLinksFlavorText
            && left.NSFWTagsFlavorText == right.NSFWTagsFlavorText
            && left.Age == right.Age
            && left.Sex == right.Sex
            && left.Gender == right.Gender
            && left.Species == right.Species
            && left.CustomSpeciesName == right.CustomSpeciesName
            && left.Height == right.Height
            && left.Width == right.Width
            && left.Voice == right.Voice
            && left.BarkVoice == right.BarkVoice
            && left.ErpPreference == right.ErpPreference
            && left.EarsAboveHair == right.EarsAboveHair
            && left.HairName == right.HairName
            && left.HairColor == right.HairColor
            && left.HairGradientEnabled == right.HairGradientEnabled
            && left.HairGradientData == right.HairGradientData
            && left.FacialHairName == right.FacialHairName
            && left.FacialHairColor == right.FacialHairColor
            && left.EyeColor == right.EyeColor
            && left.SkinColor == right.SkinColor
            && left.SpawnPriority == right.SpawnPriority
            && left.PreferenceUnavailable == right.PreferenceUnavailable
            && SameDocument(left.Markings, right.Markings)
            && left.Jobs.Select(row => (row.JobName, row.Priority)).Order().SequenceEqual(right.Jobs.Select(row => (row.JobName, row.Priority)).Order())
            && left.Antags.Select(row => row.AntagName).Order().SequenceEqual(right.Antags.Select(row => row.AntagName).Order())
            && left.Traits.Select(row => row.TraitName).Order().SequenceEqual(right.Traits.Select(row => row.TraitName).Order())
            && left.AltTitles.Select(row => (row.RoleName, row.AlternateTitle)).Order().SequenceEqual(right.AltTitles.Select(row => (row.RoleName, row.AlternateTitle)).Order())
            && SameLoadouts(left.Loadouts, right.Loadouts);
    }

    private static bool SameDocument(JsonDocument? left, JsonDocument? right)
    {
        return left == null || right == null
            ? left == null && right == null
            : JsonElement.DeepEquals(left.RootElement, right.RootElement);
    }

    private static bool SameLoadouts(List<ProfileRoleLoadout> left, List<ProfileRoleLoadout> right)
    {
        if (left.Count != right.Count)
            return false;
        var pairs = left.OrderBy(role => role.RoleName).Zip(right.OrderBy(role => role.RoleName));
        foreach (var (a, b) in pairs)
        {
            if (a.RoleName != b.RoleName || a.EntityName != b.EntityName || a.Groups.Count != b.Groups.Count)
                return false;
            foreach (var (aGroup, bGroup) in a.Groups.OrderBy(group => group.GroupName).Zip(b.Groups.OrderBy(group => group.GroupName)))
            {
                if (aGroup.GroupName != bGroup.GroupName
                    || !aGroup.Loadouts.Select(item => item.LoadoutName).Order().SequenceEqual(bGroup.Loadouts.Select(item => item.LoadoutName).Order()))
                    return false;
            }
        }
        return true;
    }

    private void Apply()
    {
        Scalar(p => p.CharacterName, (p, value) => p.CharacterName = value);
        Scalar(p => p.FlavorText, (p, value) => p.FlavorText = value);
        Scalar(p => p.OOCFlavorText, (p, value) => p.OOCFlavorText = value);
        Scalar(p => p.CharacterFlavorText, (p, value) => p.CharacterFlavorText = value);
        Scalar(p => p.GreenFlavorText, (p, value) => p.GreenFlavorText = value);
        Scalar(p => p.YellowFlavorText, (p, value) => p.YellowFlavorText = value);
        Scalar(p => p.RedFlavorText, (p, value) => p.RedFlavorText = value);
        Scalar(p => p.TagsFlavorText, (p, value) => p.TagsFlavorText = value);
        Scalar(p => p.LinksFlavorText, (p, value) => p.LinksFlavorText = value);
        Scalar(p => p.NSFWFlavorText, (p, value) => p.NSFWFlavorText = value);
        Scalar(p => p.NSFWOOCFlavorText, (p, value) => p.NSFWOOCFlavorText = value);
        Scalar(p => p.NSFWLinksFlavorText, (p, value) => p.NSFWLinksFlavorText = value);
        Scalar(p => p.NSFWTagsFlavorText, (p, value) => p.NSFWTagsFlavorText = value);
        Scalar(p => p.Age, (p, value) => p.Age = value);
        Scalar(p => p.Sex, (p, value) => p.Sex = value);
        Scalar(p => p.Gender, (p, value) => p.Gender = value);
        Scalar(p => p.Species, (p, value) => p.Species = value);
        Scalar(p => p.CustomSpeciesName, (p, value) => p.CustomSpeciesName = value);
        Scalar(p => p.Height, (p, value) => p.Height = value);
        Scalar(p => p.Width, (p, value) => p.Width = value);
        Scalar(p => p.Voice, (p, value) => p.Voice = value);
        Scalar(p => p.BarkVoice, (p, value) => p.BarkVoice = value);
        Scalar(p => p.ErpPreference, (p, value) => p.ErpPreference = value);
        Scalar(p => p.EarsAboveHair, (p, value) => p.EarsAboveHair = value);
        Scalar(p => p.HairName, (p, value) => p.HairName = value);
        Scalar(p => p.HairColor, (p, value) => p.HairColor = value);
        Scalar(p => p.HairGradientEnabled, (p, value) => p.HairGradientEnabled = value);
        Scalar(p => p.HairGradientData, (p, value) => p.HairGradientData = value);
        Scalar(p => p.FacialHairName, (p, value) => p.FacialHairName = value);
        Scalar(p => p.FacialHairColor, (p, value) => p.FacialHairColor = value);
        Scalar(p => p.EyeColor, (p, value) => p.EyeColor = value);
        Scalar(p => p.SkinColor, (p, value) => p.SkinColor = value);
        Scalar(p => p.SpawnPriority, (p, value) => p.SpawnPriority = value);
        Scalar(p => p.PreferenceUnavailable, (p, value) => p.PreferenceUnavailable = value);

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

    private void Scalar<T>(Func<Profile, T> read, Action<Profile, T> write)
    {
        var shown = read(_presented);
        var desired = read(_proposed);
        if (EqualityComparer<T>.Default.Equals(shown, desired))
            return;
        var value = MergeValue(read(_current), read(_stored), shown, desired);
        write(_current, value);
    }

    private static T MergeValue<T>(T current, T stored, T presented, T proposed)
    {
        var equal = EqualityComparer<T>.Default;
        if (equal.Equals(presented, proposed))
            return current;
        if (!equal.Equals(current, stored) && !equal.Equals(current, presented) && !equal.Equals(current, proposed))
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
        var orderChanged = !shown.Select(MarkingId).SequenceEqual(desiredOrder);
        if (orderChanged && (HasDuplicateVisibleMarkings(stored, visibleIds, MarkingId)
            || HasDuplicateVisibleMarkings(current, visibleIds, MarkingId)
            || HasDuplicateVisibleMarkings(shown, visibleIds, MarkingId)
            || HasDuplicateVisibleMarkings(desired, visibleIds, MarkingId)
            || !currentOrder.SequenceEqual(oldOrder) && !currentOrder.SequenceEqual(desiredOrder)))
            throw new ProfileEditConflictException();

        MergeMarkingOccurrences(current, stored, shown, desired, MarkingId, SameFlatMarking);
        if (!shown.Select(MarkingId).SequenceEqual(desiredOrder))
        {
            var mergedIndex = Index(current, MarkingId);
            var ordered = desiredOrder.Distinct().Where(mergedIndex.ContainsKey).Select(id => mergedIndex[id]).ToArray();
            var next = 0;
            for (var i = 0; i < current.Count; i++)
            {
                if (visibleIds.Contains(MarkingId(current[i])) && next < ordered.Length)
                    current[i] = ordered[next++];
            }
        }
        if (!current.SequenceEqual(before))
            _current.Markings = JsonSerializer.SerializeToDocument(current);
    }

    private static bool SameFlatMarking(string left, string right)
    {
        return left == right || Marking.ParseFromDbString(left) is { } oldMarking
            && Marking.ParseFromDbString(right) is { } newMarking && oldMarking.Equals(newMarking);
    }

    private static bool HasDuplicateVisibleMarkings<T>(IEnumerable<T> markings, HashSet<string> visibleIds,
        Func<T, string> id)
    {
        return markings.Where(marking => visibleIds.Contains(id(marking))).GroupBy(id).Any(group => group.Count() > 1);
    }

    /// <summary>
    /// A marking ID can occur more than once. Match an edited occurrence by its
    /// complete old value; do not collapse another organ's or hidden occurrence.
    /// Ambiguous occurrence changes are rejected instead of choosing an entry.
    /// </summary>
    private static void MergeMarkingOccurrences<T>(List<T> current, IReadOnlyList<T> stored,
        IReadOnlyList<T> shown, IReadOnlyList<T> desired, Func<T, string> id, Func<T, T, bool> equal)
    {
        bool Same(IReadOnlyList<T> left, IReadOnlyList<T> right)
            => left.Count == right.Count && left.Zip(right).All(pair => equal(pair.First, pair.Second));

        foreach (var key in shown.Concat(desired).Select(id).Distinct())
        {
            var shownGroup = shown.Where(marking => id(marking) == key).ToList();
            var desiredGroup = desired.Where(marking => id(marking) == key).ToList();
            if (Same(shownGroup, desiredGroup))
                continue;
            var oldGroup = stored.Where(marking => id(marking) == key).ToList();
            var currentGroup = current.Where(marking => id(marking) == key).ToList();
            if (shownGroup.Count <= 1 && desiredGroup.Count <= 1 && oldGroup.Count <= 1 && currentGroup.Count <= 1)
            {
                if (!Same(currentGroup, oldGroup) && !Same(currentGroup, desiredGroup))
                    throw new ProfileEditConflictException();
                if (Same(currentGroup, desiredGroup))
                    continue;
                var position = current.FindIndex(marking => id(marking) == key);
                current.RemoveAll(marking => id(marking) == key);
                if (desiredGroup.Count > 0)
                    current.Insert(position < 0 ? current.Count : position, desiredGroup[0]);
                continue;
            }

            if (shownGroup.Count != desiredGroup.Count)
                throw new ProfileEditConflictException();
            for (var i = 0; i < shownGroup.Count; i++)
            {
                var previous = shownGroup[i];
                var proposed = desiredGroup[i];
                if (equal(previous, proposed))
                    continue;
                if (oldGroup.Count(marking => equal(marking, previous)) != 1)
                    throw new ProfileEditConflictException();
                var matching = Enumerable.Range(0, current.Count)
                    .Where(index => id(current[index]) == key && equal(current[index], previous)).ToArray();
                if (matching.Length == 1)
                {
                    current[matching[0]] = proposed;
                    continue;
                }
                if (matching.Length == 0 && !oldGroup.Any(marking => equal(marking, proposed))
                    && current.Count(marking => id(marking) == key && equal(marking, proposed)) == 1)
                    continue; // The original request already committed this occurrence.
                throw new ProfileEditConflictException();
            }
        }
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
