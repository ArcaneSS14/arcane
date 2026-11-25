// Arcane-Start
using System.Linq;
using Content.Shared.Humanoid;
using Content.Shared.Humanoid.Markings;
using Content.Shared.Preferences;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Content.Client.Humanoid;
using Content.Shared.Humanoid.Prototypes;
using Robust.Shared.Prototypes;
using Robust.Client.GameObjects;

namespace Content.IntegrationTests.Tests._Arcane.Humanoid;

[TestFixture]
public sealed class SharedHairCompatibilityTest
{
    [Test]
    public async Task ScalarHairOverridesStaleFlatProjectionOnTheEntity()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true });
        Assert.That(pair.Client.User, Is.Not.Null, "The client doll requires an initialized lobby client.");
        await pair.RunTicksSync(5);
        await pair.Client.WaitAssertion(() =>
        {
            var clientEntities = pair.Client.ResolveDependency<IEntityManager>();
            var species = pair.Client.ResolveDependency<IPrototypeManager>().Index<SpeciesPrototype>("Human");
            var doll = clientEntities.SpawnEntity(species.DollPrototype, MapCoordinates.Nullspace);
            Assert.Multiple(() =>
            {
                Assert.That(clientEntities.HasComponent<TransformComponent>(doll), Is.True);
                Assert.That(clientEntities.HasComponent<HumanoidAppearanceComponent>(doll), Is.True);
                Assert.That(clientEntities.HasComponent<SpriteComponent>(doll), Is.True);
            });
            clientEntities.DeleteEntity(doll);
        });
        TestContext.Progress.WriteLine("OLD_CLIENT_DOLL_SETUP_SMOKE_OK");
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        var entities = server.ResolveDependency<IEntityManager>();
        var appearanceSystem = entities.System<SharedHumanoidAppearanceSystem>();
        EntityUid human = default;
        HumanoidCharacterProfile profile = null!;

        await server.WaitAssertion(() =>
        {
            human = entities.SpawnEntity("MobHuman", map.GridCoords);
            profile = HumanoidCharacterProfile.DefaultWithSpecies("Human");
            var appearance = profile.Appearance
                .WithHairStyleName("HumanHairAfro2").WithHairColor(Color.FromHex("#123456"))
                .WithFacialHairStyleName("HumanFacialHairFullbeard").WithFacialHairColor(Color.FromHex("#ABCDEF"))
                .WithMarkings([
                    new Marking("HumanHairAfro", [Color.FromHex("#112233")]),
                    new Marking("HumanFacialHairAbe", [Color.FromHex("#AABBCC")]),
                    new Marking("TattooHiveChest", [Color.FromHex("#334455")]),
                    new Marking("FixtureUnknownMarking", [Color.FromHex("#556677")]),
                ]);
            profile = profile.WithCharacterAppearance(appearance);
            appearanceSystem.LoadProfile(human, profile);

            var loaded = entities.GetComponent<HumanoidAppearanceComponent>(human).MarkingSet.Markings;
            Assert.Multiple(() =>
            {
                Assert.That(loaded[MarkingCategories.Hair].Single().MarkingId, Is.EqualTo("HumanHairAfro2"));
                Assert.That(loaded[MarkingCategories.Hair].Single().MarkingColors[0], Is.EqualTo(Color.FromHex("#123456")));
                Assert.That(loaded[MarkingCategories.FacialHair].Single().MarkingId, Is.EqualTo("HumanFacialHairFullbeard"));
                Assert.That(loaded[MarkingCategories.FacialHair].Single().MarkingColors[0], Is.EqualTo(Color.FromHex("#ABCDEF")));
                Assert.That(loaded.Values.SelectMany(markings => markings).Any(marking => marking.MarkingId == "TattooHiveChest"), Is.True);
                Assert.That(profile.Appearance.Markings.Any(marking => marking.MarkingId == "FixtureUnknownMarking"), Is.True,
                    "A consumer must not rewrite the raw persisted collection.");
            });
        });
        await pair.RunTicksSync(5);
        var clientHair = string.Empty;
        var clientFacialHair = string.Empty;
        Color clientHairColor = default;
        Color clientFacialHairColor = default;
        await pair.Client.WaitPost(() =>
        {
            var clientEntities = pair.Client.ResolveDependency<IEntityManager>();
            var species = pair.Client.ResolveDependency<IPrototypeManager>().Index<SpeciesPrototype>(profile.Species);
            var doll = clientEntities.SpawnEntity(species.DollPrototype, MapCoordinates.Nullspace);
            clientEntities.System<HumanoidAppearanceSystem>().LoadProfile(doll, profile);
            var loaded = clientEntities.GetComponent<HumanoidAppearanceComponent>(doll).MarkingSet.Markings;
            clientHair = loaded[MarkingCategories.Hair].Single().MarkingId;
            clientHairColor = loaded[MarkingCategories.Hair].Single().MarkingColors[0];
            clientFacialHair = loaded[MarkingCategories.FacialHair].Single().MarkingId;
            clientFacialHairColor = loaded[MarkingCategories.FacialHair].Single().MarkingColors[0];
            clientEntities.DeleteEntity(doll);
        });
        await server.WaitPost(() => entities.System<SharedMapSystem>().DeleteMap(map.MapId));
        await pair.CleanReturnAsync();
        Assert.Multiple(() =>
        {
            Assert.That(clientHair, Is.EqualTo("HumanHairAfro2"));
            Assert.That(clientHairColor, Is.EqualTo(Color.FromHex("#123456")));
            Assert.That(clientFacialHair, Is.EqualTo("HumanFacialHairFullbeard"));
            Assert.That(clientFacialHairColor, Is.EqualTo(Color.FromHex("#ABCDEF")));
            Assert.That(profile.Appearance.Markings.Any(marking => marking.MarkingId == "FixtureUnknownMarking"), Is.True);
        });
    }
}
// Arcane-End
