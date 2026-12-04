// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq;
using Content.Shared._Orion.CustomGhost;
using Content.Shared.Construction.Prototypes;
using Content.Shared.Preferences;
using Robust.Client;
using Robust.Client.Player;
using Robust.Shared.Network;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Client.Lobby
{
    /// <summary>
    ///     Receives <see cref="PlayerPreferences" /> and <see cref="GameSettings" /> from the server during the initial
    ///     connection.
    ///     Stores preferences on the server through <see cref="SelectCharacter" /> and <see cref="UpdateCharacter" />.
    /// </summary>
    public sealed class ClientPreferencesManager : IClientPreferencesManager
    {
        [Dependency] private readonly IClientNetManager _netManager = default!;
        [Dependency] private readonly IBaseClient _baseClient = default!;
        [Dependency] private readonly IPlayerManager _playerManager = default!;

        public event Action? OnServerDataLoaded;

        public GameSettings Settings { get; private set; } = default!;
        public PlayerPreferences Preferences { get; private set; } = default!;
        private Dictionary<int, Guid> _profileSaveTokens = new(); // Arcane

        public void Initialize()
        {
            _netManager.RegisterNetMessage<MsgPreferencesAndSettings>(HandlePreferencesAndSettings);
            _netManager.RegisterNetMessage<MsgUpdateCharacter>();
            _netManager.RegisterNetMessage<MsgSelectCharacter>();
            _netManager.RegisterNetMessage<MsgDeleteCharacter>();

            _baseClient.RunLevelChanged += BaseClientOnRunLevelChanged;
        }

        private void BaseClientOnRunLevelChanged(object? sender, RunLevelChangedEventArgs e)
        {
            if (e.NewLevel == ClientRunLevel.Initialize)
            {
                Settings = default!;
                Preferences = default!;
                _profileSaveTokens.Clear(); // Arcane
            }
        }

        public void SelectCharacter(ICharacterProfile profile)
        {
            SelectCharacter(Preferences.IndexOfCharacter(profile));
        }

        public void SelectCharacter(int slot)
        {
            Preferences = Preferences.WithSlot(slot); // Orion-Edit
            var msg = new MsgSelectCharacter
            {
                SelectedCharacterIndex = slot
            };
            _netManager.ClientSendMessage(msg);
        }

        public Guid GetProfileSaveToken(int slot) => _profileSaveTokens.GetValueOrDefault(slot); // Arcane

        public void UpdateCharacter(ICharacterProfile profile, int slot, Guid? baselineToken = null) // Arcane-Edit: (profile, slot) > (profile, slot, baselineToken)
        {
            var collection = IoCManager.Instance!;
            profile.EnsureValid(_playerManager.LocalSession!, collection);
            var characters = new Dictionary<int, ICharacterProfile>(Preferences.Characters) {[slot] = profile};
            Preferences = Preferences.WithCharacters(characters); // Orion-Edit
            var msg = new MsgUpdateCharacter
            {
                Profile = profile,
                Slot = slot, // Arcane-Edit: Slot = slot > Slot = slot,
                BaselineToken = baselineToken ?? GetProfileSaveToken(slot) // Arcane
            };
            _netManager.ClientSendMessage(msg);
        }

        public void CreateCharacter(ICharacterProfile profile)
        {
            var characters = new Dictionary<int, ICharacterProfile>(Preferences.Characters);
            var lowest = Enumerable.Range(0, Settings.MaxCharacterSlots)
                .Except(characters.Keys)
                .FirstOrNull();

            if (lowest == null)
            {
                throw new InvalidOperationException("Out of character slots!");
            }

            var l = lowest.Value;
            characters.Add(l, profile);
            Preferences = Preferences.WithCharacters(characters); // Orion-Edit

            UpdateCharacter(profile, l);
        }

        public void DeleteCharacter(ICharacterProfile profile)
        {
            DeleteCharacter(Preferences.IndexOfCharacter(profile));
        }

        public void DeleteCharacter(int slot)
        {
            var characters = Preferences.Characters.Where(p => p.Key != slot);
            Preferences = Preferences.WithCharacters(characters); // Orion-Edit
            // Arcane-Start
            var baselineToken = _profileSaveTokens.GetValueOrDefault(slot);
            _profileSaveTokens.Remove(slot);
            // Arcane-End
            var msg = new MsgDeleteCharacter
            {
                Slot = slot, // Arcane-Edit: Slot = slot > Slot = slot,
                BaselineToken = baselineToken // Arcane
            };
            _netManager.ClientSendMessage(msg);
        }

        public void UpdateConstructionFavorites(List<ProtoId<ConstructionPrototype>> favorites)
        {
            Preferences = Preferences.WithConstructionFavorites(favorites); // Orion-Edit
            var msg = new MsgUpdateConstructionFavorites
            {
                Favorites = favorites
            };
            _netManager.ClientSendMessage(msg);
        }

        // Orion-Start
        public void SetCustomGhost(ProtoId<CustomGhostPrototype> ghostProto) =>
            Preferences = Preferences.WithCustomGhost(ghostProto);
        // Orion-End

        private void HandlePreferencesAndSettings(MsgPreferencesAndSettings message)
        {
            Preferences = message.Preferences;
            Settings = message.Settings;
            _profileSaveTokens = message.ProfileSaveTokens; // Arcane

            OnServerDataLoaded?.Invoke();
        }
    }
}
