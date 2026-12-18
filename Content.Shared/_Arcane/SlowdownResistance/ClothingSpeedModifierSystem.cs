using Content.Shared.Clothing;
using Content.Shared.Inventory;
using Content.Shared.Movement.Systems;

namespace Content.Shared.Arcane.SlowdownResistance;

public sealed class ClothingSlowdownResistanceSystem : EntitySystem
{
    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<ClothingSpeedModifierComponent, InventoryRelayedEvent<RefreshMovementSpeedModifiersEvent>>(
            OnRefreshMoveSpeed,
            after: new[] { typeof(ClothingSpeedModifierSystem) });
    }

    private void OnRefreshMoveSpeed(
        EntityUid uid,
        ClothingSpeedModifierComponent comp,
        InventoryRelayedEvent<RefreshMovementSpeedModifiersEvent> args)
    {
        if (comp.WalkModifier >= 1f && comp.SprintModifier >= 1f)
            return;

        var ev = new BeforeMovespeedModifierAppliedEvent(comp.WalkModifier, comp.SprintModifier);
        RaiseLocalEvent(args.Owner, ref ev);

        var walk = comp.WalkModifier > 0f ? ev.WalkModifier / comp.WalkModifier : 1f;
        var sprint = comp.SprintModifier > 0f ? ev.SprintModifier / comp.SprintModifier : 1f;

        args.Args.ModifySpeed(walk, sprint);
    }
}
