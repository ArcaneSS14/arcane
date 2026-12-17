// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq;
using Content.Goobstation.Maths.FixedPoint;
using Content.Shared._Arcane.Surgery;
using Content.Shared._Orion.CorticalBorer;
using Content.Shared._Orion.CorticalBorer.Components;
using Content.Shared._Shitmed.Medical.Surgery.Conditions;
using Content.Shared._Shitmed.Medical.Surgery.Consciousness.Systems;
using Content.Shared._Shitmed.Medical.Surgery.Pain.Systems;
using Content.Shared._Shitmed.Medical.Surgery.Steps;
using Content.Shared._Shitmed.Medical.Surgery.Steps.Parts;
using Content.Shared._Shitmed.Medical.Surgery.Tools;
using Content.Shared._Shitmed.Medical.Surgery.Wounds.Systems;
using Content.Shared._Shitmed.Medical.Surgery.Wounds.Components;
using Content.Shared._Shitmed.Medical.Surgery.Traumas;
using Content.Shared._Shitmed.Medical.Surgery.Traumas.Components;
using Content.Shared._Shitmed.Medical.Surgery.Traumas.Systems;
using Content.Shared._Shitmed.Surgery;
using Content.Shared.Buckle.Components;
using Content.Shared.Body.Components;
using Content.Shared.Body.Part;
using Content.Shared.Body.Systems;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Damage;
using Content.Shared.Damage.Components;
using Content.Shared.Damage.Prototypes;
using Content.Shared.DoAfter;
using Content.Shared.Mobs.Systems;
using Content.Shared.GameTicking;
using Content.Shared.Hands;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Humanoid;
using Content.Shared.Humanoid.Markings;
using Content.Shared.Interaction;
using Content.Shared.Inventory;
using Content.Shared.Popups;
using Content.Shared.Prototypes;
using Content.Shared.Stacks;
using Content.Shared.Standing;
using Content.Shared.StatusEffectNew;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;
using Robust.Shared.Utility;
using Content.Shared.Body.Organ;

namespace Content.Shared._Shitmed.Medical.Surgery;

public abstract partial class SharedSurgerySystem : EntitySystem
{
    [Dependency] private readonly SharedAudioSystem _audio = default!;
    [Dependency] private readonly IComponentFactory _compFactory = default!;
    [Dependency] private readonly SharedDoAfterSystem _doAfter = default!;
    [Dependency] private readonly SharedHandsSystem _hands = default!;
    [Dependency] private readonly IGameTiming _timing = default!;
    [Dependency] private readonly SharedBodySystem _body = default!;
    [Dependency] private readonly INetManager _net = default!;
    [Dependency] private readonly InventorySystem _inventory = default!;
    [Dependency] private readonly ItemSlotsSystem _itemSlotsSystem = default!;
    [Dependency] private readonly MobStateSystem _mobState = default!;
    [Dependency] private readonly SharedPopupSystem _popup = default!;
    [Dependency] private readonly IPrototypeManager _prototypes = default!;
    [Dependency] private readonly RotateToFaceSystem _rotateToFace = default!;
    [Dependency] private readonly StandingStateSystem _standing = default!;
    [Dependency] private readonly SharedStackSystem _stack = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;
    [Dependency] private readonly WoundSystem _wounds = default!;
    [Dependency] private readonly TraumaSystem _trauma = default!;
    [Dependency] private readonly ConsciousnessSystem _consciousness = default!;
    [Dependency] private readonly PainSystem _pain = default!;
    [Dependency] private readonly SharedUserInterfaceSystem _ui = default!;
    [Dependency] private readonly SharedCorticalBorerSystem _corticalBorer = default!; // Orion
    [Dependency] protected readonly StatusEffectsSystem Status = default!;
    // Arcane-Start
    [Dependency] private readonly SurgeryConditionsSystem _surgeryConditions = default!;
    [Dependency] private readonly RoboticSurgerySystem _roboticSurgery = default!;
    [Dependency] private readonly SurgeryToolConditionsSystem _toolConditions = default!;
    // Arcane-End

    private EntityQuery<BodyComponent> _bodyQuery;
    private EntityQuery<StackComponent> _stackQuery;

    /// <summary>
    /// Cache of all surgery prototypes' singleton entities.
    /// Cleared after a prototype reload.
    /// </summary>
    private readonly Dictionary<EntProtoId, EntityUid> _surgeries = new();

