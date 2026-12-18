// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared.Clothing;
using Content.Shared.Examine;
using Content.Shared.Inventory;
using Content.Shared.Movement.Components;

namespace Content.Shared.Arcane.SlowdownResistance;

public sealed class SlowdownResistanceSystem : EntitySystem
{
    public override void Initialize()
    {
        base.Initialize();

        Subs.SubscribeWithRelay<SlowdownResistanceComponent, BeforeMovespeedModifierAppliedEvent>(
            OnBeforeModifierApplied,
            held: false);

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

    private void OnBeforeModifierApplied(Entity<SlowdownResistanceComponent> ent, ref BeforeMovespeedModifierAppliedEvent args)
    {
        if (!ent.Comp.Global && ent.Owner != args.Source)
            return;

        var reduction = ent.Comp.Global
            ? ent.Comp.Reduction
            : TryComp(ent, out ClothingSpeedModifierComponent? mod)
                ? MathF.Min(ent.Comp.Reduction, MathF.Max(1f - mod.SprintModifier, 1f - mod.WalkModifier))
                : 0f;

        args.WalkModifier = ModifySlowdown(args.WalkModifier, reduction);
        args.SprintModifier = ModifySlowdown(args.SprintModifier, reduction);

        // Arcane-Start
        if (args.FlightWalkPenalty is { } walkPenalty)
            args.FlightWalkPenalty = ModifySlowdown(walkPenalty, reduction);
        if (args.FlightSprintPenalty is { } sprintPenalty)
            args.FlightSprintPenalty = ModifySlowdown(sprintPenalty, reduction);
        // Arcane-End
    }

    private float ModifySlowdown(float movementModifier, float reduction)
    {
        return MathF.Min(MathF.Max(1f, movementModifier), movementModifier + reduction);
    }
}
