// Arcane-Start
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Content.Client.Humanoid;
using Content.Server.Database;
using Content.Shared.CCVar;
using Content.Shared.Humanoid;
using Content.Shared.Humanoid.Prototypes;
using Content.Shared.Preferences;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Robust.Client.GameObjects;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Log;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Physics;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._Arcane.Humanoid;

[TestFixture]
public sealed class SharedSizeCompatibilityProbeTest
{
    [Test]
    [Explicit("Uses only the local temporary arcane_size_ PostgreSQL fixture.")]
    public async Task ObserveLegacyProfileAndEntityAxes()
    {
        var database = Environment.GetEnvironmentVariable("ARCANE_DB_TEST_DATABASE");
        Assert.That(database, Does.StartWith("arcane_size_"));
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true });
        var server = pair.Server;
        var client = pair.Client;
        var cfg = server.ResolveDependency<IConfigurationManager>();
        var log = server.ResolveDependency<ILogManager>().GetSawmill("db.ops");
        var connection = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1", Port = 15432, Database = database, Username = "postgres",
            Password = Environment.GetEnvironmentVariable("ARCANE_DB_TEST_PASSWORD"),
        };
        var options = new DbContextOptionsBuilder<PostgresServerDbContext>().UseNpgsql(connection.ConnectionString).Options;
        var db = new ServerDbPostgres(options, connection.ConnectionString, cfg, log, log);
        var prefs = await db.GetPlayerPreferencesAsync(new NetUserId(new Guid("11111111-1111-4111-8111-111111111111")));
        Assert.That(prefs, Is.Not.Null);
        var profile = (HumanoidCharacterProfile)prefs!.Characters[0];
        var map = await pair.CreateTestMap();
        var entities = server.ResolveDependency<IEntityManager>();
        object serverObservation = null!;
        await server.WaitAssertion(() =>
        {
            var species = server.ResolveDependency<IPrototypeManager>().Index<SpeciesPrototype>(profile.Species);
            var human = entities.SpawnEntity("MobHuman", map.GridCoords);
            var system = entities.System<SharedHumanoidAppearanceSystem>();
            var before = Snapshot(entities, human);
            system.LoadProfile(human, profile);
            var applied = Snapshot(entities, human);
            Assert.That(applied.Height, Is.EqualTo(profile.Height).Within(0.0001f));
            Assert.That(applied.Width, Is.EqualTo(profile.Width).Within(0.0001f));
            serverObservation = new
            {
                LoadedHeight = profile.Height, LoadedWidth = profile.Width,
                Bounds = new { species.MinHeight, species.DefaultHeight, species.MaxHeight,
                    species.MinWidth, species.DefaultWidth, species.MaxWidth, species.SizeRatio,
                    species.AverageHeight, species.AverageWidth },
                Cvars = new
                {
                    Hitbox = cfg.GetCVar(CCVars.HeightAdjustModifiesHitbox),
                    Zoom = cfg.GetCVar(CCVars.HeightAdjustModifiesZoom),
                    Sprint = cfg.GetCVar(CCVars.HeightAdjustModifiesSprinting),
                    Flight = cfg.GetCVar(CCVars.HeightAdjustModifiesFlight),
                    Bloodstream = cfg.GetCVar(CCVars.HeightAdjustModifiesBloodstream),
                },
                Before = before, Applied = applied,
            };
        });

        object previewObservation = null!;
        await client.WaitAssertion(() =>
        {
            // This is the same client-side doll producer used by the old lobby.
            var clientEntities = client.ResolveDependency<IEntityManager>();
            var species = client.ResolveDependency<IPrototypeManager>().Index<SpeciesPrototype>(profile.Species);
            var doll = clientEntities.SpawnEntity(species.DollPrototype, MapCoordinates.Nullspace);
            clientEntities.System<HumanoidAppearanceSystem>().LoadProfile(doll, profile);
            var humanoid = clientEntities.GetComponent<HumanoidAppearanceComponent>(doll);
            var sprite = clientEntities.GetComponent<SpriteComponent>(doll);
            previewObservation = new
            {
                humanoid.Height, humanoid.Width, SpriteScale = new[] { sprite.Scale.X, sprite.Scale.Y },
            };
            clientEntities.DeleteEntity(doll);
        });
        File.WriteAllText(Path.Combine(TestContext.CurrentContext.WorkDirectory, "legacy-size-observations.json"),
            JsonSerializer.Serialize(new { Server = serverObservation, ClientPreview = previewObservation },
                new JsonSerializerOptions { WriteIndented = true }));
        db.Shutdown();
        await server.WaitPost(() => entities.System<SharedMapSystem>().DeleteMap(map.MapId));
        await pair.CleanReturnAsync();
    }

    private static AxisSnapshot Snapshot(IEntityManager entities, EntityUid human)
    {
        var humanoid = entities.GetComponent<HumanoidAppearanceComponent>(human);
        var fixtures = entities.GetComponent<FixturesComponent>(human);
        return new AxisSnapshot(humanoid.Height, humanoid.Width,
            fixtures.Fixtures.ToDictionary(pair => pair.Key, pair => pair.Value.Shape.Radius),
            fixtures.Fixtures.ToDictionary(pair => pair.Key, pair => pair.Value.Shape.ShapeType.ToString()));
    }

    private sealed record AxisSnapshot(float Height, float Width, Dictionary<string, float> Radii, Dictionary<string, string> Shapes);
}
// Arcane-End
