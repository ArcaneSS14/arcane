// SPDX-License-Identifier: AGPL-3.0-or-later

using Robust.Shared.GameStates;

namespace Content.Shared._Arcane.GuardShepherd;

/// <summary>
/// Stores the selected pose independently of the shepherd's movement and position.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
[Access(typeof(GuardShepherdSittingSystem))]
public sealed partial class GuardShepherdSittingComponent : Component
{
    [DataField, AutoNetworkedField]
    public bool Sitting;
}