    private readonly List<EntProtoId> _allSurgeries = new();

    /// <summary>
    /// Every surgery entity prototype id.
    /// Kept in sync with prototype reloads.
    /// </summary>
    public IReadOnlyList<EntProtoId> AllSurgeries => _allSurgeries;

    // Arcane-Start
    private static readonly ProtoId<DamageGroupPrototype> BruteDamageGroup = "Brute";
    private static readonly ProtoId<DamageTypePrototype> PoisonDamageType = "Poison";
    // Arcane-End

    public override void Initialize()
    {
        base.Initialize();

        _bodyQuery = GetEntityQuery<BodyComponent>();
        _stackQuery = GetEntityQuery<StackComponent>();

        SubscribeLocalEvent<RoundRestartCleanupEvent>(OnRoundRestartCleanup);

        SubscribeLocalEvent<SurgeryTargetComponent, MapInitEvent>(OnMapInit);
        SubscribeLocalEvent<SurgeryTargetComponent, DoAfterAttemptEvent<SurgeryDoAfterEvent>>(OnBeforeTargetDoAfter);
        SubscribeLocalEvent<SurgeryTargetComponent, SurgeryDoAfterEvent>(OnTargetDoAfter);
        SubscribeLocalEvent<SurgeryCloseIncisionConditionComponent, SurgeryValidEvent>(OnCloseIncisionValid);
        SubscribeLocalEvent<SurgeryHasBodyConditionComponent, SurgeryValidEvent>(OnHasBodyConditionValid);
        SubscribeLocalEvent<SurgeryCorticalBorerConditionComponent, SurgeryValidEvent>(OnCorticalBorerValid); // Orion
        SubscribeLocalEvent<SurgeryPartConditionComponent, SurgeryValidEvent>(OnPartConditionValid);
        SubscribeLocalEvent<SurgeryOrganConditionComponent, SurgeryValidEvent>(OnOrganConditionValid);
        SubscribeLocalEvent<SurgeryWoundedConditionComponent, SurgeryValidEvent>(OnWoundedValid);
        SubscribeLocalEvent<SurgeryPartRemovedConditionComponent, SurgeryValidEvent>(OnPartRemovedConditionValid);
        SubscribeLocalEvent<SurgeryBodyConditionComponent, SurgeryValidEvent>(OnBodyConditionValid);
        SubscribeLocalEvent<SurgeryOrganSlotConditionComponent, SurgeryValidEvent>(OnOrganSlotConditionValid);
        SubscribeLocalEvent<SurgeryPartPresentConditionComponent, SurgeryValidEvent>(OnPartPresentConditionValid);
        SubscribeLocalEvent<SurgeryTraumaPresentConditionComponent, SurgeryValidEvent>(OnTraumaPresentConditionValid);
        SubscribeLocalEvent<SurgeryTraumaTreatableConditionComponent, SurgeryValidEvent>(OnTraumaTreatableConditionValid);
        SubscribeLocalEvent<SurgeryBleedsPresentConditionComponent, SurgeryValidEvent>(OnBleedsPresentConditionValid);
        SubscribeLocalEvent<SurgeryMarkingConditionComponent, SurgeryValidEvent>(OnMarkingPresentValid);
        SubscribeLocalEvent<SurgeryBodyComponentConditionComponent, SurgeryValidEvent>(OnBodyComponentConditionValid);
        SubscribeLocalEvent<SurgeryPartComponentConditionComponent, SurgeryValidEvent>(OnPartComponentConditionValid);
        SubscribeLocalEvent<SurgeryOrganOnAddConditionComponent, SurgeryValidEvent>(OnOrganOnAddConditionValid);
        SubscribeLocalEvent<PrototypesReloadedEventArgs>(OnPrototypesReloaded);
        SubscribeLocalEvent<SanitizedComponent, SurgerySanitizationEvent>(OnSanitization);
        SubscribeLocalEvent<SanitizedComponent, HeldRelayedEvent<SurgerySanitizationEvent>>(OnHeldSanitization);

        InitializeSteps();
        InitializeStart();

        LoadPrototypes();
    }

    private void OnHeldSanitization(Entity<SanitizedComponent> ent, ref HeldRelayedEvent<SurgerySanitizationEvent> args)
    {
        if (ent.Comp.WorksInHands)
            args.Args.Handled = true;
    }

