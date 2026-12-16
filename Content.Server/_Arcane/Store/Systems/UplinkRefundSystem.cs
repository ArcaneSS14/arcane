using System.Linq;
using Content.Goobstation.Maths.FixedPoint;
using Content.Goobstation.Shared.Autosurgeon;
using Content.Server.Store.Systems;
using Content.Server.Traitor.Uplink;
using Content.Shared._Arcane.Store.Components;
using Content.Shared.Chemistry.Components;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Implants.Components;
using Content.Shared.Interaction;
using Content.Shared.Access.Components;
using Content.Shared.Mind;
using Content.Shared.Popups;
using Content.Shared.Power;
using Content.Shared.Power.Components;
using Content.Shared.Power.EntitySystems;
using Content.Shared.Store.Components;
using Content.Shared.Throwing;
using Content.Shared.Trigger.Components;
using Content.Shared.Verbs;
using Content.Shared.Weapons.Melee.Events;
using Content.Shared.Weapons.Misc;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Weapons.Ranged.Systems;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Containers;

namespace Content.Server._Arcane.Store.Systems;

public sealed partial class UplinkRefundSystem : EntitySystem
{
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private StoreSystem _store = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private SharedMindSystem _mind = default!;
    [Dependency] private SharedSolutionContainerSystem _solutionContainer = default!;
    [Dependency] private SharedBatterySystem _battery = default!;
    [Dependency] private SharedContainerSystem _containers = default!;

    private void MarkUsed(EntityUid uid, UplinkRefundableComponent comp)
    {
        if (comp.IsUsed)
            return;

        comp.IsUsed = true;
    }

    [SubscribeLocalEvent]
    private void OnChargeChanged(Entity<UplinkRefundUsageComponent> ent, ref ChargeChangedEvent args)
    {
        if (TryComp<UplinkRefundableComponent>(ent.Comp.Product, out var refund) && !refund.IsUsed &&
            refund.OriginalCharge.TryGetValue(ent, out var original) &&
            (args.Delta < 0f || args.CurrentChargeRate < 0f || args.CurrentCharge - args.Delta < original))
            refund.IsUsed = true;
    }

    [SubscribeLocalEvent]
    private void OnSolutionChanged(Entity<UplinkRefundUsageComponent> ent, ref SolutionChangedEvent args)
    {
        if (!TryComp<UplinkRefundableComponent>(ent.Comp.Product, out var refund) ||
            refund.IsUsed ||
            !refund.OriginalSolutions.TryGetValue(ent, out var original))
            return;

        if (!MatchesSolution(args.Solution.Comp, original))
            refund.IsUsed = true;
    }

    [SubscribeLocalEvent]
    private void OnSolutionContainerChanged(Entity<UplinkRefundUsageComponent> ent, ref SolutionContainerChangedEvent args)
    {
        if (args.Solution.Contents.Count > 0 &&
            TryComp<UplinkRefundableComponent>(ent.Comp.Product, out var refund) && !refund.IsUsed &&
            _solutionContainer.TryGetSolution(ent.Owner, args.SolutionId, out var solution) &&
            !refund.OriginalSolutions.ContainsKey(solution.Value))
            refund.IsUsed = true;
    }

    [SubscribeLocalEvent]
    private void OnRefundableShutdown(Entity<UplinkRefundableComponent> ent, ref ComponentShutdown args)
    {
        foreach (var item in ent.Comp.OriginalTrackedContents)
        {
            if (TryComp<UplinkRefundUsageComponent>(item, out var usage) && usage.Product == ent.Owner)
                RemComp<UplinkRefundUsageComponent>(item);
        }

        if (!TerminatingOrDeleted(ent.Owner))
            RemComp<UplinkRefundUsageComponent>(ent.Owner);
    }

    private static bool MatchesSolution(SolutionComponent current, List<ReagentQuantity> original)
        => current.Solution.Contents.Count == original.Count &&
           original.All(reagent => current.Solution.Contents.Contains(reagent));

