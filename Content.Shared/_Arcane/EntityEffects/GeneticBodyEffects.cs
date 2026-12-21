// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared.Body.Components;
using Content.Shared.Body.Part;
using Content.Shared.Body.Systems;
using Content.Shared.EntityEffects;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;

namespace Content.Shared._Arcane.EntityEffects;

public sealed partial class GeneticAutotomy : EntityEffectBase<GeneticAutotomy>
{
    [DataField(required: true)]
    public EntityEffect FailEffect = default!;

    public override string? EntityEffectGuidebookText(IPrototypeManager prototype, IEntitySystemManager entSys) => null;
}

public sealed partial class GeneticAutotomySystem : EntityEffectSystem<BodyComponent, GeneticAutotomy>
{
    [Dependency] private readonly SharedBodySystem _body = default!;
    [Dependency] private readonly SharedEntityEffectsSystem _effects = default!;
    [Dependency] private readonly IRobustRandom _random = default!;
    [Dependency] private readonly Robust.Shared.Network.INetManager _net = default!;

    protected override void Effect(Entity<BodyComponent> ent, ref EntityEffectEvent<GeneticAutotomy> args)
    {
        if (_net.IsClient)
            return;

        var limbs = new List<EntityUid>();
        foreach (var (uid, part) in _body.GetBodyChildren(ent))
        {
            if (part.PartType is BodyPartType.Hand or BodyPartType.Arm or BodyPartType.Leg or BodyPartType.Foot)
                limbs.Add(uid);
        }

        if (limbs.Count == 0 || !_body.TryDetachPart(_random.Pick(limbs)))
            _effects.TryApplyEffect(ent, args.Effect.FailEffect, args.Scale, args.User);
    }
}

public sealed partial class GeneticGib : EntityEffectBase<GeneticGib>
{
    public override string? EntityEffectGuidebookText(IPrototypeManager prototype, IEntitySystemManager entSys) => null;
}

public sealed partial class GeneticGibSystem : EntityEffectSystem<BodyComponent, GeneticGib>
{
    [Dependency] private readonly SharedBodySystem _body = default!;

    protected override void Effect(Entity<BodyComponent> ent, ref EntityEffectEvent<GeneticGib> args)
    {
        _body.GibBody(ent, gibOrgans: true);
    }
}
