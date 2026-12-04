using System.Threading;
using Content.Client.Lobby;
using Content.Shared.CCVar;
using Content.Server.Database;
using Content.Server.Preferences.Managers;
using Content.Shared.Preferences;
using Robust.Shared.Network;

namespace Content.IntegrationTests.Tests._Arcane.Preferences;

[TestFixture]
public sealed class ProfileConcurrencyTest
{
    [TestCase("P.R.T.C.L - 408", "PRTCL - 408")]
    [TestCase("S.T.B.L.T - 156", "STBLT - 156")]
    public async Task EditorMergesDisjointFieldsAndReloadsConflicts(string rawName, string displayedName)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true });
        var server = pair.Server;
        var client = pair.Client;
        var user = client.User!.Value;
        var clientPrefs = client.Resolve<IClientPreferencesManager>();
        var serverPrefs = server.Resolve<IServerPreferencesManager>();
        var database = server.Resolve<IServerDbManager>();
        var savedEvents = 0;
        var responses = 0;
        void Received() => Interlocked.Increment(ref responses);
        void Saved(CharacterProfileSavedEventArgs args)
        {
            if (args.Session.UserId == user)
                Interlocked.Increment(ref savedEvents);
        }

        await server.WaitPost(() => serverPrefs.CharacterProfileSaved += Saved);
        try
        {
            // A generated Xeno name may contain dots that the displayed profile removes.
            // Keep the species; exercise the real stored -> sanitized -> exported baseline.
            var seed = ((HumanoidCharacterProfile) clientPrefs.Preferences.Characters[0])
                .WithName(rawName).WithOOCFlavorText("");
            await database.SaveCharacterSlotAsync(user, seed, 0);
            var session = server.PlayerMan.GetSessionById(user);
            Task loading = Task.CompletedTask;
            await server.WaitPost(() =>
            {
                server.CfgMan.SetCVar(CCVars.RestrictedNames, true);
                loading = serverPrefs.LoadData(session, default);
            });
            await loading;
            await server.WaitPost(() => serverPrefs.FinishLoad(session));
            await pair.RunTicksSync(10);
            await PoolManager.WaitUntil(client, () =>
                clientPrefs.Preferences.Characters[0].Name == displayedName);
            Assert.That((await database.GetPlayerPreferencesAsync(user, default))!.Characters[0].Name,
                Is.EqualTo(rawName), "Displaying the sanitized name must not rewrite the raw stored name.");
            var original = (HumanoidCharacterProfile) clientPrefs.Preferences.Characters[0];
            var originalToken = clientPrefs.GetProfileSaveToken(0);
            var remote = original.WithOOCFlavorText("A separately accepted fictional OOC edit.");
            await database.SaveCharacterSlotAsync(user, remote, 0);
            await client.WaitPost(() =>
            {
                clientPrefs.OnServerDataLoaded += Received;
                var proposal = original.WithName("Concurrent Fictional Person");
                clientPrefs.UpdateCharacter(proposal, 0);
                // Repeat before receiving an acknowledgement, using the same displayed baseline token.
                clientPrefs.UpdateCharacter(proposal, 0);
            });
            await pair.RunTicksSync(10);
            await PoolManager.WaitUntil(client, () => Volatile.Read(ref responses) >= 2);
            await pair.RunTicksSync(10);
            await client.WaitPost(() => clientPrefs.OnServerDataLoaded -= Received);

            var merged = (HumanoidCharacterProfile) clientPrefs.Preferences.Characters[0];
            var mergedStored = (await database.GetPlayerPreferencesAsync(user, default))!.Characters[0];
            Assert.Multiple(() =>
            {
                Assert.That(responses, Is.EqualTo(2), "Both submitted updates must acknowledge before final assertions.");
                Assert.That(mergedStored.MemberwiseEquals(merged), Is.True);
                Assert.That(merged.Name, Is.EqualTo("Concurrent Fictional Person"));
                Assert.That(merged.OocFlavorText, Is.EqualTo(remote.OocFlavorText));
                Assert.That(serverPrefs.GetPreferences(user).Characters[0].MemberwiseEquals(merged), Is.True);
                Assert.That(savedEvents, Is.EqualTo(1));
            });

            Assert.That(clientPrefs.GetProfileSaveToken(0), Is.Not.EqualTo(originalToken));
            await client.WaitPost(() => clientPrefs.UpdateCharacter(
                original.WithName("Outdated Editor Proposal"), 0, originalToken));
            await pair.RunTicksSync(10);
            await PoolManager.WaitUntil(client, () => clientPrefs.Preferences.Characters[0].Name == merged.Name);
            Assert.That(serverPrefs.GetPreferences(user).Characters[0].MemberwiseEquals(merged), Is.True);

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
            await client.WaitPost(() => client.Resolve<IClientNetManager>().ClientSendMessage(new MsgUpdateCharacter
            {
                Slot = 0, Profile = accepted.WithName("Unrecognized Token Candidate"), BaselineToken = Guid.NewGuid(),
            }));
            await pair.RunTicksSync(10);
            Assert.That(((HumanoidCharacterProfile) clientPrefs.Preferences.Characters[0]).Name, Is.EqualTo(accepted.Name));

        }
        finally
        {
            await client.WaitPost(() => clientPrefs.OnServerDataLoaded -= Received);
            await server.WaitPost(() => serverPrefs.CharacterProfileSaved -= Saved);
            await pair.CleanReturnAsync();
        }
    }

    [Test]
    public async Task StaleDeleteRetainsConcurrentEditAndRequiresFreshIntent()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true });
        var client = pair.Client;
        var user = client.User!.Value;
        var preferences = client.Resolve<IClientPreferencesManager>();
        var database = pair.Server.Resolve<IServerDbManager>();
        await client.WaitPost(() => preferences.CreateCharacter(
            ((HumanoidCharacterProfile) preferences.Preferences.Characters[0]).WithName("Fictional Delete Fixture")));
        await pair.RunTicksSync(10);
        Assert.That(preferences.Preferences.Characters.ContainsKey(1), Is.True);
        var held = (HumanoidCharacterProfile) preferences.Preferences.Characters[1];
        var accepted = held.WithOOCFlavorText("An accepted edit after the delete baseline.");
        await database.SaveCharacterSlotAsync(user, accepted, 1);
        await client.WaitPost(() => preferences.DeleteCharacter(1));
        await pair.RunTicksSync(10);
        var stored = await database.GetPlayerPreferencesAsync(user, default);
        Assert.That(stored!.Characters.ContainsKey(1), Is.True,
            "A stale delete must retain the concurrently edited character slot.");
        Assert.That(((HumanoidCharacterProfile) stored.Characters[1]).OocFlavorText, Is.EqualTo(accepted.OocFlavorText));
        await PoolManager.WaitUntil(client, () => preferences.Preferences.Characters.ContainsKey(1));
        Assert.That(((HumanoidCharacterProfile) preferences.Preferences.Characters[1]).OocFlavorText, Is.EqualTo(accepted.OocFlavorText));
        await client.WaitPost(() => preferences.DeleteCharacter(1));
        await pair.RunTicksSync(10);
        stored = await database.GetPlayerPreferencesAsync(user, default);
        Assert.That(stored!.Characters.ContainsKey(1), Is.False, "A fresh delete intent must be accepted.");
        await pair.CleanReturnAsync();
    }

}
