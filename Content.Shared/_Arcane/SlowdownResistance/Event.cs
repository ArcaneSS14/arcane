// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared.Inventory;

namespace Content.Shared.Arcane.SlowdownResistance;

[ByRefEvent]
public record struct BeforeMovespeedModifierAppliedEvent(
    EntityUid Source,
    float WalkModifier,
    float SprintModifier) : IInventoryRelayEvent
{
    public SlotFlags TargetSlots => SlotFlags.WITHOUT_POCKET;

    // Arcane-Start: Optional slowdown-only modifiers for active Milira wing flight.
    public float? FlightWalkPenalty;
    public float? FlightSprintPenalty;
    // Arcane-End
}
