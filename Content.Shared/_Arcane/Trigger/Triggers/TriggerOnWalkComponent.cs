// SPDX-License-Identifier: AGPL-3.0-or-later

using Robust.Shared.GameStates;
using Robust.Shared.Utility;
using Content.Shared.Trigger.Components.Triggers;

namespace Content.Shared._Arcane.Trigger.Triggers;

/// <summary>
/// Triggers every time this entity walks enough to make a footstep sound.
/// Does nothing if you can't make footstep sounds e.g. with ninja shoes.
/// </summary>
[RegisterComponent, NetworkedComponent]
[AutoGenerateComponentState]
public sealed partial class TriggerOnWalkComponent : BaseTriggerOnXComponent;
