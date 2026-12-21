// SPDX-License-Identifier: AGPL-3.0-or-later

using Robust.Shared.GameStates;
using Robust.Shared.Utility;
using Content.Shared.Speech.Components;

namespace Content.Shared._Arcane.Speech;

/// <summary>
/// Accent that makes you speak in pig latin.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class PigLatinAccentComponent : Component;
