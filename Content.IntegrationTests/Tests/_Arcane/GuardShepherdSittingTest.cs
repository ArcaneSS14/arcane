// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq;
using System.Numerics;
using Content.Shared._Arcane.GuardShepherd;
using Content.Shared.ActionBlocker;
using Content.Shared.Actions;
using Content.Shared.Movement.Pulling.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._Arcane;

public sealed class GuardShepherdSittingTest
{
    private static readonly EntProtoId Shepherd = "MobArcaneGuardShepherd";
    private static readonly EntProtoId SitAction = "ActionGuardShepherdSit";
    private static readonly EntProtoId Human = "MobHuman";

    [Test]
    public async Task SitAndStandWhileBeingPulled()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entities = server.EntMan;
        var actions = server.System<SharedActionsSystem>();
        var actionBlocker = server.System<ActionBlockerSystem>();
        var appearance = server.System<SharedAppearanceSystem>();
        var pulling = server.System<PullingSystem>();
        var transforms = server.System<SharedTransformSystem>();
        var map = await pair.CreateTestMap();

        await server.WaitAssertion(() =>
        {
            var dog = entities.SpawnAtPosition(Shepherd.Id, map.GridCoords);
            var puller = entities.SpawnAtPosition(Human.Id, map.GridCoords);
            var action = actions.GetActions(dog).Single(action =>
                entities.GetComponent<MetaDataComponent>(action).EntityPrototype?.ID == SitAction.Id);
            var request = new RequestPerformActionEvent(entities.GetNetEntity(action));

            Assert.That(actionBlocker.CanMove(dog), Is.True);
            Assert.That(pulling.TryStartPull(puller, dog), Is.True);
            Assert.That(actions.TryPerformAction(dog, request), Is.True);
            Assert.That(actionBlocker.CanMove(dog), Is.False);
            Assert.That(appearance.TryGetData<bool>(dog, GuardShepherdSittingVisuals.Sitting, out var sitting) && sitting, Is.True);

            var transform = entities.GetComponent<TransformComponent>(dog);
            var movedPosition = transform.LocalPosition + new Vector2(0.25f, 0f);
            transforms.SetLocalPosition(dog, movedPosition, transform);
            Assert.That(transform.LocalPosition, Is.EqualTo(movedPosition));
            Assert.That(pulling.IsPulled(dog), Is.True);
            Assert.That(actionBlocker.CanMove(dog), Is.False);
            Assert.That(appearance.TryGetData<bool>(dog, GuardShepherdSittingVisuals.Sitting, out sitting) && sitting, Is.True);

            Assert.That(actions.TryPerformAction(dog, request), Is.True);
            Assert.That(actionBlocker.CanMove(dog), Is.True);
            Assert.That(pulling.IsPulled(dog), Is.True);
            Assert.That(appearance.TryGetData<bool>(dog, GuardShepherdSittingVisuals.Sitting, out sitting) && !sitting, Is.True);

            entities.DeleteEntity(map.MapUid);
        });

        await pair.CleanReturnAsync();
    }
}
