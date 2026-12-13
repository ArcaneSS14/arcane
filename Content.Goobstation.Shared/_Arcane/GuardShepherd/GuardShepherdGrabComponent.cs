// SPDX-License-Identifier: AGPL-3.0-or-later

using Robust.Shared.GameStates;

namespace Content.Goobstation.Shared._Arcane.GuardShepherd;

[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
[Access(typeof(GuardShepherdGrabSystem))]
public sealed partial class GuardShepherdGrabComponent : Component
{
    /// <summary>
    /// The action that armed the next grab, if one is pending.
    /// </summary>
    [AutoNetworkedField]
    public EntityUid? ArmedAction;
}