    [SubscribeLocalEvent]
    private void OnGunShot(Entity<UplinkRefundableComponent> ent, ref GunShotEvent args)
    {
        if (args.Ammo.Count == 0)
            return;

        MarkUsed(ent, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnMeleeHit(Entity<UplinkRefundableComponent> ent, ref MeleeHitEvent args)
    {
        if (!args.IsHit || args.HitEntities.Count == 0)
            return;

        MarkUsed(ent, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnThrown(Entity<UplinkRefundableComponent> ent, ref ThrowEvent args)
    {
        MarkUsed(ent, ent.Comp);
    }

    [SubscribeLocalEvent(after: new[] { typeof(SharedTetherGunSystem) })]
    private void OnAfterInteract(Entity<UplinkRefundableComponent> ent, ref AfterInteractEvent args)
    {
        if (HasComp<GunComponent>(ent) || HasComp<TimerTriggerComponent>(ent))
            return;

        if (TryComp<TetherGunComponent>(ent, out var tether) && tether.Tethered != null)
        {
            MarkUsed(ent, ent.Comp);
            return;
        }

        if (TryComp<ForceGunComponent>(ent, out var force) && force.Tethered != null)
        {
            MarkUsed(ent, ent.Comp);
            return;
        }

        if (args.Handled)
            MarkUsed(ent, ent.Comp);
    }

    [SubscribeLocalEvent]
    private void OnGetVerbs(Entity<UplinkRefundableComponent> ent, ref GetVerbsEvent<InteractionVerb> args)
    {
        if (!args.CanAccess || !args.CanInteract || args.Hands == null)
            return;

        if (WasUsed(ent, ent.Comp))
            return;

        var user = args.User;
        var target = ent.Owner;

        if (!TryGetUplinkForUser(user, ent.Comp.OriginalUplink, out var uplink, out var store))
            return;

        args.Verbs.Add(new InteractionVerb
        {
            Text = Loc.GetString("uplink-refund-verb"),
            Act = () =>
            {
                TryRefund(target, ent.Comp, uplink, store, user);
            },
        });
    }

    [SubscribeLocalEvent]
    private void OnUplinkInteractUsing(Entity<StoreComponent> ent, ref InteractUsingEvent args)
    {
        if (args.Handled)
            return;

        var used = args.Used;

        if (HasComp<IdCardComponent>(used))
            return;

        if (!TryComp<UplinkRefundableComponent>(used, out var refundable))
            return;

        if (TryRefund(used, refundable, ent.Owner, ent.Comp, args.User))
            args.Handled = true;
    }

    private bool TryGetUplinkForUser(EntityUid user, EntityUid originalUplink, out EntityUid uplink, out StoreComponent store)
    {
        uplink = default;
        store = default!;

        if (!_mind.TryGetMind(user, out var userMind, out _))
            return false;

        if (_hands.TryGetActiveItem(user, out var held) && held.Value == originalUplink &&
            TryComp<StoreComponent>(held, out var heldStore) &&
            (heldStore.AccountOwner == null || heldStore.AccountOwner == userMind))
        {
            uplink = held.Value;
            store = heldStore;
            return true;
        }

        if (!TryComp<ImplantedComponent>(user, out var implanted))
            return false;

        var container = implanted.ImplantContainer;
        if (container == null)
            return false;

        foreach (var implant in container.ContainedEntities)
        {
            if (implant != originalUplink)
                continue;

            if (!TryComp<StoreComponent>(implant, out var implantStore))
                return false;

            if (implantStore.AccountOwner != null && implantStore.AccountOwner != userMind)
                return false;

            uplink = implant;
            store = implantStore;
            return true;
        }

        return false;
    }

    private bool CanRefundItem(EntityUid used, UplinkRefundableComponent refundable, EntityUid user)
    {
        if (refundable.OriginalContainerPrototypes != null)
        {
            var currentPrototypes = new List<string>();
            if (TryComp<ContainerManagerComponent>(used, out var containerManager))
            {
                foreach (var container in containerManager.Containers.Values)
                {
                    foreach (var entity in container.ContainedEntities)
                    {
                        var meta = MetaData(entity);
                        if (meta.EntityPrototype != null)
                            currentPrototypes.Add(meta.EntityPrototype.ID);
                    }
                }
            }

            currentPrototypes.Sort();
            var originalPrototypes = new List<string>(refundable.OriginalContainerPrototypes);
            originalPrototypes.Sort();

            if (!((IEnumerable<string>) currentPrototypes).SequenceEqual(originalPrototypes))
            {
                _popup.PopupEntity(Loc.GetString("uplink-refund-fail-container-changed"), used, user);
                return false;
            }
        }

        if (refundable.OriginalSolutionReagents is { } originalReagents)
        {
            var reagents = _store.GetRefundReagents(used);
            if ((reagents?.Count ?? 0) != originalReagents.Count ||
                originalReagents.Any(entry => reagents == null || !reagents.TryGetValue(entry.Key, out var quantity) || quantity != entry.Value))
            {
                _popup.PopupEntity(Loc.GetString("uplink-refund-fail-solution-changed"), used, user);
                return false;
            }
        }

        foreach (var item in refundable.OriginalTrackedContents)
        {
            if (!IsContainedInPurchase(item, used))
            {
                _popup.PopupEntity(Loc.GetString("uplink-refund-fail-container-changed"), used, user);
                return false;
            }
        }

        foreach (var (uid, original) in refundable.OriginalSolutions)
        {
            if (!TryComp<SolutionComponent>(uid, out var solution) || !MatchesSolution(solution, original))
            {
                _popup.PopupEntity(Loc.GetString("uplink-refund-fail-solution-changed"), used, user);
                return false;
            }
        }

        foreach (var (uid, original) in refundable.OriginalCharge)
        {
            if (!TryComp<BatteryComponent>(uid, out var battery) || _battery.GetCharge((uid, battery)) < original)
            {
                _popup.PopupEntity(Loc.GetString("uplink-refund-fail-used"), used, user);
                return false;
            }
        }

        if (TryComp<BallisticAmmoProviderComponent>(used, out var ballistic))
        {
            var currentCount = ballistic.Entities.Count + ballistic.UnspawnedCount;
            if (currentCount < ballistic.Capacity)
            {
                _popup.PopupEntity(Loc.GetString("uplink-refund-fail-magazine-empty"), used, user);
                return false;
            }
        }

        if (TryComp<CartridgeAmmoComponent>(used, out var cartridge) && cartridge.Spent)
        {
            _popup.PopupEntity(Loc.GetString("uplink-refund-fail-cartridge-spent"), used, user);
            return false;
        }

        return true;
    }

    private bool IsContainedInPurchase(EntityUid item, EntityUid product)
    {
        while (_containers.TryGetContainingContainer(item, out var container))
        {
            if (container.Owner == product)
                return true;

            item = container.Owner;
        }

        return false;
    }

    private bool WasUsed(EntityUid item, UplinkRefundableComponent refund)
        => refund.IsUsed ||
           refund.Currency == UplinkSystem.TelecrystalCurrencyPrototype &&
           (WasUsedAutoSurgeon(item) || refund.OriginalTrackedContents.Any(WasUsedAutoSurgeon));

    private bool WasUsedAutoSurgeon(EntityUid item)
        => TryComp<AutoSurgeonComponent>(item, out var surgeon) && surgeon.Used ||
           TryComp<AutoSurgeonMultipleComponent>(item, out var multiple) && multiple.Used;

    private bool TryRefund(EntityUid used, UplinkRefundableComponent refundable, EntityUid uplink, StoreComponent store, EntityUid user)
    {
        if (HasComp<IdCardComponent>(used))
            return false;

        if (WasUsed(used, refundable))
        {
            _popup.PopupEntity(Loc.GetString("uplink-refund-fail-used"), used, user);
            return false;
        }

        if (!CanRefundItem(used, refundable, user))
            return false;

        if (refundable.OriginalUplink != uplink)
        {
            _popup.PopupEntity(Loc.GetString("uplink-refund-fail-wrong-uplink"), used, user);
            return false;
        }

        if (!_hands.TryGetActiveItem(user, out var activeItem) || activeItem != used)
        {
            _popup.PopupEntity(Loc.GetString("uplink-refund-fail-not-in-hand"), used, user);
            return false;
        }

        if (refundable.RefundAmount <= FixedPoint2.Zero)
        {
            _popup.PopupEntity(Loc.GetString("uplink-refund-fail-zero"), used, user);
            return false;
        }

        var refundAmount = refundable.RefundAmount;
        var currencyId = refundable.Currency.Id;

        var currency = new Dictionary<string, FixedPoint2>
        {
            { currencyId, refundAmount }
        };
        if (!_store.TryAddCurrency(currency, uplink, store))
        {
            _popup.PopupEntity(Loc.GetString("uplink-refund-fail-currency"), used, user);
            return false;
        }

        refundable.IsUsed = true;
        QueueDel(used);

        _popup.PopupEntity(
            Loc.GetString("uplink-refund-success", ("amount", refundAmount)),
            uplink,
            user);

        _audio.PlayPvs(new SoundPathSpecifier("/Audio/Effects/Cargo/ping.ogg"), uplink);

        return true;
    }
}
