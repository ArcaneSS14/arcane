// SPDX-FileCopyrightText: 2025 Doctor-Cpu <77215380+Doctor-Cpu@users.noreply.github.com>
// SPDX-FileCopyrightText: 2025 GabyChangelog <agentepanela2@gmail.com>
// SPDX-FileCopyrightText: 2025 Will-Oliver-Br <164823659+Will-Oliver-Br@users.noreply.github.com>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Robust.Shared.Audio;
using Robust.Shared.GameStates;
using Robust.Shared.Prototypes;

namespace Content.Shared._Arcane.WashingMachine;

[RegisterComponent, NetworkedComponent, AutoGenerateComponentState(fieldDeltas: true), AutoGenerateComponentPause]
public sealed partial class WashingMachineComponent : Component
{
    [DataField, AutoNetworkedField]
    public TimeSpan WashingTime;

    [DataField, AutoNetworkedField]
    public float StuckChance = 0.05f;

    [ViewVariables, AutoNetworkedField, AutoPausedField, Access(typeof(SharedWashingMachineSystem))]
    public TimeSpan WashingFinished;

    [DataField, AutoNetworkedField]
    public SoundSpecifier? WashingSound;

    public EntityUid? WashingSoundStream;

    [DataField, AutoNetworkedField]
    public SoundSpecifier? FinishedSound;

    [DataField]
    public EntProtoId TopVisual = "WashingMachineTopVisual";

    [ViewVariables, AutoNetworkedField, Access(typeof(SharedWashingMachineSystem))]
    public WashingMachineState WashingMachineState;
}
