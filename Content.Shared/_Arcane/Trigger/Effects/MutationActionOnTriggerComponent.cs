// SPDX-License-Identifier: AGPL-3.0-or-later

using Robust.Shared.GameStates;
using Content.Shared.Trigger.Components.Effects;

namespace Content.Shared._Arcane.Trigger.Effects;

/// <summary>
/// Mutation component to perform a <c>ActionMutationComponent</c> instant action when this mutation entity gets triggered.
/// </summary>
[RegisterComponent, NetworkedComponent, Access(typeof(MutationActionOnTriggerSystem))]
[AutoGenerateComponentState]
public sealed partial class MutationActionOnTriggerComponent : BaseXOnTriggerComponent;
