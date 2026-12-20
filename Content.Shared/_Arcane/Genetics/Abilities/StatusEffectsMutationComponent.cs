// SPDX-License-Identifier: AGPL-3.0-or-later

using Robust.Shared.GameStates;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Shared._Arcane.Genetics.Abilities;

/// <summary>
/// Adds permanetn status effects while this mutation is active.
/// </summary>
[RegisterComponent, NetworkedComponent, Access(typeof(StatusEffectsMutationSystem))]
public sealed partial class StatusEffectsMutationComponent : Component
{
    [DataField(required: true)]
    public List<EntProtoId> StatusEffects = default!;
}
