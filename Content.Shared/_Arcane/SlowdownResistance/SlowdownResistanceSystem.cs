// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Goobstation.Common.Movement;
using Content.Shared.Clothing;
using Content.Shared.Examine;
using Content.Shared.Inventory;
using Content.Shared.Item.ItemToggle;
using Content.Shared.Movement.Components;
using Content.Shared.Movement.Systems;
using Content.Shared.Standing;

namespace Content.Shared.Arcane.SlowdownResistance;

public sealed class SlowdownResistanceSystem : EntitySystem
{
    [Dependency] private readonly InventorySystem _inventory = default!;
    [Dependency] private readonly ItemToggleSystem _toggle = default!;
    [Dependency] private readonly StandingStateSystem _standing = default!;

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<SlowdownResistanceComponent, RefreshMovementSpeedModifiersEvent>(
            OnRefreshUserSpeed,
            after: new[] { typeof(ClothingSpeedModifierSystem) });

        SubscribeLocalEvent<SlowdownResistanceComponent, InventoryRelayedEvent<RefreshMovementSpeedModifiersEvent>>(
            OnRefreshClothingSpeed,
            after: new[] { typeof(ClothingSpeedModifierSystem) });

        SubscribeLocalEvent<SlowdownResistanceComponent, ExaminedEvent>(OnExamine);
    }

    private void OnExamine(Entity<SlowdownResistanceComponent> ent, ref ExaminedEvent args)
    {
        if (HasComp<MovementSpeedModifierComponent>(ent))
            return;

        var reduction = MathF.Round(ent.Comp.Reduction * 100f);
        var loc = ent.Comp.Global
            ? "slowdown-resistance-component-examine-message-global"
            : "slowdown-resistance-component-examine-message-local";

        args.PushMarkup(Loc.GetString(loc, ("reduction", reduction)));
    }

    private void OnRefreshUserSpeed(Entity<SlowdownResistanceComponent> ent, ref RefreshMovementSpeedModifiersEvent args)
    {
        if (!ent.Comp.Global)
            return;

        var enumerator = _inventory.GetSlotEnumerator(ent.Owner, SlotFlags.WITHOUT_POCKET);
        while (enumerator.NextItem(out var item))
        {
            if (TryComp<ClothingSpeedModifierComponent>(item, out var mod))
                ApplyClothingReduction(item, mod, ent.Owner, ent.Comp.Reduction, args);
        }
    }

    private void OnRefreshClothingSpeed(Entity<SlowdownResistanceComponent> ent, ref InventoryRelayedEvent<RefreshMovementSpeedModifiersEvent> args)
    {
        if (ent.Comp.Global)
        {
            var enumerator = _inventory.GetSlotEnumerator(args.Owner, SlotFlags.WITHOUT_POCKET);
            while (enumerator.NextItem(out var item))
            {
                if (TryComp<ClothingSpeedModifierComponent>(item, out var mod))
                    ApplyClothingReduction(item, mod, args.Owner, ent.Comp.Reduction, args.Args);
            }

            return;
        }

        if (TryComp<ClothingSpeedModifierComponent>(ent.Owner, out var selfMod))
            ApplyClothingReduction(ent.Owner, selfMod, args.Owner, ent.Comp.Reduction, args.Args);
    }

    private void ApplyClothingReduction(
        EntityUid clothing,
        ClothingSpeedModifierComponent mod,
        EntityUid wearer,
        float reduction,
        RefreshMovementSpeedModifiersEvent args)
    {
        if (mod.RequireActivated && !_toggle.IsActivated(clothing))
            return;

        if (mod.Standing != null && !_standing.IsMatchingState(wearer, mod.Standing.Value))
            return;

        if (HasComp<SpeedModifierImmunityComponent>(clothing) || mod.WalkModifier >= 1f && mod.SprintModifier >= 1f)
            return;

        var newWalk = ModifySlowdown(mod.WalkModifier, reduction);
        var newSprint = ModifySlowdown(mod.SprintModifier, reduction);

        var walkScale = mod.WalkModifier > 0f ? newWalk / mod.WalkModifier : 1f;
        var sprintScale = mod.SprintModifier > 0f ? newSprint / mod.SprintModifier : 1f;

        args.ModifySpeed(walkScale, sprintScale);
    }

    private static float ModifySlowdown(float movementModifier, float reduction)
    {
        return MathF.Min(MathF.Max(1f, movementModifier), movementModifier + reduction);
    }
}
