namespace Content.Goobstation.Common.Grab;

// Can't have inventory relays because it must be in common...
[ByRefEvent]
public record struct GrabAttemptEvent(
    EntityUid Puller,
    bool IgnoreCombatMode = false,
    GrabStage? GrabStageOverride = null,
    float EscapeAttemptModifier = 1f)
{
    public bool Grabbed = false;
}

// Arcane-Start
/// <summary>
/// Raised on the puller before a new pull connection is created, allowing grab systems to reject
/// the pull while a grab cooldown is still active.
/// </summary>
[ByRefEvent]
public record struct GrabStartAttemptEvent(
    EntityUid Puller,
    bool Force = false)
{
    public bool Cancelled;
}
// Arcane-End

[ByRefEvent]
public record struct GrabAttemptReleaseEvent(
    EntityUid? user,
    EntityUid puller)
{
    public bool Released = true;
}

[ByRefEvent]
public record struct CheckGrabbedEvent(bool IsGrabbed = false);

[ByRefEvent]
public record struct RaiseGrabModifierEventEvent(
    EntityUid User,
    int Stage,
    GrabStage? NewStage = null,
    float Multiplier = 1f,
    float Modifier = 0f,
    float SpeedMultiplier = 1f);

[ByRefEvent]
public record struct FindGrabbingItemEvent(EntityUid? Grabbed = null, EntityUid? GrabbingItem = null);

[ByRefEvent]
public readonly record struct StopGrabbingItemPullEvent(EntityUid PulledUid);
