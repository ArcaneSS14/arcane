// SPDX-License-Identifier: AGPL-3.0-or-later

using Robust.Shared.Audio;
using Robust.Shared.Prototypes;

namespace Content.Server._Arcane.GuardShepherd;

[RegisterComponent, Access(typeof(GuardShepherdWhistleSystem))]
public sealed partial class GuardShepherdWhistleComponent : Component
{
    [DataField(required: true)]
    public ComponentRegistry RoleComponents = new();

    [DataField(required: true)]
    public SoundSpecifier Sound = default!;

    [DataField(required: true)]
    public LocId Popup;
}
