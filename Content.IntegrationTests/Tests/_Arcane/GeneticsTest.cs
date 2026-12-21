// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Collections.Generic;
using Content.Shared.Body.Part;
using Content.Shared.Body.Systems;
using Content.Server.Medical;
using Content.Server.Power.Components;
using Content.Server.Polymorph.Systems;
using Content.Shared.Polymorph;
using Content.Shared._Arcane.Genetics.Console;
using Content.Shared._Arcane.Genetics.Mutations;
using Content.Shared.DeviceLinking;
using Robust.Shared.GameObjects;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._Arcane;

[TestFixture]
public sealed class GeneticsTest
{
    private static readonly EntProtoId<MutationComponent> Dwarfism = "MutationDwarfism";

    [Test]
    public async Task AddAndRemoveMutations()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        var mutations = server.System<MutationSystem>();
        var prototypes = server.ResolveDependency<IPrototypeManager>();
        var polymorph = server.EntMan.ComponentFactory.CompName<Content.Shared._Arcane.Genetics.Abilities.PolymorphMutationComponent>();

        await server.WaitAssertion(() =>
        {
            Assert.That(mutations.AllMutations, Is.Not.Empty);
            foreach (var id in mutations.AllMutations.Keys)
            {
                if (prototypes.Index(id).HasComp(polymorph))
                    continue;

                var subject = server.EntMan.SpawnAtPosition("MobHuman", map.GridCoords);
                Assert.That(mutations.AddMutation(subject, id), Is.True, id.ToString());
                Assert.That(mutations.HasMutation(subject, id), Is.True, id.ToString());
                Assert.That(mutations.RemoveMutation(subject, id), Is.True, id.ToString());
                Assert.That(mutations.HasMutation(subject, id), Is.False, id.ToString());
                server.EntMan.DeleteEntity(subject);
            }
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task HeadlessMutationRestoresOriginalHead()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        var mutations = server.System<MutationSystem>();
        var body = server.System<SharedBodySystem>();
        EntProtoId<MutationComponent> headless = "MutationHeadless";

        await server.WaitAssertion(() =>
        {
            var human = server.EntMan.SpawnAtPosition("MobHuman", map.GridCoords);
            Assert.That(mutations.AddMutation(human, headless), Is.True);
            Assert.That(body.GetBodyPartCount(human, BodyPartType.Head), Is.Zero);
            Assert.That(mutations.RemoveMutation(human, headless), Is.True);
            Assert.That(body.GetBodyPartCount(human, BodyPartType.Head), Is.EqualTo(1));
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ScannedGenomeSurvivesPolymorph()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        var mutations = server.System<MutationSystem>();
        var genomes = server.System<ScannedGenomeSystem>();
        var polymorph = server.System<PolymorphSystem>();
        ProtoId<PolymorphPrototype> monkeyForm = "MutationMonkey";

        List<string> Sequences(EntityUid uid)
        {
            var ids = new List<string>();
            for (uint i = 0; genomes.GetSequence(uid, i) is { } sequence; i++)
                ids.Add(sequence.Mutation);
            return ids;
        }

        await server.WaitAssertion(() =>
        {
            var human = server.EntMan.SpawnAtPosition("MobHuman", map.GridCoords);
            genomes.ScanGenome(human);
            Assert.That(mutations.AddMutation(human, Dwarfism), Is.True);
            var original = Sequences(human);
            Assert.That(original, Does.Contain(Dwarfism.ToString()));

            var monkey = polymorph.PolymorphEntity(human, monkeyForm);
            Assert.That(monkey, Is.Not.Null);
            Assert.That(mutations.HasMutation(monkey.Value, Dwarfism), Is.True);
            Assert.That(mutations.HasMutation(human, Dwarfism), Is.False);
            Assert.That(Sequences(monkey.Value), Is.EquivalentTo(original));
            Assert.That(polymorph.Revert(monkey.Value), Is.EqualTo(human));
            Assert.That(mutations.HasMutation(human, Dwarfism), Is.True);
            Assert.That(Sequences(human), Is.EquivalentTo(original));
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ConsoleScansPatientInsideMedicalScanner()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        var entities = server.EntMan;
        var genetics = server.System<GeneticsConsoleSystem>();
        var genomes = server.System<ScannedGenomeSystem>();
        EntityUid subject = default;
        var scanTicks = 0;

        await server.WaitAssertion(() =>
        {
            var console = entities.SpawnAtPosition("ComputerGeneticsConsole", map.GridCoords);
            entities.RemoveComponent<ApcPowerReceiverComponent>(console);
            var scanner = entities.SpawnAtPosition("MedicalScanner", map.GridCoords);
            var user = entities.SpawnAtPosition("MobHuman", map.GridCoords);
            subject = entities.SpawnAtPosition("MobHuman", map.GridCoords);
            server.System<SharedDeviceLinkSystem>().ToggleLink(null, console, scanner, "MedicalScannerSender", "MedicalScannerReceiver");
            server.System<MedicalScannerSystem>().InsertBody(scanner, subject, null);
            Assert.That(genetics.CanScan(console, subject), Is.True);

            var component = entities.GetComponent<GeneticsScannerComponent>(console);
            scanTicks = (int) (component.ScanDelay.TotalSeconds * server.ResolveDependency<IGameTiming>().TickRate) + 2;
            entities.EventBus.RaiseLocalEvent(console, new GeneticsConsoleScanMessage
            {
                Actor = user,
                UiKey = GeneticsConsoleUiKey.Key,
            });
            Assert.That(component.Busy, Is.True);
        });

        await server.WaitRunTicks(scanTicks);
        await server.WaitAssertion(() => Assert.That(genomes.IsScanned(subject), Is.True));
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ScannerAndMutationLifecycle()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        var links = server.System<SharedDeviceLinkSystem>();
        var medical = server.System<MedicalScannerSystem>();
        var genetics = server.System<GeneticsConsoleSystem>();
        var mutations = server.System<MutationSystem>();

        await server.WaitAssertion(() =>
        {
            var console = server.EntMan.SpawnAtPosition("ComputerGeneticsConsole", map.GridCoords);
            var scanner = server.EntMan.SpawnAtPosition("MedicalScanner", map.GridCoords);
            var subject = server.EntMan.SpawnAtPosition("MobHuman", map.GridCoords);
            medical.InsertBody(scanner, subject, null);
            links.ToggleLink(null, console, scanner, "MedicalScannerSender", "MedicalScannerReceiver");
            Assert.That(genetics.GetScannedMob(console), Is.EqualTo(subject));

            Assert.That(mutations.AddMutation(subject, Dwarfism), Is.True);
            Assert.That(mutations.HasMutation(subject, Dwarfism), Is.True);
            Assert.That(mutations.RemoveMutation(subject, Dwarfism), Is.True);
            Assert.That(mutations.HasMutation(subject, Dwarfism), Is.False);

            medical.EjectBody(scanner, null);
            Assert.That(genetics.GetScannedMob(console), Is.Null);
            medical.InsertBody(scanner, subject, null);
            Assert.That(genetics.GetScannedMob(console), Is.EqualTo(subject));
            links.ToggleLink(null, console, scanner, "MedicalScannerSender", "MedicalScannerReceiver");
            Assert.That(genetics.GetScannedMob(console), Is.Null);
        });

        await pair.CleanReturnAsync();
    }
}
