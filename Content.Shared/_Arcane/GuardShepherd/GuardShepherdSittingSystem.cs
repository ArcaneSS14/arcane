// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared.ActionBlocker;
using Content.Shared.Actions;
using Content.Shared.Mobs.Systems;
using Content.Shared.Movement.Events;
using Robust.Shared.Serialization;

namespace Content.Shared._Arcane.GuardShepherd;

public sealed class GuardShepherdSittingSystem : EntitySystem
{
    [Dependency] private readonly ActionBlockerSystem _actionBlocker = default!;
    [Dependency] private readonly SharedActionsSystem _actions = default!;
    [Dependency] private readonly SharedAppearanceSystem _appearance = default!;
    [Dependency] private readonly MobStateSystem _mobState = default!;

    public override void Initialize()
    {
        SubscribeLocalEvent<GuardShepherdSittingComponent, ToggleGuardShepherdSittingEvent>(OnToggleSitting);
        SubscribeLocalEvent<GuardShepherdSittingComponent, UpdateCanMoveEvent>(OnUpdateCanMove);
    }

    private void OnToggleSitting(Entity<GuardShepherdSittingComponent> ent, ref ToggleGuardShepherdSittingEvent args)
    {
        if (args.Handled || !_mobState.IsAlive(ent))
            return;

        ent.Comp.Sitting = !ent.Comp.Sitting;
        Dirty(ent);

        _actionBlocker.UpdateCanMove(ent);
        _appearance.SetData(ent, GuardShepherdSittingVisuals.Sitting, ent.Comp.Sitting);
        _actions.SetToggled((args.Action.Owner, args.Action.Comp), ent.Comp.Sitting);
        args.Handled = true;
    }

    private void OnUpdateCanMove(Entity<GuardShepherdSittingComponent> ent, ref UpdateCanMoveEvent args)
    {
        if (ent.Comp.Sitting)
            args.Cancel();
    }
}

public sealed partial class ToggleGuardShepherdSittingEvent : InstantActionEvent;

[Serializable, NetSerializable]
public enum GuardShepherdSittingVisuals : byte
{
    Sitting,
}
