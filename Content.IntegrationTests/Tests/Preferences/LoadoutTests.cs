// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Npgsql;
using Robust.Shared.Configuration;
using Content.Shared.CCVar;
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
        var staleProfile = profile.WithLoadout(selected);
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

        Assert.That(staleProfile.Loadouts["JobBartender"].SelectedLoadouts["BartenderJumpsuit"]
            .Any(item => item.Prototype == "BartenderPatron"), Is.True, "Replay must retain the original sponsor selection.");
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

    [Test]
    [Explicit]
    public async Task PostgresRoleNotificationRevokesLiveRightsAfterStaleProfileSave()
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
        var connectionString = Environment.GetEnvironmentVariable("ARCANE_TEST_SPONSOR_POSTGRES");
        if (string.IsNullOrWhiteSpace(connectionString))
            Assert.Ignore("Set ARCANE_TEST_SPONSOR_POSTGRES to the local temporary sponsor fixture.");
        var target = new NpgsqlConnectionStringBuilder(connectionString);
        Assert.That(target.Host, Is.EqualTo("127.0.0.1"));
        Assert.That(target.Database, Does.StartWith("arcane_sponsor_"));
        var db = server.ResolveDependency<IServerDbManager>();
        var roles = server.ResolveDependency<ServerDiscordRoleManager>();
        var clientRoles = client.ResolveDependency<ClientDiscordRoleManager>();
        var connection = server.ResolveDependency<Content.Server.Connection.IConnectionManager>();
        var session = pair.Player!;
        await server.WaitPost(() =>
        {
            db.Shutdown();
            var cfg = server.ResolveDependency<IConfigurationManager>();
            cfg.SetCVar(CCVars.DatabaseEngine, "postgres");
            cfg.SetCVar(CCVars.DatabaseSynchronous, false);
            cfg.SetCVar(CCVars.DatabasePgHost, target.Host);
            cfg.SetCVar(CCVars.DatabasePgPort, target.Port);
            cfg.SetCVar(CCVars.DatabasePgDatabase, target.Database!);
            cfg.SetCVar(CCVars.DatabasePgUsername, target.Username!);
            cfg.SetCVar(CCVars.DatabasePgPassword, target.Password!);
            db.Init();
        });
        await db.UpdatePlayerRecordAsync(session.UserId, session.Name, System.Net.IPAddress.Loopback, null);
        var profile = new HumanoidCharacterProfile();
        if (await db.GetPlayerPreferencesAsync(session.UserId, default) == null)
            await db.InitPrefsAsync(session.UserId, profile, default);
        await using var sql = new NpgsqlConnection(connectionString);
        await sql.OpenAsync();
        var discord = (decimal) DateTime.UtcNow.Ticks;
        var roleId = (decimal) Content.Server._Arcane.DiscordRoles.DiscordRoleIds.All[DiscordRole.SponsorTier2];
        await using (var command = new NpgsqlCommand("""
            INSERT INTO rmc_discord_accounts(rmc_discord_accounts_id) VALUES (@discord);
            INSERT INTO rmc_linked_accounts(player_id, discord_id) VALUES (@player, @discord)
                ON CONFLICT (player_id) DO UPDATE SET discord_id = EXCLUDED.discord_id;
            INSERT INTO rmc_discord_account_roles(discord_id, role_id) VALUES (@discord, @role);
            UPDATE rmc_discord_accounts SET roles_updated_at = now() WHERE rmc_discord_accounts_id = @discord;
            """, sql))
        {
            command.Parameters.AddWithValue("discord", discord);
            command.Parameters.AddWithValue("player", session.UserId.UserId);
            command.Parameters.AddWithValue("role", roleId);
            await command.ExecuteNonQueryAsync();
        }

        async Task CheckPriority(bool expected)
        {
            Task<bool> check = Task.FromResult(!expected);
            await server.WaitPost(() => check = connection.HasPrivilegedJoin(session));
            var timeout = Stopwatch.StartNew();
            while (!check.IsCompleted && timeout.Elapsed < TimeSpan.FromSeconds(10))
            {
                await pair.RunTicksSync(5);
                await Task.Delay(20);
            }
            Assert.That(check.IsCompleted, Is.True, "The live priority check must finish on the server thread.");
            Assert.That(await check, Is.EqualTo(expected));
        }

        async Task NotifyAndWait(bool expected)
        {
            var timeout = Stopwatch.StartNew();
            while (timeout.Elapsed < TimeSpan.FromSeconds(10))
            {
                await db.SendNotification(new DatabaseNotification
                {
                    Channel = DiscordRoleConstants.UpdatedNotificationChannel,
                    Payload = session.UserId.ToString(),
                });
                await pair.RunTicksSync(5);
                var matching = false;
                await server.WaitPost(() => matching = roles.HasRole(session, DiscordRole.SponsorTier2) == expected);
                if (matching)
                    return;
                await Task.Delay(20);
            }
            Assert.Fail($"Discord role notification did not reach the live role manager (expected {expected}).");
        }
        await NotifyAndWait(true);
        await pair.RunTicksSync(10);
        await CheckPriority(true);
        await client.WaitAssertion(() => Assert.That(clientRoles.HasRole(client.Session!, DiscordRole.SponsorTier2), Is.True));

        await using (var command = new NpgsqlCommand("""
            DELETE FROM rmc_discord_account_roles WHERE discord_id = @discord AND role_id = @role;
            UPDATE rmc_discord_accounts SET roles_updated_at = now() WHERE rmc_discord_accounts_id = @discord;
            """, sql))
        {
            command.Parameters.AddWithValue("discord", discord);
            command.Parameters.AddWithValue("role", roleId);
            await command.ExecuteNonQueryAsync();
        }
        await NotifyAndWait(false);
        await pair.RunTicksSync(10);
        await CheckPriority(false);
        await client.WaitAssertion(() => Assert.That(clientRoles.HasRole(client.Session!, DiscordRole.SponsorTier2), Is.False));

        await db.SaveCharacterSlotAsync(session.UserId, profile, 0);
        Task reload = Task.CompletedTask;
        await server.WaitPost(() => reload = roles.ReloadRoles(session));
        var reloadTimeout = Stopwatch.StartNew();
        while (!reload.IsCompleted && reloadTimeout.Elapsed < TimeSpan.FromSeconds(10))
        {
            await pair.RunTicksSync(5);
            await Task.Delay(20);
        }
        Assert.That(reload.IsCompleted, Is.True, "The role reload must finish on the server thread.");
        await reload;
        await server.WaitAssertion(() =>
        {
            Assert.That(roles.HasRole(session, DiscordRole.SponsorTier2), Is.False);
        });
        await CheckPriority(false);
        Assert.That(await db.GetDiscordRoleIds(session.UserId, default), Is.Empty);
        await pair.CleanReturnAsync();
    }

    [Test]
    [Explicit]
    public async Task PostgresOlderRoleReloadCannotRestoreRevokedRights()
    {
        var connectionString = Environment.GetEnvironmentVariable("ARCANE_TEST_SPONSOR_RACE_POSTGRES");
        if (string.IsNullOrWhiteSpace(connectionString))
            Assert.Ignore("Set ARCANE_TEST_SPONSOR_RACE_POSTGRES to the isolated local role-race fixture.");
        var target = new NpgsqlConnectionStringBuilder(connectionString);
        Assert.That(target.Host, Is.EqualTo("127.0.0.1"));
        Assert.That(target.Database, Does.StartWith("arcane_sponsor_race_"));
        await using var pair = await PoolManager.GetServerClient(new PoolSettings
        {
            Connected = true,
            Fresh = true,
            Dirty = true,
            Destructive = true,
        });
        var server = pair.Server;
        var client = pair.Client;
        var db = server.ResolveDependency<IServerDbManager>();
        var roles = server.ResolveDependency<ServerDiscordRoleManager>();
        var clientRoles = client.ResolveDependency<ClientDiscordRoleManager>();
        var connection = server.ResolveDependency<Content.Server.Connection.IConnectionManager>();
        var session = pair.Player!;
        await server.WaitPost(() =>
        {
            db.Shutdown();
            var cfg = server.ResolveDependency<IConfigurationManager>();
            cfg.SetCVar(CCVars.DatabaseEngine, "postgres");
            cfg.SetCVar(CCVars.DatabaseSynchronous, false);
            cfg.SetCVar(CCVars.DatabasePgConcurrency, 4);
            cfg.SetCVar(CCVars.DatabasePgHost, target.Host);
            cfg.SetCVar(CCVars.DatabasePgPort, target.Port);
            cfg.SetCVar(CCVars.DatabasePgDatabase, target.Database!);
            cfg.SetCVar(CCVars.DatabasePgUsername, target.Username!);
            cfg.SetCVar(CCVars.DatabasePgPassword, target.Password!);
            db.Init();
        });
        await db.UpdatePlayerRecordAsync(session.UserId, session.Name, System.Net.IPAddress.Loopback, null);
        await using var sql = new NpgsqlConnection(connectionString);
        await using var gate = new NpgsqlConnection(connectionString);
        await sql.OpenAsync();
        await gate.OpenAsync();
        var discord = (decimal) DateTime.UtcNow.Ticks;
        var roleId = (decimal) Content.Server._Arcane.DiscordRoles.DiscordRoleIds.All[DiscordRole.SponsorTier2];
        await using (var command = new NpgsqlCommand("""
            DELETE FROM rmc_discord_account_roles;
            INSERT INTO rmc_discord_accounts(rmc_discord_accounts_id) VALUES (@discord);
            INSERT INTO rmc_linked_accounts(player_id, discord_id) VALUES (@player, @discord)
                ON CONFLICT (player_id) DO UPDATE SET discord_id = EXCLUDED.discord_id;
            INSERT INTO rmc_discord_account_roles(discord_id, role_id) VALUES (@discord, @role);
            """, sql))
        {
            command.Parameters.AddWithValue("discord", discord);
            command.Parameters.AddWithValue("player", session.UserId.UserId);
            command.Parameters.AddWithValue("role", roleId);
            await command.ExecuteNonQueryAsync();
        }

        async Task CompleteOnServer(Task task)
        {
            var timeout = Stopwatch.StartNew();
            while (!task.IsCompleted && timeout.Elapsed < TimeSpan.FromSeconds(10))
            {
                await pair.RunTicksSync(5);
                await Task.Delay(10);
            }
            Assert.That(task.IsCompleted, Is.True, "The public operation must finish on the server thread.");
            await task;
        }

        async Task CheckRevoked(string phase)
        {
            var serverRole = true;
            var clientRole = true;
            Task<bool> priority = Task.FromResult(true);
            await server.WaitPost(() =>
            {
                serverRole = roles.HasRole(session, DiscordRole.SponsorTier2);
                priority = connection.HasPrivilegedJoin(session);
            });
            await CompleteOnServer(priority);
            var hasPriority = await priority;
            await pair.RunTicksSync(10);
            await client.WaitPost(() => clientRole = clientRoles.HasRole(client.Session!, DiscordRole.SponsorTier2));
            TestContext.Out.WriteLine($"{phase}: serverRole={serverRole}, clientRole={clientRole}, priority={hasPriority}");
            Assert.Multiple(() =>
            {
                Assert.That(serverRole, Is.False, $"{phase}: server role must remain revoked.");
                Assert.That(clientRole, Is.False, $"{phase}: client role must remain revoked.");
                Assert.That(hasPriority, Is.False, $"{phase}: priority must remain revoked.");
            });
        }

        var installed = false;
        var held = false;
        Task older = Task.CompletedTask;
        Task newer = Task.CompletedTask;
        try
        {
            await using (var command = new NpgsqlCommand("SELECT pg_advisory_lock(1433143, 9143)", gate))
                await command.ExecuteNonQueryAsync();
            held = true;
            await using (var transaction = await sql.BeginTransactionAsync())
            {
                await using var command = new NpgsqlCommand("""
                    ALTER TABLE rmc_discord_account_roles RENAME TO arcane_test_role_rows;
                    CREATE FUNCTION arcane_test_delay_role(role_value numeric) RETURNS numeric
                    LANGUAGE plpgsql VOLATILE AS $gate$
                    BEGIN
                        PERFORM pg_advisory_xact_lock(1433143, 9143);
                        RETURN role_value;
                    END;
                    $gate$;
                    CREATE VIEW rmc_discord_account_roles AS
                        SELECT discord_id, arcane_test_delay_role(role_id) AS role_id FROM arcane_test_role_rows;
                    """, sql, transaction);
                await command.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }
            installed = true;
            await server.WaitPost(() => older = roles.ReloadRoles(session));
            var blocked = false;
            var timeout = Stopwatch.StartNew();
            while (!blocked && timeout.Elapsed < TimeSpan.FromSeconds(10))
            {
                await pair.RunTicksSync(5);
                await using var command = new NpgsqlCommand("""
                    SELECT EXISTS (SELECT 1 FROM pg_locks
                        WHERE locktype = 'advisory' AND NOT granted
                        AND classid = 1433143::oid AND objid = 9143::oid AND objsubid = 2
                        AND database = (SELECT oid FROM pg_database WHERE datname = current_database()))
                    """, sql);
                blocked = (bool) (await command.ExecuteScalarAsync())!;
                if (!blocked)
                    await Task.Delay(10);
            }
            Assert.That(blocked, Is.True, "The older query must reach the MVCC role-read advisory barrier.");
            Assert.That(older.IsCompleted, Is.False);
            await using (var command = new NpgsqlCommand("DELETE FROM arcane_test_role_rows", sql))
                Assert.That(await command.ExecuteNonQueryAsync(), Is.EqualTo(1));
            await server.WaitPost(() => newer = roles.ReloadRoles(session));
            await CompleteOnServer(newer);
            Assert.That(older.IsCompleted, Is.False, "The revoke query must finish before the older grant query.");
            await CheckRevoked("Newer revoke completed while older grant is blocked");
            await using (var command = new NpgsqlCommand("SELECT pg_advisory_unlock(1433143, 9143)", gate))
                await command.ExecuteNonQueryAsync();
            held = false;
            await CompleteOnServer(older);
            await CheckRevoked("Older grant completed after newer revoke");
        }
        finally
        {
            if (held)
            {
                await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(1433143, 9143)", gate);
                await command.ExecuteNonQueryAsync();
            }
            try
            {
                await CompleteOnServer(Task.WhenAll(older, newer));
            }
            finally
            {
                if (installed)
                {
                    await using var command = new NpgsqlCommand("""
                        DROP VIEW rmc_discord_account_roles;
                        ALTER TABLE arcane_test_role_rows RENAME TO rmc_discord_account_roles;
                        DROP FUNCTION arcane_test_delay_role(numeric);
                        """, sql);
                    await command.ExecuteNonQueryAsync();
                }
            }
        }
        await pair.CleanReturnAsync();
    }

}