// SPDX-License-Identifier: AGPL-3.0-or-later

using Robust.Shared.Utility;
using Content.Server.Radiation.Systems;
using Content.Shared.Mobs;
using Content.Shared._Arcane.Genetics.Abilities;

namespace Content.Server._Arcane.Genetics.Abilities;
public sealed partial class RadiationMutationSystem : EntitySystem
{
    [Dependency] private RadiationSystem _radiation = default!;

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<RadiationMutationComponent, MobStateChangedEvent>(OnStateChanged);
    }

    private void OnStateChanged(Entity<RadiationMutationComponent> ent, ref MobStateChangedEvent args)
    {
        _radiation.SetSourceEnabled(ent.Owner, args.NewMobState != MobState.Dead);
    }
}
