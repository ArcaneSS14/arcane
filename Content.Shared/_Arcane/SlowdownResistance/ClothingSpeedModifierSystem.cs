using Content.Goobstation.Common.Movement;
using Content.Shared.Clothing;
using Content.Shared.Inventory;
using Content.Shared.Item.ItemToggle;
using Content.Shared.Movement.Systems;
using Content.Shared.Standing;

namespace Content.Shared.Arcane.SlowdownResistance;

public sealed class ClothingSlowdownResistanceSystem : EntitySystem
{
    [Dependency] private readonly ItemToggleSystem _toggle = default!;
    [Dependency] private readonly StandingStateSystem _standing = default!;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<ClothingSpeedModifierComponent, InventoryRelayedEvent<RefreshMovementSpeedModifiersEvent>>(OnRefreshMoveSpeed, after: new[] { typeof(ClothingSpeedModifierSystem) });
    }

    private void OnRefreshMoveSpeed(EntityUid uid, ClothingSpeedModifierComponent comp, InventoryRelayedEvent<RefreshMovementSpeedModifiersEvent> args)
    {
        if (comp.RequireActivated && !_toggle.IsActivated(uid)) return;
        if (comp.Standing != null && !_standing.IsMatchingState(args.Owner, comp.Standing.Value)) return;
        if (HasComp<SpeedModifierImmunityComponent>(uid) || (comp.WalkModifier >= 1f && comp.SprintModifier >= 1f)) return;

        var ev = new BeforeMovespeedModifierAppliedEvent(uid, comp.WalkModifier, comp.SprintModifier);
        RaiseLocalEvent(args.Owner, ref ev);
        args.Args.ModifySpeed(comp.WalkModifier > 0f ? ev.WalkModifier / comp.WalkModifier : 1f, comp.SprintModifier > 0f ? ev.SprintModifier / comp.SprintModifier : 1f);
    }
}
