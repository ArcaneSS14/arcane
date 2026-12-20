// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Server.Polymorph.Systems;
using Content.Shared._Arcane.EntityEffects;
using Content.Shared.EntityEffects;

namespace Content.Server._Arcane.Genetics.Abilities;

public sealed partial class RevertGeneticPolymorphSystem : EntityEffectSystem<TransformComponent, RevertPolymorph>
{
    [Dependency] private readonly PolymorphSystem _polymorph = default!;

    protected override void Effect(Entity<TransformComponent> ent, ref EntityEffectEvent<RevertPolymorph> args)
    {
        _polymorph.Revert(ent.Owner);
    }
}
