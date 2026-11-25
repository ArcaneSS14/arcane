using Content.Shared.Preferences;

namespace Content.Server.Database;

/// <summary>
/// Detached database values and their character-editor projection from one read.
/// </summary>
public sealed record ProfileEditingData(PlayerPreferences Preferences, IReadOnlyDictionary<int, Profile> Profiles);

/// <summary>
/// The stored row and the sanitized values that the player was shown.
/// Both are detached snapshots and must remain unchanged during an edit.
/// </summary>
public sealed record ProfileEditBaseline(Profile Stored, Profile Presented)
{
    public static ProfileEditBaseline FromPresented(Profile stored, HumanoidCharacterProfile presented, int slot)
    {
        return new ProfileEditBaseline(stored, ServerDbBase.ConvertProfiles(presented, slot));
    }
}

public enum ProfileSaveOutcome
{
    Conflict,
    Unchanged,
    Saved,
}
