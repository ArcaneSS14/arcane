// SPDX-License-Identifier: AGPL-3.0-or-later

using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Shared._Arcane.Genetics.Mutations;

/// <summary>
/// Adds or removes components from the target mob when mutated and reverts it when removed.
/// </summary>
[RegisterComponent, Access(typeof(ComponentMutationSystem))]
public sealed partial class ComponentMutationComponent : Component
{
    /// <summary>
    /// Components added to the mutated entity when active.
    /// </summary>
    [DataField]
    public ComponentRegistry? Added;

    /// <summary>
    /// Components removed from the mutated entity when active.
    /// WARNING: These do not have their data re-added, only the default component!
    /// </summary>
    [DataField]
    public ComponentRegistry? Removed;

    // Only undo changes made to this particular body. Species can already have
    // the same ability, and a mutation can move between bodies on polymorph.
    public ComponentRegistry Granted = new();
    public ComponentRegistry Suppressed = new();
}
