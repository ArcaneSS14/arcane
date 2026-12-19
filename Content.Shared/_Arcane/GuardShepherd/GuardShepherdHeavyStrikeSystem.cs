// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared.Weapons.Melee;
using Content.Shared.Weapons.Melee.Events;
using Robust.Shared.Audio.Systems;

namespace Content.Shared._Arcane.GuardShepherd;

[RegisterComponent]
public sealed partial class GuardShepherdHeavyStrikeComponent : Component;

public sealed class GuardShepherdHeavyStrikeSystem : EntitySystem
{
    [Dependency] private readonly SharedAudioSystem _audio = default!;

    public override void Initialize()
    {
        SubscribeLocalEvent<GuardShepherdHeavyStrikeComponent, MeleeHitEvent>(OnMeleeHit);
    }

    private void OnMeleeHit(Entity<GuardShepherdHeavyStrikeComponent> ent, ref MeleeHitEvent args)
    {
        if (args.Direction == null || args.HitEntities.Count == 0)
            return;

        // Handling the strike skips the stock hit sound along with physical damage.
        args.Handled = true;

        if (TryComp<MeleeWeaponComponent>(ent, out var melee) && melee.HitSound is { } sound)
        {
            var coordinates = Transform(args.HitEntities[0]).Coordinates;
            _audio.PlayPredicted(sound, coordinates, args.User, sound.Params.WithVariation(MeleeSoundSystem.DamagePitchVariation));
        }
    }
}