    private void OnSanitization(Entity<SanitizedComponent> ent, ref SurgerySanitizationEvent args)
    {
        args.Handled = true;
    }

    private void OnRoundRestartCleanup(RoundRestartCleanupEvent ev)
    {
        _surgeries.Clear();
    }

    private void OnMapInit(Entity<SurgeryTargetComponent> ent, ref MapInitEvent args)
    {
        var data = new InterfaceData("SurgeryBui");
        _ui.SetUi(ent.Owner, SurgeryUIKey.Key, data);
    }

    private void OnBeforeTargetDoAfter(Entity<SurgeryTargetComponent> ent,
        ref DoAfterAttemptEvent<SurgeryDoAfterEvent> args)
    {
        // Arcane-Start
        var tool = _hands.GetActiveItemOrSelf(args.Event.User);
        if (args.Event.Target is { } toolPart
            && GetSingleton(args.Event.Step) is { } toolStep
            && IsStepToolOff(tool, toolStep, toolPart))
        {
            args.Cancel();
            return;
        }
        // Arcane-End

        if (_net.IsClient
            || !args.Event.Repeat) // We only wanna do this laggy shit on repeatables. One-time stuff idc.
            return;

        if (args.Event.Target is not { } target
            || !IsSurgeryValid(ent, target, args.Event.Surgery, args.Event.Step, args.Event.User, out var surgery, out var part, out var _)
            || IsStepComplete(ent, part, args.Event.Step, surgery))
            args.Cancel();
    }

    private void OnTargetDoAfter(Entity<SurgeryTargetComponent> ent, ref SurgeryDoAfterEvent args)
    {
        if (!_timing.IsFirstTimePredicted)
            return;

        if (args.Cancelled)
        {
            var failEv = new SurgeryStepFailedEvent(args.User, ent, args.Surgery, args.Step);
            RaiseLocalEvent(args.User, ref failEv);
            // Arcane-Start
            var mood = new SurgeryMoodEvent(SurgeryMoodOutcome.Failure, args.Step);
            RaiseLocalEvent(ent.Owner, ref mood);
            // Arcane-End
            RefreshUI(ent); // Arcane
            return;
        }

        var tool = _hands.GetActiveItemOrSelf(args.User);
        if (args.Handled
            || args.Target is not { } target
            || !IsSurgeryValid(ent, target, args.Surgery, args.Step, args.User, out var surgery, out var part, out var step)
            || !PreviousStepsComplete(ent, part, surgery, args.Step, args.User)
            || !CanPerformStep(args.User, ent, part, step, tool, false, out _, out _, out var data)) // Arcane-Edit
        {
            Log.Warning($"{ToPrettyString(args.User)} tried to start invalid surgery.");
            // Arcane-Start
            // The patient may have changed during the step, and the surgeon would otherwise get no word of it.
            if (_net.IsServer)
                _popup.PopupEntity(Loc.GetString("surgery-error-failed"), args.User, args.User, PopupType.SmallCaution);
            var mood = new SurgeryMoodEvent(SurgeryMoodOutcome.Failure, args.Step);
            RaiseLocalEvent(ent.Owner, ref mood);
            if (!args.Handled)
            {
                var failEv = new SurgeryStepFailedEvent(args.User, ent, args.Surgery, args.Step);
                RaiseLocalEvent(args.User, ref failEv);
            }
            // Arcane-End
            RefreshUI(ent); // Arcane
            return;
        }

        // Arcane-Edit-Start
        var repeatable = HasComp<SurgeryRepeatableStepComponent>(step);
        if (_surgeryConditions.RollStepFailure(args.User, part, args.FailureChance, args.Penalty))
        {
            var botched = new SurgeryStepBotchedEvent(args.User, ent, part);
            RaiseLocalEvent(step, ref botched);
            var mood = new SurgeryMoodEvent(SurgeryMoodOutcome.Failure, args.Step);
            RaiseLocalEvent(ent.Owner, ref mood);
            // A botched repeatable step keeps going, so only a one-off step counts as a failed procedure.
            args.Repeat = repeatable;
            if (!repeatable)
            {
                var botchEv = new SurgeryStepFailedEvent(args.User, ent, args.Surgery, args.Step);
                RaiseLocalEvent(args.User, ref botchEv);
            }
        }
        else
        {
            var ev = new SurgeryStepEvent(args.User, ent, part, tool, surgery, step, false);
            RaiseLocalEvent(step, ref ev);

            var mood = new SurgeryMoodEvent(SurgeryMoodOutcome.Success, args.Step);
            RaiseLocalEvent(ent.Owner, ref mood);

            var complete = ev.Complete || IsStepComplete(ent, part, args.Step, surgery);
            ev.Complete = complete;
            args.Repeat = repeatable && !complete;
            RaiseLocalEvent(args.User, ref ev);
        }

        // Like tgstation, every loop of a repeated step can fail by the conditions it starts in.
        // The do-after keeps its first delay, since only the do-after system may change it.
        if (args.Repeat)
            UpdateStepTiming(args, step, args.User, ent, part, data);
        // Arcane-Edit-End

        // consume the tool if it's something like using LV cable as stitches
        if (args.ToolUsed)
        {
            if (_stackQuery.HasComp(tool))
                _stack.ReduceCount(tool, 1);
            else
                PredictedQueueDel(tool);
        }

        // Arcane-Edit-Start
        if (!args.Repeat)
            RefreshUI(ent);
        // Arcane-Edit-End
    }

