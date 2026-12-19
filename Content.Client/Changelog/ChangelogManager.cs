// SPDX-License-Identifier: AGPL-3.0-or-later

using System.IO; // Arcane
using System.Linq;
using System.Threading.Tasks;
using Content.Shared.CCVar;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.ContentPack;
using Robust.Shared.Serialization.Manager;
using Robust.Shared.Serialization.Markdown;
using Robust.Shared.Serialization.Markdown.Mapping;
using Robust.Shared.Utility;

namespace Content.Client.Changelog
{
    public sealed partial class ChangelogManager : IPostInjectInit
    {
        [Dependency] private readonly ILogManager _logManager = default!;
        [Dependency] private readonly IResourceManager _resource = default!;
        [Dependency] private readonly ISerializationManager _serialization = default!;
        [Dependency] private readonly IConfigurationManager _configManager = default!;

        private const string SawmillName = "changelog";
        public const string MainChangelogName = "Arcane"; // Arcane

        private ISawmill _sawmill = default!;

        // Arcane-Start: published snapshots may assign different numeric IDs to the same PR.
        private const string ReadEntriesHeader = "arcane-changelog-read-v2";
        private readonly HashSet<string> _readEntryKeys = new();
        private Dictionary<int, string> _entryKeys = new();
        private ResPath ReadEntriesPath => new($"/changelog_read_v2_{MainChangelogName}_{_configManager.GetCVar(CCVars.ServerId)}");
        private ResPath LastReadIdPath => new($"/changelog_last_seen_{MainChangelogName}_{_configManager.GetCVar(CCVars.ServerId)}");

        private static string EntryKey(ChangelogEntry entry) =>
            string.IsNullOrWhiteSpace(entry.PullRequestUrl) ? $"id:{entry.Id}" : entry.PullRequestUrl.Trim();

        public bool IsRead(ChangelogEntry entry) => _readEntryKeys.Contains(EntryKey(entry));
        // Arcane-End

        public bool NewChangelogEntries { get; private set; }
        public int LastReadId { get; private set; }
        public int MaxId { get; private set; }

        public event Action? NewChangelogEntriesChanged;

        /// <summary>
        ///     Ran when the user opens ("read") the changelog,
        ///     stores the read entries to disk and clears <see cref="NewChangelogEntries"/>.
        /// </summary>
        /// <remarks>
        ///     The in-memory read snapshot is retained for the "since you last read" bar.
        /// </remarks>
        public void SaveNewReadId()
        {
            // Arcane-Edit-Start: do not replace saved markers before the journal has loaded.
            if (_entryKeys.Count == 0 || !TryWriteReadState(_readEntryKeys.Union(_entryKeys.Values), MaxId))
                return;
            // Arcane-Edit-End

            NewChangelogEntries = false;
            NewChangelogEntriesChanged?.Invoke();
        }

        public async void Initialize()
        {
            // Open changelog purely to compare to the last viewed date.
            var changelogs = await LoadChangelog();
            UpdateChangelogs(changelogs);
            _configManager.OnValueChanged(CCVars.ServerId, OnServerIdCVarChanged);
        }

        private void UpdateChangelogs(List<Changelog> changelogs)
        {
            if (changelogs.Count == 0)
            {
                return;
            }

            var mainChangelogs = changelogs.Where(c => c.Name == MainChangelogName).ToArray();
            if (mainChangelogs.Length == 0)
            {
                _sawmill.Error($"No changelog file found in Resources/Changelog with name {MainChangelogName}");
                return;
            }

            var changelog = mainChangelogs[0]; // Arcane-Edit: tab order does not identify the main journal.
            if (mainChangelogs.Length > 1)
            {
                _sawmill.Error($"More than one file found in Resource/Changelog with name {MainChangelogName}");
            }

            if (changelog.Entries.Count == 0)
            {
                return;
            }

            MaxId = changelog.Entries.Max(c => c.Id);
            _entryKeys = changelog.Entries.ToDictionary(c => c.Id, EntryKey); // Arcane

            CheckLastSeenEntry();
        }

        private void CheckLastSeenEntry()
        {
            // Arcane-Edit-Start
            LastReadId = 0;
            _readEntryKeys.Clear();
            if (_resource.UserData.TryReadAllText(ReadEntriesPath, out var readEntriesText))
            {
                if (TryReadEntryKeys(readEntriesText, out var keys))
                {
                    _readEntryKeys.UnionWith(keys);
                    if (_resource.UserData.TryReadAllText(LastReadIdPath, out var lastReadIdText) &&
                        int.TryParse(lastReadIdText, out var lastReadId) && lastReadId >= 0)
                    {
                        LastReadId = lastReadId;
                    }
                }
            }
            else
            {
                var legacyPath = new ResPath($"/changelog_last_seen_{_configManager.GetCVar(CCVars.ServerId)}");
                if (_resource.UserData.TryReadAllText(legacyPath, out var legacyText) &&
                    int.TryParse(legacyText, out var legacyId) && legacyId >= 0 &&
                    (legacyId == 0 || _entryKeys.ContainsKey(legacyId)))
                {
                    // Existing IDs are preserved, so migrate only a marker belonging to this journal.
                    LastReadId = legacyId;
                    _readEntryKeys.UnionWith(_entryKeys.Where(entry => entry.Key <= legacyId).Select(entry => entry.Value));
                    TryWriteReadState(_readEntryKeys, LastReadId);
                }
            }

            NewChangelogEntries = _entryKeys.Values.Any(key => !_readEntryKeys.Contains(key));
            // Arcane-Edit-End

            NewChangelogEntriesChanged?.Invoke();
        }

