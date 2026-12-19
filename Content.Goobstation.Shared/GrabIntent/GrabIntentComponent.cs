using Content.Goobstation.Common.Grab;
using Content.Goobstation.Maths.FixedPoint;
using Robust.Shared.Audio;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization.TypeSerializers.Implementations.Custom;

namespace Content.Goobstation.Shared.GrabIntent;

/// <summary>
/// Stores grab-specific state for entities that can pull and escalate grabs.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState(true), AutoGenerateComponentPause] // Arcane-Edit
public sealed partial class GrabIntentComponent : Component
{
    [DataField]
    public Dictionary<GrabStage, short> PullingAlertSeverity = new()
    {
        { GrabStage.No, 0 },
        { GrabStage.Soft, 1 },
        { GrabStage.Hard, 2 },
        { GrabStage.Suffocate, 3 },
    };

    [DataField, AutoNetworkedField]
    public GrabStage GrabStage = GrabStage.No;

    /// <summary>
    /// Whether this entity reserves a hand with a virtual item while grabbing.
    /// </summary>
    [DataField]
    public bool UseGrabVirtualItems = true; // Arcane-Edit

    /// <summary>
    /// Whether grabs require an ability to specify the grab stage explicitly.
    /// </summary>
    [DataField]
    public bool RequiresGrabStageOverride; // Arcane-Edit

    [DataField, AutoNetworkedField]
    public GrabStageDirection GrabStageDirection = GrabStageDirection.Increase;

    [AutoNetworkedField]
    public TimeSpan NextStageChange;

    [DataField]
    public TimeSpan StageChangeCooldown = TimeSpan.FromSeconds(1f);

    // Arcane-Start
    [DataField(customTypeSerializer: typeof(TimeOffsetSerializer)), AutoNetworkedField, AutoPausedField]
    public TimeSpan NextGrabAttempt;
    // Arcane-End

    [DataField]
    public float DownedEscapeChanceMultiplier = 0.5f;

    [DataField]
    public Dictionary<GrabStage, float> EscapeChances = new()
    {
        { GrabStage.No, 1f },
        { GrabStage.Soft, 0.8f }, // Arcane-Edit: 1 > 0.8
        { GrabStage.Hard, 0.6f },
        { GrabStage.Suffocate, 0.2f },
    };

    [DataField]
    public float SuffocateGrabStaminaDamage = 10f;

    [DataField]
    public float GrabThrowDamageModifier = 2f;

    [DataField]
    public FixedPoint2 GrabThrowDamage = 5;

    [DataField]
    public string GrabThrowDamageType = "Blunt";

    [ViewVariables]
    public readonly Dictionary<GrabStage, int> GrabVirtualItemStageCount = new()
    {
        { GrabStage.Suffocate, 1 },
    };

    [DataField]
    public float GrabThrownSpeed = 12f; // Arcane-Edit: 7 > 12

    [DataField]
    public float ThrowingDistance = 5f; // Arcane-Edit: 4 > 5

    [DataField]
    public float SoftGrabSpeedModifier = 0.9f;

    [DataField]
    public float HardGrabSpeedModifier = 0.7f;

    [DataField]
    public float ChokeGrabSpeedModifier = 0.5f; // Arcane-Edit: 0.4 > 0.5

    [NonSerialized]
    public readonly SoundPathSpecifier GrabSoundEffect = new("/Audio/Effects/thudswoosh.ogg");

    #region Table Slamming
    [DataField]
    public float TableSlamCooldown = 1f; // Arcane-Edit: 3 > 1

    [DataField]
    public float TableSlamRange = 3.5f; // Arcane-Edit: 2 > 3.5

    [DataField]
    public GrabStage TableSlamRequiredStage = GrabStage.Hard;
    #endregion
}