    private void OnCloseIncisionValid(Entity<SurgeryCloseIncisionConditionComponent> ent, ref SurgeryValidEvent args)
    {
        if (!HasComp<IncisionOpenComponent>(args.Part) ||
            !HasComp<BleedersClampedComponent>(args.Part) ||
            !HasComp<SkinRetractedComponent>(args.Part) ||
            !HasComp<InternalBleedersClampedComponent>(args.Part)) // Arcane-Edit
        {
            args.Cancelled = true;
        }
    }

    private void OnWoundedValid(Entity<SurgeryWoundedConditionComponent> ent, ref SurgeryValidEvent args)
    {
        if (!TryComp(args.Part, out WoundableComponent? partWoundable))
        {
            args.Cancelled = true;
            return;
        }

        // Arcane-Edit-Start
        // Once healed, only its own careful incision is left to seal; a fully opened part is closed by Close Incision.
        if (HasTendableDamage(args.Part, ent.Comp.DamageGroup, ent.Comp.AdditionalGroups)
            || HasComp<IncisionOpenComponent>(args.Part) && !HasComp<SkinRetractedComponent>(args.Part))
            return;

        args.Cancelled = true;
        // Arcane-Edit-End
    }

    // Orion-Start
    private void OnCorticalBorerValid(Entity<SurgeryCorticalBorerConditionComponent> ent, ref SurgeryValidEvent args)
    {
        if (!HasComp<CorticalBorerInfestedComponent>(args.Body) ||
            !HasComp<IncisionOpenComponent>(args.Part))
            args.Cancelled = true;
    }
    // Orion-End

    private void OnBodyComponentConditionValid(Entity<SurgeryBodyComponentConditionComponent> ent, ref SurgeryValidEvent args)
    {
        var present = true;
        foreach (var reg in ent.Comp.Components.Values)
        {
            var compType = reg.Component.GetType();
            if (!HasComp(args.Body, compType))
                present = false;
        }

        if (ent.Comp.Inverse ? present : !present)
            args.Cancelled = true;
    }

    private void OnPartComponentConditionValid(Entity<SurgeryPartComponentConditionComponent> ent, ref SurgeryValidEvent args)
    {
        var present = true;
        foreach (var reg in ent.Comp.Components.Values)
        {
            var compType = reg.Component.GetType();
            if (!HasComp(args.Part, compType))
                present = false;
        }

        args.Cancelled |= present == ent.Comp.Inverse;
    }

    // This is literally a duplicate of the checks in OnToolCheck for SurgeryStepComponent.AddOrganOnAdd
    private void OnOrganOnAddConditionValid(Entity<SurgeryOrganOnAddConditionComponent> ent, ref SurgeryValidEvent args)
    {
        if (!TryComp<BodyPartComponent>(args.Part, out var part)
            || part.Body != args.Body)
        {
            args.Cancelled = true;
            return;
        }

        var organSlotIdToOrgan = _body.GetPartOrgans(args.Part, part).ToDictionary(o => o.Component.SlotId, o => o.Component);

        var allOnAddFound = true;
        var zeroOnAddFound = true;

        foreach (var (organSlotId, components) in ent.Comp.Components)
        {
            if (!organSlotIdToOrgan.TryGetValue(organSlotId, out var organ))
                continue;

            foreach (var key in components.Keys)
            {
                if (!organ.AddedKeys.Contains(key))
                    allOnAddFound = false;
                else
                    zeroOnAddFound = false;
            }
        }

        if (ent.Comp.Inverse ? allOnAddFound : zeroOnAddFound)
            args.Cancelled = true;
    }

