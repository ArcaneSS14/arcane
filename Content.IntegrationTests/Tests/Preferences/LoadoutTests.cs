// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Content.Server.Database;
using Content.Server.Preferences.Managers;
using Content.Shared._Arcane.DiscordRoles;
using Content.Shared._Arcane.Ghost;
using Content.Shared._Arcane.Sponsor;
using ServerDiscordRoleManager = Content.Server._Arcane.DiscordRoles.DiscordRoleManager;
using ClientDiscordRoleManager = Content.Client._Arcane.DiscordRoles.DiscordRoleManager;
using Content.Server.Station.Systems;
using Content.Shared.Inventory;
using Content.Shared.Preferences;
using Content.Shared.Preferences.Loadouts;
using Robust.Shared.GameObjects;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests.Preferences;

[TestFixture]
public sealed class LoadoutTests
{
    [TestPrototypes]
    private const string Prototypes = @"
- type: playTimeTracker
  id: PlayTimeLoadoutTester

- type: loadout
  id: TestJumpsuit
  equipment:
    jumpsuit: ClothingUniformJumpsuitColorGrey

- type: loadoutGroup
  id: LoadoutTesterJumpsuit
  name: generic-unknown
  loadouts:
  - TestJumpsuit

- type: roleLoadout
  id: JobLoadoutTester
  groups:
  - LoadoutTesterJumpsuit

- type: job
  id: LoadoutTester
  playTimeTracker: PlayTimeLoadoutTester
";

    private readonly Dictionary<string, EntProtoId> _expectedEquipment = new()
    {
        ["jumpsuit"] = "ClothingUniformJumpsuitColorGrey"
    };

