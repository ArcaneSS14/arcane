// Arcane-Start
using System.Linq;
using Content.Shared.Humanoid;
using Content.Shared.Humanoid.Markings;
using Content.Shared.Preferences;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests._Arcane.Humanoid;

[TestFixture]
public sealed class SharedHairCompatibilityTest
{
    [Test]
    public async Task ScalarHairOverridesStaleFlatProjectionOnTheEntity()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings());
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        var entities = server.ResolveDependency<IEntityManager>();
        var appearanceSystem = entities.System<SharedHumanoidAppearanceSystem>();
        EntityUid human = default;

        await server.WaitAssertion(() =>
        {
            human = entities.SpawnEntity("MobHuman", map.GridCoords);
            var profile = HumanoidCharacterProfile.DefaultWithSpecies("Human");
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
        await server.WaitPost(() => entities.System<SharedMapSystem>().DeleteMap(map.MapId));
        await pair.CleanReturnAsync();
    }
}
// Arcane-End