    private void OnHasBodyConditionValid(Entity<SurgeryHasBodyConditionComponent> ent, ref SurgeryValidEvent args)
    {
        if (CompOrNull<BodyPartComponent>(args.Part)?.Body == null)
            args.Cancelled = true;
    }

    private void OnPartConditionValid(Entity<SurgeryPartConditionComponent> ent, ref SurgeryValidEvent args)
    {
        if (!TryComp<BodyPartComponent>(args.Part, out var part))
        {
            args.Cancelled = true;
            return;
        }

        var typeMatch = ent.Comp.Parts.Contains(part.PartType);
        var symmetryMatch = ent.Comp.Symmetry == null || part.Symmetry == ent.Comp.Symmetry;
        var valid = typeMatch && symmetryMatch;

        if (ent.Comp.Inverse ? valid : !valid)
            args.Cancelled = true;
    }

    private void OnOrganConditionValid(Entity<SurgeryOrganConditionComponent> ent, ref SurgeryValidEvent args)
    {
        if (!TryComp<BodyPartComponent>(args.Part, out var partComp)
            || partComp.Body != args.Body
            || ent.Comp.Organ == null)
        {
            args.Cancelled = true;
            return;
        }

        foreach (var reg in ent.Comp.Organ.Values)
        {
            if (_body.TryGetBodyPartOrgans(args.Part, reg.Component.GetType(), out var organs)
                && organs.Count > 0)
            {
                if (ent.Comp.Inverse
                    && (!ent.Comp.Reattaching
                    || ent.Comp.Reattaching
                    && !organs.Any(organ => HasComp<OrganReattachedComponent>(organ.Id))))
                    args.Cancelled = true;
                // Start of DeltaV Additions - Checks if any organ has the removable component set to true, hiding it from the surgery UI
                if (!organs.Any(organ => !TryComp<OrganComponent>(organ.Id, out var organComp)
                    || organComp.Removable))
                    args.Cancelled = true;
                // End of DeltaV Additions
            }
            else if (!ent.Comp.Inverse)
                args.Cancelled = true;
        }
    }

    private void OnBodyConditionValid(Entity<SurgeryBodyConditionComponent> ent, ref SurgeryValidEvent args)
    {
        if (_bodyQuery.CompOrNull(args.Body)?.Prototype is { } bodyId)
            args.Cancelled |= ent.Comp.Accepted.Contains(bodyId) == ent.Comp.Inverse;
    }

    private void OnOrganSlotConditionValid(Entity<SurgeryOrganSlotConditionComponent> ent, ref SurgeryValidEvent args)
    {
        args.Cancelled |= _body.CanInsertOrgan(args.Part, ent.Comp.OrganSlot) ^ !ent.Comp.Inverse;
    }

    private void OnPartRemovedConditionValid(Entity<SurgeryPartRemovedConditionComponent> ent, ref SurgeryValidEvent args)
    {
        if (!_body.CanAttachToSlot(args.Part, ent.Comp.Connection))
        {
            args.Cancelled = true;
            return;
        }

        var results = _body.GetBodyChildrenOfType(args.Body, ent.Comp.Part, symmetry: ent.Comp.Symmetry).ToList();
        if (results is not { } || !results.Any())
            return;

        if (!results.Any(part => HasComp<BodyPartReattachedComponent>(part.Id)))
            args.Cancelled = true;
    }

    private void OnPartPresentConditionValid(Entity<SurgeryPartPresentConditionComponent> ent, ref SurgeryValidEvent args)
    {
        if (args.Part == EntityUid.Invalid
            || !HasComp<BodyPartComponent>(args.Part))
            args.Cancelled = true;
    }

    // Arcane-Start
    /// <summary>
    ///     Whether the given part has trauma of the given type, including bone and organ damage that
    ///     the trauma entities themselves no longer report once integrity recovered.
    /// </summary>
    public bool HasTrauma(EntityUid part, ProtoId<TraumaTypePrototype> traumaType)
    {
        if (traumaType == TraumaSystem.BoneDamage)
            return _trauma.HasBoneDamage(part);

        if (traumaType == TraumaSystem.OrganDamage)
            return _trauma.HasOrganDamage(part);

        return _trauma.HasWoundableTrauma(part, traumaType);
    }