    /// <summary>
    /// Checks that an empty loadout still spawns with default gear and not naked.
    /// </summary>
    [Test]
    public async Task TestEmptyLoadout()
    {
        var pair = await PoolManager.GetServerClient(new PoolSettings()
        {
            Dirty = true,
        });
        var server = pair.Server;

        var entManager = server.ResolveDependency<IEntityManager>();

        // Check that an empty role loadout spawns gear
        var stationSystem = entManager.System<StationSpawningSystem>();
        var inventorySystem = entManager.System<InventorySystem>();
        var testMap = await pair.CreateTestMap();

        await server.WaitAssertion(() =>
        {
            var profile = new HumanoidCharacterProfile();

            profile.SetLoadout(new RoleLoadout("LoadoutTester"));

            var tester = stationSystem.SpawnPlayerMob(testMap.GridCoords, job: "LoadoutTester", profile, station: null);

            var slotQuery = inventorySystem.GetSlotEnumerator(tester);
            var checkedCount = 0;
            while (slotQuery.NextItem(out var item, out var slot))
            {
                // Make sure the slot is valid
                Assert.That(_expectedEquipment.TryGetValue(slot.Name, out var expectedItem), $"Spawned item in unexpected slot: {slot.Name}");

                // Make sure that the item is the right one
                var meta = entManager.GetComponent<MetaDataComponent>(item);
                Assert.That(meta.EntityPrototype.ID, Is.EqualTo(expectedItem.Id), $"Spawned wrong item in slot {slot.Name}!");

                checkedCount++;
            }
            // Make sure the number of items is the same
            Assert.That(checkedCount, Is.EqualTo(_expectedEquipment.Count), "Number of items does not match expected!");

            entManager.DeleteEntity(tester);
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task SponsorRoleRevocationRejectsCachedAndReplayedLoadouts()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings
        {
            Connected = true,
            Fresh = true,
            Dirty = true,
            Destructive = true,
        });
        var server = pair.Server;
        var client = pair.Client;
        var entMan = server.EntMan;
        var roles = server.ResolveDependency<ServerDiscordRoleManager>();
        var clientRoles = client.ResolveDependency<ClientDiscordRoleManager>();
        var preferences = server.ResolveDependency<IServerPreferencesManager>();
        var db = server.ResolveDependency<IServerDbManager>();
        var session = pair.Player!;
        var testMap = await pair.CreateTestMap();

        async Task CompleteOnServer(Task task)
        {
            var timeout = Stopwatch.StartNew();
            while (!task.IsCompleted && timeout.Elapsed < TimeSpan.FromSeconds(10))
            {
                await pair.RunTicksSync(5);
                await Task.Delay(20);
            }
            Assert.That(task.IsCompleted, Is.True, "The operation must finish on the server thread.");
            await task;
        }

        await server.WaitAssertion(() =>
        {
            Assert.That(roles.HasRole(session, DiscordRole.SponsorTier2), Is.False);
            roles.SetRoleOverride(session.UserId, DiscordRole.SponsorTier2, true);
            Assert.That(SponsorRoleBenefits.GetTokenMultiplier(roles, session), Is.EqualTo(3));
            Assert.That(new SponsorGhostRestriction().CanUse(session, out _), Is.True);
        });
        await pair.RunTicksSync(10);
        await client.WaitAssertion(() =>
            Assert.That(clientRoles.HasRole(client.Session!, DiscordRole.SponsorTier2), Is.True));

        var selected = new RoleLoadout("JobBartender");
        selected.SelectedLoadouts["BartenderJumpsuit"] = [new Loadout { Prototype = "BartenderPatron" }];
        var profile = new HumanoidCharacterProfile().WithLoadout(selected);
        var staleProfile = profile.Clone();
        Task saved = Task.CompletedTask;
        await server.WaitPost(() => saved = preferences.SetProfile(session.UserId, 0, profile));
        await CompleteOnServer(saved);

        void CheckSpawn(bool sponsorExpected)
        {
            var current = (HumanoidCharacterProfile) preferences.GetPreferences(session.UserId).SelectedCharacter;
            var mob = entMan.System<StationSpawningSystem>().SpawnPlayerMob(testMap.GridCoords,
                job: "Bartender", current, station: null);
            try
            {
                Assert.That(entMan.System<InventorySystem>().TryGetSlotEntity(mob, "jumpsuit", out var item), Is.True);
                var prototype = entMan.GetComponent<MetaDataComponent>(item!.Value).EntityPrototype!.ID;
                Assert.That(prototype == "ClothingUniformBartender", Is.EqualTo(sponsorExpected));
            }
            finally
            {
                entMan.DeleteEntity(mob);
            }
        }
        await server.WaitAssertion(() => CheckSpawn(true));

        Task reload = Task.CompletedTask;
        await server.WaitPost(() =>
        {
            roles.SetRoleOverride(session.UserId, DiscordRole.SponsorTier2, false);
            db.InjectTestNotification(new DatabaseNotification
            {
                Channel = DiscordRoleConstants.UpdatedNotificationChannel,
                Payload = session.UserId.ToString(),
            });
            reload = roles.ReloadRoles(session);
        });
        await CompleteOnServer(reload);
        await pair.RunTicksSync(10);
        await server.WaitAssertion(() =>
        {
            Assert.That(roles.HasRole(session, DiscordRole.SponsorTier2), Is.False);
            Assert.That(SponsorRoleBenefits.GetTokenMultiplier(roles, session), Is.EqualTo(1));
            Assert.That(new SponsorGhostRestriction().CanUse(session, out _), Is.False);
            CheckSpawn(false);
        });
        await client.WaitAssertion(() =>
            Assert.That(clientRoles.HasRole(client.Session!, DiscordRole.SponsorTier2), Is.False));

        await server.WaitPost(() => saved = preferences.SetProfile(session.UserId, 0, staleProfile));
        await CompleteOnServer(saved);
        await server.WaitAssertion(() =>
        {
            Assert.That(roles.HasRole(session, DiscordRole.SponsorTier2), Is.False);
            var current = (HumanoidCharacterProfile) preferences.GetPreferences(session.UserId).SelectedCharacter;
            Assert.That(current.Loadouts["JobBartender"].SelectedLoadouts["BartenderJumpsuit"]
                .Any(item => item.Prototype == "BartenderPatron"), Is.False);
            CheckSpawn(false);
        });
        await pair.CleanReturnAsync();
    }

}