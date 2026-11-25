using System.Threading.Tasks;
using System.Linq;
using Content.Server.Chat.Managers;
using Content.Server.Database;
using Content.Shared.Preferences;
using Robust.Shared.Localization;
using Robust.Shared.Network;
using Robust.Shared.Player;

namespace Content.Server.Preferences.Managers;

public sealed partial class ServerPreferencesManager
{
    [Dependency] private readonly IChatManager _profileChat = default!;

    private sealed record ProfileSaveSnapshot(int Slot, ProfileEditBaseline Baseline);

    private void CaptureEditorBaselines(PlayerPrefData data, Guid retainedToken)
    {
        var previous = data.CurrentTokens.Values.ToHashSet();
        foreach (var token in data.Baselines.Keys.ToArray())
        {
            if (token != retainedToken && !previous.Contains(token))
                data.Baselines.Remove(token);
        }
        data.CurrentTokens.Clear();
        foreach (var (slot, profile) in data.Prefs!.Characters)
        {
            if (profile is not HumanoidCharacterProfile humanoid || !data.StoredProfiles.TryGetValue(slot, out var stored))
                continue;
            var token = Guid.NewGuid();
            data.Baselines.Add(token, new ProfileSaveSnapshot(slot, ProfileEditBaseline.FromPresented(stored, humanoid, slot, data.StoredVersions.GetValueOrDefault(slot))));
            data.CurrentTokens.Add(slot, token);
        }
    }

    private void SendEditorPreferences(ICommonSession session, PlayerPrefData data)
    {
        var message = new MsgPreferencesAndSettings
        {
            Preferences = data.Prefs!,
            Settings = new GameSettings { MaxCharacterSlots = MaxCharacterSlots },
            ProfileSaveTokens = new Dictionary<int, Guid>(data.CurrentTokens),
        };
        _netManager.ServerSendMessage(message, session.Channel);
    }

    private async Task SetProfileWithBaselineAsync(NetUserId userId, int slot, ICharacterProfile profile, Guid? requestedToken)
    {
        if (!_cachedPlayerPrefs.TryGetValue(userId, out var data) || !data.PrefsLoaded
            || slot < 0 || slot >= MaxCharacterSlots || profile is not HumanoidCharacterProfile humanoid)
            return;

        await data.SaveLock.WaitAsync();
        try
        {
            if (!_cachedPlayerPrefs.TryGetValue(userId, out var attached) || attached != data)
                return;
            var session = _playerManager.GetSessionById(userId);
            var validated = (HumanoidCharacterProfile) humanoid.Validated(session, _dependencies);
            if (!ShouldStorePrefs(session.Channel.AuthType))
            {
                var characters = new Dictionary<int, ICharacterProfile>(data.Prefs!.Characters) { [slot] = validated };
                data.Prefs = data.Prefs.WithCharacters(characters).WithSlot(slot);
                CharacterProfileSaved?.Invoke(new CharacterProfileSavedEventArgs(session, slot, validated));
                return;
            }

            var token = requestedToken ?? data.CurrentTokens.GetValueOrDefault(slot);
            ProfileEditBaseline? baseline = null;
            var recognized = token == Guid.Empty && !data.StoredProfiles.ContainsKey(slot);
            if (data.Baselines.TryGetValue(token, out var snapshot) && snapshot.Slot == slot)
            {
                baseline = snapshot.Baseline;
                recognized = true;
            }
            var outcome = recognized
                ? await _db.TrySaveCharacterSlotAsync(userId, validated, slot, baseline)
                : ProfileSaveOutcome.Conflict;
            var accepted = outcome != ProfileSaveOutcome.Conflict;
            var editing = await _db.GetProfileEditingDataAsync(userId);
            if (!_cachedPlayerPrefs.TryGetValue(userId, out attached) || attached != data || editing == null
                || !_playerManager.TryGetSessionById(userId, out var currentSession) || currentSession != session)
                return;

            data.Prefs = SanitizePreferences(session, editing.Preferences, _dependencies);
            if (accepted && data.Prefs.Characters.ContainsKey(slot))
                data.Prefs = data.Prefs.WithSlot(slot);
            data.StoredProfiles = editing.Profiles;
            data.StoredVersions = editing.Versions;
            CaptureEditorBaselines(data, recognized ? token : Guid.Empty);
            SendEditorPreferences(session, data);
            if (outcome == ProfileSaveOutcome.Saved && data.Prefs.Characters.TryGetValue(slot, out var saved))
            {
                CharacterProfileSaved?.Invoke(new CharacterProfileSavedEventArgs(session, slot, saved));
            }
            else if (!accepted)
            {
                _profileChat.DispatchServerMessage(session, Loc.GetString("profile-save-concurrent-edit"));
            }
        }
        finally
        {
            data.SaveLock.Release();
        }
    }

    private async Task DeleteProfileAsync(NetUserId userId, int slot, Guid token)
    {
        if (!_cachedPlayerPrefs.TryGetValue(userId, out var data) || !data.PrefsLoaded
            || slot < 0 || slot >= MaxCharacterSlots)
            return;
        await data.SaveLock.WaitAsync();
        try
        {
            if (!_cachedPlayerPrefs.TryGetValue(userId, out var attached) || attached != data)
                return;
            var session = _playerManager.GetSessionById(userId);
            if (!ShouldStorePrefs(session.Channel.AuthType))
            {
                var prefs = data.Prefs!;
                if (!prefs.Characters.ContainsKey(slot) || prefs.Characters.Count <= 1)
                    return;
                var selected = prefs.SelectedCharacterIndex == slot
                    ? prefs.Characters.Keys.First(index => index != slot)
                    : prefs.SelectedCharacterIndex;
                var characters = new Dictionary<int, ICharacterProfile>(prefs.Characters);
                characters.Remove(slot);
                data.Prefs = prefs.WithCharacters(characters).WithSlot(selected);
                SendEditorPreferences(session, data);
                return;
            }

            var recognized = data.Baselines.TryGetValue(token, out var snapshot) && snapshot.Slot == slot;
            var outcome = recognized
                ? await _db.TryDeleteCharacterSlotAsync(userId, slot, snapshot!.Baseline)
                : ProfileSaveOutcome.Conflict;
            var editing = await _db.GetProfileEditingDataAsync(userId);
            if (!_cachedPlayerPrefs.TryGetValue(userId, out attached) || attached != data || editing == null
                || !_playerManager.TryGetSessionById(userId, out var currentSession) || currentSession != session)
                return;
            data.Prefs = SanitizePreferences(session, editing.Preferences, _dependencies);
            data.StoredProfiles = editing.Profiles;
            data.StoredVersions = editing.Versions;
            CaptureEditorBaselines(data, recognized ? token : Guid.Empty);
            SendEditorPreferences(session, data);
            if (outcome == ProfileSaveOutcome.Conflict)
                _profileChat.DispatchServerMessage(session, Loc.GetString("profile-save-concurrent-edit"));
        }
        finally
        {
            data.SaveLock.Release();
        }
    }
}