    /// <summary>
    ///     Damage of a group that wound tending can still heal on a part. Tending follows the visible damage;
    ///     wounds left without damage still count, and the step closes them once the damage is gone.
    /// </summary>
    public FixedPoint2 GetTendableDamage(EntityUid part, ProtoId<DamageGroupPrototype> group)
    {
        if (TryComp<DamageableComponent>(part, out var damageable)
            && damageable.Damage.TryGetDamageInGroup(_prototypes.Index(group), out var damage)
            && damage > 0)
            return damage;

        return _wounds.GetWoundableSeverityPoint(part, damageGroup: group, healable: true, ignoreBlockers: true);
    }

    private bool HasTendableDamage(EntityUid part, ProtoId<DamageGroupPrototype> group, List<ProtoId<DamageGroupPrototype>> additionalGroups)
    {
        return additionalGroups.Prepend(group).Any(tended => GetTendableDamage(part, tended) > 0);
    }
    // Arcane-End

    private void OnTraumaPresentConditionValid(Entity<SurgeryTraumaPresentConditionComponent> ent, ref SurgeryValidEvent args)
    {
        if (args.Cancelled)
            return;

        // Arcane-Edit-Start
        var hasTrauma = HasTrauma(args.Part, ent.Comp.TraumaType);

        // not inverted = cancel if no trauma present
        // inverted = cancel if trauma present
        if (hasTrauma == ent.Comp.Inverted)
            args.Cancelled = true;
        // Arcane-Edit-End
    }

    private void OnTraumaTreatableConditionValid(Entity<SurgeryTraumaTreatableConditionComponent> ent, ref SurgeryValidEvent args)
    {
        if (args.Cancelled)
            return;

        if (_trauma.TryGetSurgicallyTreatableTraumas(args.Part, out _) == ent.Comp.Inverted)
            args.Cancelled = true;
    }

    private void OnBleedsPresentConditionValid(Entity<SurgeryBleedsPresentConditionComponent> ent, ref SurgeryValidEvent args)
    {
        if (!TryComp<WoundableComponent>(args.Part, out var woundable))
        {
            args.Cancelled = true;
            return;
        }

        var bleeding = false;
        foreach (var woundEnt in _wounds.GetWoundableWounds(args.Part, woundable))
        {
            if (TryComp<BleedInflicterComponent>(woundEnt, out var bleeds) && bleeds.IsBleeding)
            {
                bleeding = true;
                break;
            }
        }

        if (ent.Comp.Inverted)
        {
            if (bleeding && !HasComp<BleedersClampedComponent>(args.Part))
                args.Cancelled = true;
        }
        else
        {
            if (!bleeding && !HasComp<BleedersClampedComponent>(args.Part)) // Arcane-Edit: clamped bleeders still need stitching
                args.Cancelled = true;
        }
    }

    private void OnMarkingPresentValid(Entity<SurgeryMarkingConditionComponent> ent, ref SurgeryValidEvent args)
    {
        var markingCategory = MarkingCategoriesConversion.FromHumanoidVisualLayers(ent.Comp.MarkingCategory);

        var hasMarking = TryComp(args.Body, out HumanoidAppearanceComponent? bodyAppearance)
            && bodyAppearance.MarkingSet.Markings.TryGetValue(markingCategory, out var markingList)
            && markingList.Any(marking => marking.MarkingId.Contains(ent.Comp.MatchString));

        if ((!ent.Comp.Inverse && hasMarking) || (ent.Comp.Inverse && !hasMarking))
            args.Cancelled = true;
    }

