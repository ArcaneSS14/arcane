// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Client.DamageState;
using Content.Shared._Arcane.GuardShepherd;
using Content.Shared.Mobs;
using Robust.Client.GameObjects;

namespace Content.Client._Arcane.GuardShepherd;

public sealed class GuardShepherdSittingVisualizerSystem : EntitySystem
{
    [Dependency] private readonly AppearanceSystem _appearance = default!;
    [Dependency] private readonly SpriteSystem _sprite = default!;

    public override void Initialize()
    {
        SubscribeLocalEvent<GuardShepherdSittingComponent, AppearanceChangeEvent>(
            OnAppearanceChange, after: [typeof(DamageStateVisualizerSystem)]);
    }

    private void OnAppearanceChange(EntityUid uid, GuardShepherdSittingComponent component, ref AppearanceChangeEvent args)
    {
        if (args.Sprite is not { } sprite)
            return;

        if (_appearance.TryGetData<MobState>(uid, MobStateVisuals.State, out var state, args.Component) &&
            state != MobState.Alive)
            return;

        var isSitting = _appearance.TryGetData<bool>(uid, GuardShepherdSittingVisuals.Sitting, out var sitting, args.Component)
            && sitting;
        _sprite.LayerSetRsiState((uid, sprite), DamageStateVisualLayers.Base, isSitting ? "sit" : "stand");
    }
}
