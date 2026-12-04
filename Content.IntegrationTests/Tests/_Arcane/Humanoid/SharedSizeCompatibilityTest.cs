using Content.Client.Humanoid;
using Content.Server.Database;
using Content.Shared.Humanoid;
using Content.Shared.Humanoid.Prototypes;
using Content.Shared.Preferences;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._Arcane.Humanoid;

[TestFixture]
public sealed class SharedSizeCompatibilityTest
{
    private static readonly ProtoId<SpeciesPrototype> Human = "Human";
    private static readonly EntProtoId HumanMob = "MobHuman";

    [Test]
    public async Task StoredHeightAndWidthApplyToCharacterAndLobbyPreview()
    {
        const float height = 1.05f;
        const float width = 0.95f;

        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true });
        var server = pair.Server;
        var client = pair.Client;
        var user = client.User!.Value;
        var database = server.ResolveDependency<IServerDbManager>();
        HumanoidCharacterProfile profile = null!;
        await server.WaitPost(() =>
            profile = HumanoidCharacterProfile.DefaultWithSpecies(Human).WithHeight(height).WithWidth(width));
        await database.SaveCharacterSlotAsync(user, profile, 0);
        var preferences = await database.GetPlayerPreferencesAsync(user, default);
        var stored = (HumanoidCharacterProfile) preferences!.Characters[0];
        AssertAxes(stored.Height, stored.Width, height, width);

        var map = await pair.CreateTestMap();
        var serverEntities = server.ResolveDependency<IEntityManager>();
        await server.WaitAssertion(() =>
        {
            var humanoid = serverEntities.SpawnAtPosition(HumanMob, map.GridCoords);
            serverEntities.System<SharedHumanoidAppearanceSystem>().LoadProfile(humanoid, stored);
            var appearance = serverEntities.GetComponent<HumanoidAppearanceComponent>(humanoid);
            AssertAxes(appearance.Height, appearance.Width, height, width);
        });

        await client.WaitAssertion(() =>
        {
            var entityManager = client.ResolveDependency<IEntityManager>();
            var species = client.ResolveDependency<IPrototypeManager>().Index(Human);
            var doll = entityManager.Spawn(species.DollPrototype, MapCoordinates.Nullspace);
            entityManager.System<HumanoidAppearanceSystem>().LoadProfile(doll, stored);
            var appearance = entityManager.GetComponent<HumanoidAppearanceComponent>(doll);
            AssertAxes(appearance.Height, appearance.Width, height, width);
            entityManager.DeleteEntity(doll);
        });
        await server.WaitPost(() => serverEntities.System<SharedMapSystem>().DeleteMap(map.MapId));
        await pair.CleanReturnAsync();
    }

    private static void AssertAxes(float actualHeight, float actualWidth, float height, float width)
    {
        Assert.Multiple(() =>
        {
            Assert.That(actualHeight, Is.EqualTo(height).Within(0.0001f));
            Assert.That(actualWidth, Is.EqualTo(width).Within(0.0001f));
        });
    }
}