    protected bool IsSurgeryValid(EntityUid body, EntityUid targetPart, EntProtoId surgery, EntProtoId stepId,
        EntityUid user, out Entity<SurgeryComponent> surgeryEnt, out EntityUid part, out EntityUid step)
    {
        surgeryEnt = default;
        part = default;
        step = default;

        // Arcane-Edit-Start
        if (!TryComp<SurgeryTargetComponent>(body, out var surgeryTarget) ||
            !surgeryTarget.CanOperate ||
            !IsLyingDown(body, user, false) || // Arcane-Edit
            GetSingleton(surgery) is not { } surgeryEntId ||
            !TryComp(surgeryEntId, out SurgeryComponent? surgeryComp) ||
            !surgeryComp.Steps.Contains(stepId) ||
            GetSingleton(stepId) is not { } stepEnt ||
            !TryComp<BodyPartComponent>(targetPart, out var targetPartComp) ||
            targetPartComp.Body != body)
            return false;
        // Arcane-Edit-End

        var ev = new SurgeryValidEvent(body, targetPart, User: user); // Arcane-Edit
        if (_timing.IsFirstTimePredicted)
        {
            RaiseLocalEvent(stepEnt, ref ev);
            if (!ev.Cancelled)
                RaiseLocalEvent(surgeryEntId, ref ev);
        }

        if (ev.Cancelled)
            return false;

        surgeryEnt = (surgeryEntId, surgeryComp);
        part = targetPart;
        step = stepEnt;
        return true;
    }

    public EntityUid? GetSingleton(EntProtoId surgeryOrStep)
    {
        if (!_prototypes.HasIndex(surgeryOrStep))
            return null;

        // This (for now) assumes that surgery entity data remains unchanged between client
        // and server
        // if it does not you get the bullet
        if (!_surgeries.TryGetValue(surgeryOrStep, out var ent) || TerminatingOrDeleted(ent))
        {
            ent = Spawn(surgeryOrStep, MapCoordinates.Nullspace);
            _surgeries[surgeryOrStep] = ent;
        }

        return ent;
    }

    /// <summary>
    /// Checks if someone is lying down (and is able to)
    /// Shows a popup if this is run on the user's client.
    /// </summary>
    public bool IsLyingDown(EntityUid entity, EntityUid user, bool popup = true) // Arcane-Edit
    {
        if (_standing.IsDown(entity))
            return true;

        // you can't otherwise operate on something with no buckle
        // just let people do surgery on goliaths and shit
        if (!TryComp<BuckleComponent>(entity, out var buckle))
            return true;

        if (TryComp<StrapComponent>(buckle.BuckledTo, out var strap))
        {
            var rotation = strap.Rotation;
            if (rotation.GetCardinalDir() is Direction.West or Direction.East)
                return true;
        }

        // Arcane-Edit-Start
        if (popup)
            _popup.PopupClient(Loc.GetString("surgery-error-laying"), user, user);
//        _popup.PopupClient(Loc.GetString("surgery-error-laying"), user, user);
        // Arcane-Edit-End
        return false;
    }

    protected virtual void RefreshUI(EntityUid body)
    {
    }

    // Arcane-Start
    /// <summary>
    /// Surgeries that can currently be performed on the part, in prototype order.
    /// Without a <paramref name="user"/>, surgeries that depend on the surgeon are all included.
    /// </summary>
    public List<EntProtoId> GetValidSurgeries(EntityUid body, EntityUid part, EntityUid? user = null)
    {
        var valid = new List<EntProtoId>();
        foreach (var surgery in AllSurgeries)
        {
            if (GetSingleton(surgery) is not { } surgeryEnt)
                continue;

            var ev = new SurgeryValidEvent(body, part, User: user);
            // Arcane-Start
            // Most surgeries are for one part type, so the cheap part check skips the costlier organ checks on other parts.
            if (TryComp(surgeryEnt, out SurgeryPartConditionComponent? partCondition))
            {
                OnPartConditionValid((surgeryEnt, partCondition), ref ev);
                if (ev.Cancelled)
                    continue;
            }
            // Arcane-End

            RaiseLocalEvent(surgeryEnt, ref ev);

            if (ev.Cancelled || IsSurgerySkipped(part, surgeryEnt))
                continue;

            valid.Add(surgery);
        }

        return valid;
    }
    // Arcane-End

    private void OnPrototypesReloaded(PrototypesReloadedEventArgs args)
    {
        if (!args.WasModified<EntityPrototype>())
            return;

        LoadPrototypes();
    }

    private void LoadPrototypes()
    {
        // Cache is probably invalid so delete it
        foreach (var uid in _surgeries.Values)
        {
            Del(uid);
        }
        _surgeries.Clear();

        _allSurgeries.Clear();
        foreach (var entity in _prototypes.EnumeratePrototypes<EntityPrototype>())
            if (entity.HasComponent<SurgeryComponent>())
                _allSurgeries.Add(new EntProtoId(entity.ID));
    }
}