        // Arcane-Start
        private static bool TryReadEntryKeys(string text, out HashSet<string> keys)
        {
            keys = new HashSet<string>();
            using var reader = new StringReader(text);
            if (reader.ReadLine() != ReadEntriesHeader)
                return false;

            while (reader.ReadLine() is { } key)
            {
                if (!IsValidEntryKey(key))
                    return false;

                keys.Add(key);
            }

            return true;
        }

        private static bool IsValidEntryKey(string key)
        {
            if (key.StartsWith("id:", StringComparison.Ordinal))
                return int.TryParse(key[3..], out var id) && id >= 0 && key == $"id:{id}";

            if (key != key.Trim())
                return false;

            try
            {
                var uri = new Uri(key);
                return uri.IsAbsoluteUri && !string.IsNullOrEmpty(uri.Host) &&
                       (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private bool TryWriteReadState(IEnumerable<string> keys, int lastReadId)
        {
            try
            {
                using (TextWriter writer = _resource.UserData.OpenWriteText(ReadEntriesPath))
                {
                    writer.WriteLine(ReadEntriesHeader);
                    foreach (var key in keys.OrderBy(key => key, StringComparer.Ordinal))
                        writer.WriteLine(key);
                }

                using TextWriter idWriter = _resource.UserData.OpenWriteText(LastReadIdPath);
                idWriter.Write(lastReadId.ToString());
                return true;
            }
            catch (Exception error)
            {
                _sawmill.Error($"Unable to save changelog read state: {error.Message}");
                return false;
            }
        }
        // Arcane-End

        private void OnServerIdCVarChanged(string newValue)
        {
            CheckLastSeenEntry();
        }

        public Task<List<Changelog>> LoadChangelog()
        {
            return Task.Run(() =>
            {
                var changelogs = new List<Changelog>();
                var directory = new ResPath("/Changelog");
                foreach (var file in _resource.ContentFindFiles(new ResPath("/Changelog/")))
                {
                    if (file.Directory != directory || file.Extension != "yml")
                        continue;

                    var yamlData = _resource.ContentFileReadYaml(file);

                    if (yamlData.Documents.Count == 0)
                        continue;

                    var node = yamlData.Documents[0].RootNode.ToDataNodeCast<MappingDataNode>();
                    var changelog = _serialization.Read<Changelog>(node, notNullableOverride: true);
                    if (string.IsNullOrWhiteSpace(changelog.Name))
                        changelog.Name = file.FilenameWithoutExtension;

                    changelogs.Add(changelog);
                }

                changelogs.Sort((a, b) => a.Order.CompareTo(b.Order));
                return changelogs;
            });
        }

        public void PostInject()
        {
            _sawmill = _logManager.GetSawmill(SawmillName);
        }

        /// <summary>
        ///     Tries to return a human-readable version number from the build.json file
        /// </summary>
        public string GetClientVersion()
        {
            var fork = _configManager.GetCVar(CVars.BuildForkId);
            var version = _configManager.GetCVar(CVars.BuildVersion);

            // This trimming might become annoying if down the line some codebases want to switch to a real
            // version format like "104.11.3" while others are still using the git hashes
            if (version.Length > 7)
                version = version[..7];

            if (string.IsNullOrEmpty(version) || string.IsNullOrEmpty(fork))
                return Loc.GetString("changelog-version-unknown");

            return Loc.GetString("changelog-version-tag",
                ("fork", fork),
                ("version", version));
        }

        [DataDefinition]
        public sealed partial class Changelog
        {
            /// <summary>
            ///     The name to use for this changelog.
            ///     If left unspecified, the name of the file is used instead.
            ///     Used during localization to find the user-displayed name of this changelog.
            /// </summary>
            [DataField("Name")]
            public string Name = string.Empty;

            /// <summary>
            ///     The individual entries in this changelog.
            ///     These are not kept around in memory in the changelog manager.
            /// </summary>
            [DataField("Entries")]
            public List<ChangelogEntry> Entries = new();

            /// <summary>
            ///     Whether or not this changelog will be displayed as a tab to non-admins.
            ///     These are still loaded by all clients, but not shown if they aren't an admin,
            ///     as they do not contain sensitive data and are publicly visible on GitHub.
            /// </summary>
            [DataField("AdminOnly")]
            public bool AdminOnly;

            /// <summary>
            ///     Used when ordering the changelog tabs for the user to see.
            ///     Larger numbers are displayed later, smaller numbers are displayed earlier.
            /// </summary>
            [DataField("Order")]
            public int Order;
        }

        [DataDefinition]
        public sealed partial class ChangelogEntry
        {
            [DataField("id")]
            public int Id { get; private set; }

            [DataField("author")]
            public string Author { get; private set; } = "";

            // Arcane-Start
            [DataField("prNumber")]
            public int? PullRequestNumber { get; private set; }

            [DataField("url")]
            public string? PullRequestUrl { get; private set; }
            // Arcane-End

            [DataField]
            public DateTime Time { get; private set; }

            [DataField("changes")]
            public List<ChangelogChange> Changes { get; private set; } = default!;
        }

        [DataDefinition]
        public sealed partial class ChangelogChange
        {
            [DataField("type")]
            public ChangelogLineType Type { get; private set; }

            [DataField("message")]
            public string Message { get; private set; } = "";
        }

        public enum ChangelogLineType
        {
            Add,
            Remove,
            Fix,
            Tweak,
        }
    }
}
