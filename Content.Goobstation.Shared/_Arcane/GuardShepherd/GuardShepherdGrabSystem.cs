// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Goobstation.Common.Grab;
using Content.Goobstation.Common.Weapons;
using Content.Goobstation.Shared.GrabIntent;
using Content.Shared.Actions;
using Content.Shared.Interaction;
using Content.Shared.Mobs.Systems;
using Content.Shared.Movement.Pulling.Components;
using Content.Shared.Movement.Pulling.Systems;
using Content.Shared.Popups;
using Content.Shared.Weapons.Melee;
using Robust.Shared.Player;

namespace Content.Goobstation.Shared._Arcane.GuardShepherd;

public sealed partial class GuardShepherdGrabSystem : EntitySystem
{
    [Dependency] private SharedActionsSystem _actions = default!;
    [Dependency] private GrabIntentSystem _grab = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private MobStateSystem _mobState = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private PullingSystem _pulling = default!;

    public override void Initialize()
    {
        SubscribeLocalEvent<GuardShepherdGrabComponent, ArmGuardShepherdGrabEvent>(OnArmGrab);
        SubscribeLocalEvent<GuardShepherdGrabComponent, LightAttackSpecialInteractionEvent>(OnLightAttack);
        SubscribeLocalEvent<GuardShepherdGrabComponent, PlayerDetachedEvent>(OnPlayerDetached);
    }

    private void OnArmGrab(Entity<GuardShepherdGrabComponent> ent, ref ArmGuardShepherdGrabEvent args)
    {
        if (args.Handled || ent.Comp.ArmedAction != null || !_mobState.IsAlive(ent))
            return;

        ent.Comp.ArmedAction = args.Action.Owner;
        Dirty(ent);
        _actions.SetToggled((args.Action.Owner, args.Action.Comp), true);
        _popup.PopupPredicted(Loc.GetString("guard-shepherd-grab-ready"), ent.Owner, ent.Owner);
        args.Handled = true;
    }

    private void OnLightAttack(Entity<GuardShepherdGrabComponent> ent, ref LightAttackSpecialInteractionEvent args)
    {
        if (args.Cancel || ent.Comp.ArmedAction == null || args.User != ent.Owner || args.Target is not { } target)
            return;

        ClearArmedGrab(ent);

        if (!TryComp<MeleeWeaponComponent>(ent, out var melee))
            return;

        var nextAttack = melee.NextAttack;
        if (TryHardGrab(ent, target, args.Range))
        {
            args.Cancel = true;
            return;
        }

        // Grab can advance the attack timer before it is rejected. Let this click bite instead.
        if (melee.NextAttack != nextAttack)
        {
            melee.NextAttack = nextAttack;
            DirtyField(ent, melee, nameof(MeleeWeaponComponent.NextAttack));
        }
    }

    private bool TryHardGrab(EntityUid shepherd, EntityUid target, float range)
    {
        if (!TryComp<PullerComponent>(shepherd, out var puller)
            || (puller.Pulling is { } heldTarget && heldTarget != target)
            || !TryComp<PullableComponent>(target, out var pullable)
            || (pullable.Puller is { } currentPuller && currentPuller != shepherd)
            || !TryComp<GrabbableComponent>(target, out var grabbable)
            || (pullable.Puller == shepherd && grabbable.GrabStage >= GrabStage.Hard)
            || _pulling.IsPulled(shepherd)
            || !_grab.CanGrab(shepherd, target)
            || !_interaction.InRangeUnobstructed(shepherd, target, range, overlapCheck: false))
            return false;

        if (puller.Pulling == target)
        {
            return _pulling.CanPull(shepherd, target, puller)
                && _grab.TryGrab(target, shepherd, grabStageOverride: GrabStage.Hard)
                && grabbable.GrabStage == GrabStage.Hard;
        }

        if (!_pulling.TryStartPull(shepherd, target, puller, pullable, grabStageOverride: GrabStage.Hard, force: true))
            return false;

        if (grabbable.GrabStage == GrabStage.Hard)
            return true;

        // A pull can start even when the target rejects the grab itself.
        _pulling.TryStopPull(target, pullable, shepherd, ignoreGrab: true);
        return false;
    }

    private void OnPlayerDetached(Entity<GuardShepherdGrabComponent> ent, ref PlayerDetachedEvent args)
    {
        ClearArmedGrab(ent);
    }

    private void ClearArmedGrab(Entity<GuardShepherdGrabComponent> ent)
    {
        if (ent.Comp.ArmedAction is not { } action)
            return;

        ent.Comp.ArmedAction = null;
        Dirty(ent);
        _actions.SetToggled(action, false);
    }
}

public sealed partial class ArmGuardShepherdGrabEvent : InstantActionEvent;
