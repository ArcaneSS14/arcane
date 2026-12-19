// SPDX-License-Identifier: MIT

using Robust.Shared.GameStates;

namespace Content.Shared.Teleportation.Components;

/// <summary>
///     Attached to an entity after portal transit to mark that they should not immediately be portaled back
///     at the end destination.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class PortalTimeoutComponent : Component
{
    /// <summary>
    ///     The portal that was entered. Null if coming from a hand teleporter, etc.
    /// </summary>
    [ViewVariables, DataField, AutoNetworkedField]
    public EntityUid? EnteredPortal;

    // Arcane-Edit-Start
    /// <summary>
    /// Portal whose closure releases the timeout if the traveler has not left it yet.
    /// </summary>
    [DataField]
    public EntityUid? ExitPortal;
    // Arcane-Edit-End
}