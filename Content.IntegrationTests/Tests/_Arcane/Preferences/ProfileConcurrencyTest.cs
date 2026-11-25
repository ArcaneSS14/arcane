using Content.Client.Lobby;
using Content.Server.Database;
using Content.Server.Preferences.Managers;
using Content.Shared.Preferences;

namespace Content.IntegrationTests.Tests._Arcane.Preferences;

[TestFixture]
public sealed class ProfileConcurrencyTest
{
    [Test]
    public async Task EditorMergesDisjointFieldsAndReloadsConflicts()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true });
        var server = pair.Server;
        var client = pair.Client;
        var user = client.User!.Value;
        var clientPrefs = client.Resolve<IClientPreferencesManager>();
        var serverPrefs = server.Resolve<IServerPreferencesManager>();
        var database = server.Resolve<IServerDbManager>();
        var savedEvents = 0;
        void Saved(CharacterProfileSavedEventArgs args)
        {
            if (args.Session.UserId == user)
                savedEvents++;
        }

        await server.WaitPost(() => serverPrefs.CharacterProfileSaved += Saved);
        try
        {
            var original = (HumanoidCharacterProfile) clientPrefs.Preferences.Characters[0];
            var remote = original.WithOOCFlavorText("A separately accepted fictional OOC edit.");
            await database.SaveCharacterSlotAsync(user, remote, 0);
            await client.WaitPost(() =>
            {
                var proposal = original.WithName("Concurrent Fictional Person");
                clientPrefs.UpdateCharacter(proposal, 0);
                // Repeat before receiving an acknowledgement, using the same displayed baseline token.
                clientPrefs.UpdateCharacter(proposal, 0);
            });
            await pair.RunTicksSync(10);
            await PoolManager.WaitUntil(client, () =>
                ((HumanoidCharacterProfile) clientPrefs.Preferences.Characters[0]).OocFlavorText == remote.OocFlavorText);

            var merged = (HumanoidCharacterProfile) clientPrefs.Preferences.Characters[0];
            Assert.Multiple(() =>
            {
                Assert.That(merged.Name, Is.EqualTo("Concurrent Fictional Person"));
                Assert.That(merged.OocFlavorText, Is.EqualTo(remote.OocFlavorText));
                Assert.That(serverPrefs.GetPreferences(user).Characters[0].MemberwiseEquals(merged), Is.True);
                Assert.That(savedEvents, Is.EqualTo(1));
            });

            var accepted = merged.WithName("Remote Fictional Person");
            await database.SaveCharacterSlotAsync(user, accepted, 0);
            await client.WaitPost(() => clientPrefs.UpdateCharacter(merged.WithName("Stale Fictional Person"), 0));
            await pair.RunTicksSync(10);
            await PoolManager.WaitUntil(client, () =>
                ((HumanoidCharacterProfile) clientPrefs.Preferences.Characters[0]).Name == accepted.Name);

            var reloaded = clientPrefs.Preferences.Characters[0];
            var stored = await database.GetPlayerPreferencesAsync(user, default);
            Assert.Multiple(() =>
            {
                Assert.That(reloaded.MemberwiseEquals(accepted), Is.True);
                Assert.That(serverPrefs.GetPreferences(user).Characters[0].MemberwiseEquals(accepted), Is.True);
                Assert.That(stored!.Characters[0].MemberwiseEquals(accepted), Is.True);
                Assert.That(savedEvents, Is.EqualTo(1), "A rejected save must not report a successful profile save.");
            });
        }
        finally
        {
            await server.WaitPost(() => serverPrefs.CharacterProfileSaved -= Saved);
        }

        await pair.CleanReturnAsync();
    }
}
