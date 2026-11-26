using System.Linq;
using System.Text.Json;
using System.Collections.Concurrent;
using System.Threading;
using Content.Client.Lobby;
using Content.Server.Database;
using Content.Server.Preferences.Managers;
using Content.Shared.Preferences;
using Microsoft.EntityFrameworkCore;
using Robust.Shared.Network;

namespace Content.IntegrationTests.Tests._Arcane.Preferences;

[TestFixture]
public sealed class ProfileConcurrencyTest
{
    [Test]
    public async Task EditorDuplicateResponsesSettleBeforeAssertions()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true });
        var server = pair.Server;
        var client = pair.Client;
        var user = client.User!.Value;
        var clientPrefs = client.Resolve<IClientPreferencesManager>();
        var serverPrefs = server.Resolve<IServerPreferencesManager>();
        var database = server.Resolve<IServerDbManager>();
        var transcript = new ConcurrentQueue<string>();
        var responseCount = 0;
        var savedEvents = 0;
        const string expectedName = "Concurrent Fictional Person";
        const string remoteOoc = "A separately accepted fictional OOC edit.";
        void Saved(CharacterProfileSavedEventArgs args)
        {
            if (args.Session.UserId != user)
                return;
            transcript.Enqueue($"SAVED {Interlocked.Increment(ref savedEvents)} {args.Profile.Name}");
        }
        void Received()
        {
            var value = (HumanoidCharacterProfile) clientPrefs.Preferences.Characters[0];
            var count = Interlocked.Increment(ref responseCount);
            transcript.Enqueue($"RESPONSE {count} name={value.Name} ooc={value.OocFlavorText} saved={Volatile.Read(ref savedEvents)}");
            if (value.OocFlavorText == remoteOoc && value.Name != expectedName)
                transcript.Enqueue("EARLY_OOC_PREDICATE_WITHOUT_NAME");
        }
        await server.WaitPost(() => serverPrefs.CharacterProfileSaved += Saved);
        await client.WaitPost(() => clientPrefs.OnServerDataLoaded += Received);
        HumanoidCharacterProfile finalClient = null!;
        ICharacterProfile finalServer = null!;
        ICharacterProfile finalStored = null!;
        try
        {
            var original = (HumanoidCharacterProfile) clientPrefs.Preferences.Characters[0];
            transcript.Enqueue($"INITIAL species={original.Species} name={original.Name}");
            await database.SaveCharacterSlotAsync(user, original.WithOOCFlavorText(remoteOoc), 0);
            await client.WaitPost(() =>
            {
                var proposal = original.WithName(expectedName);
                clientPrefs.UpdateCharacter(proposal, 0);
                var firstPayload = ServerDbBase.ConvertProfiles(proposal, 0);
                clientPrefs.UpdateCharacter(proposal, 0);
                var secondPayload = ServerDbBase.ConvertProfiles(proposal, 0);
                transcript.Enqueue("FIRST_PAYLOAD " + Describe(firstPayload));
                transcript.Enqueue("SECOND_PAYLOAD " + Describe(secondPayload));
                transcript.Enqueue("PAYLOADS_EQUAL " + ProfileEditMerger.StoredMatches(firstPayload, secondPayload));
            });
            await pair.RunTicksSync(10);
            await PoolManager.WaitUntil(client, () => Volatile.Read(ref responseCount) >= 2);
            await pair.RunTicksSync(10);
            finalClient = (HumanoidCharacterProfile) clientPrefs.Preferences.Characters[0];
            finalServer = serverPrefs.GetPreferences(user).Characters[0];
            finalStored = (await database.GetPlayerPreferencesAsync(user, default))!.Characters[0];
            transcript.Enqueue($"FINAL client={finalClient.Name} server={finalServer.Name} db={finalStored.Name} responses={responseCount} saved={savedEvents}");
        }
        finally
        {
            await client.WaitPost(() => clientPrefs.OnServerDataLoaded -= Received);
            await server.WaitPost(() => serverPrefs.CharacterProfileSaved -= Saved);
            foreach (var line in transcript)
                TestContext.WriteLine(line);
        }
        await pair.CleanReturnAsync();
        Assert.Multiple(() =>
        {
            Assert.That(responseCount, Is.EqualTo(2), "Both submitted updates must have replied.");
            Assert.That(savedEvents, Is.EqualTo(1));
            Assert.That(finalClient.Name, Is.EqualTo(expectedName));
            Assert.That(finalClient.OocFlavorText, Is.EqualTo(remoteOoc));
            Assert.That(finalServer.MemberwiseEquals(finalClient), Is.True);
            Assert.That(finalStored.MemberwiseEquals(finalClient), Is.True);
        });
    }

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
            var before = (await database.GetProfileEditingDataAsync(user))!;
            var held = ProfileEditBaseline.FromPresented(before.Profiles[0],
                (HumanoidCharacterProfile) serverPrefs.GetPreferences(user).Characters[0], 0);
            var remote = original.WithOOCFlavorText("A separately accepted fictional OOC edit.");
            await database.SaveCharacterSlotAsync(user, remote, 0);
            var afterRemote = (await database.GetProfileEditingDataAsync(user))!;
            var proposal = original.WithName("Concurrent Fictional Person");
            await client.WaitPost(() =>
            {
                clientPrefs.UpdateCharacter(proposal, 0);
                // Repeat before receiving an acknowledgement, using the same displayed baseline token.
                clientPrefs.UpdateCharacter(proposal, 0);
            });
            await pair.RunTicksSync(10);
            await PoolManager.WaitUntil(client, () =>
                ((HumanoidCharacterProfile) clientPrefs.Preferences.Characters[0]).OocFlavorText == remote.OocFlavorText);

            var merged = (HumanoidCharacterProfile) clientPrefs.Preferences.Characters[0];
            if (merged.Name != "Concurrent Fictional Person")
            {
                HumanoidCharacterProfile validated = null!;
                await server.WaitPost(() => validated = (HumanoidCharacterProfile) proposal.Validated(
                    server.PlayerMan.GetSessionById(user), server.InstanceDependencyCollection));
                var desired = ServerDbBase.ConvertProfiles(validated, 0);
                TestContext.WriteLine("PROFILE_DIAGNOSTIC_STORED " + Describe(held.Stored));
                TestContext.WriteLine("PROFILE_DIAGNOSTIC_PRESENTED " + Describe(held.Presented));
                TestContext.WriteLine("PROFILE_DIAGNOSTIC_CURRENT " + Describe(afterRemote.Profiles[0]));
                TestContext.WriteLine("PROFILE_DIAGNOSTIC_PROPOSED " + Describe(desired));
                using var diagnostic = new SqliteServerDbContext(new DbContextOptionsBuilder<SqliteServerDbContext>()
                    .UseSqlite("Data Source=:memory:").Options);
                try
                {
                    ProfileEditMerger.Apply(diagnostic, afterRemote.Profiles[0], held, desired);
                    TestContext.WriteLine("PROFILE_DIAGNOSTIC_TYPED_MERGE_ACCEPTED");
                }
                catch (ProfileEditConflictException error)
                {
                    TestContext.WriteLine("PROFILE_DIAGNOSTIC_TYPED_MERGE_CONFLICT " + error);
                }
            }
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
            await client.WaitPost(() => client.Resolve<IClientNetManager>().ClientSendMessage(new MsgUpdateCharacter
            {
                Slot = 0, Profile = accepted.WithName("Unrecognized Token Candidate"), BaselineToken = Guid.NewGuid(),
            }));
            await pair.RunTicksSync(10);
            Assert.That(((HumanoidCharacterProfile) clientPrefs.Preferences.Characters[0]).Name, Is.EqualTo(accepted.Name));

        }
        finally
        {
            await server.WaitPost(() => serverPrefs.CharacterProfileSaved -= Saved);
        }

        await pair.CleanReturnAsync();
    }

    private static string Describe(Profile profile) => JsonSerializer.Serialize(new
    {
        profile.CharacterName, profile.OOCFlavorText, profile.Species, profile.CustomSpeciesName,
        profile.Age, profile.Sex, profile.Gender, profile.Height, profile.Width, profile.Voice, profile.BarkVoice,
        profile.HairName, profile.HairColor, profile.HairGradientEnabled, profile.HairGradientData,
        profile.FacialHairName, profile.FacialHairColor, profile.SkinColor, profile.EyeColor,
        Markings = profile.Markings?.RootElement.GetRawText(),
        Jobs = profile.Jobs.Select(row => (row.JobName, row.Priority).ToString()),
        Traits = profile.Traits.Select(row => row.TraitName),
        Titles = profile.AltTitles.Select(row => (row.RoleName, row.AlternateTitle).ToString()),
    });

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
