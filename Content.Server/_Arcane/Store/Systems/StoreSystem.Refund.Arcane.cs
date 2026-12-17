using System.Linq;
using Content.Goobstation.Maths.FixedPoint;
using Content.Goobstation.Shared.Autosurgeon;
using Content.Server.Traitor.Uplink;
using Content.Shared._Arcane.Store.Components;
using Content.Shared.Chemistry.Components;
using Content.Shared.Chemistry.Components.SolutionManager;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Power.Components;
using Content.Shared.Power.EntitySystems;
using Content.Shared.Store;
using Content.Shared.Store.Components;
using Robust.Shared.Containers;

namespace Content.Server.Store.Systems;

public sealed partial class StoreSystem
{
    [Dependency] private SharedSolutionContainerSystem _solutionContainer = default!;
    [Dependency] private SharedBatterySystem _refundBattery = default!;

    private const float RefundRatio = 0.8f;

    private void ArcaneHandleUplinkRefundable(EntityUid storeUid, ListingDataWithCostModifiers listing, EntityUid product)
    {
        if (!TryComp<StoreComponent>(storeUid, out _))
            return;

        var refundComp = EnsureComp<UplinkRefundableComponent>(product);
        refundComp.OriginalUplink = storeUid;

        if (listing.Cost.Count > 0)
        {
            var (currency, amount) = listing.Cost.First();
            refundComp.Currency = currency;
            refundComp.RefundAmount = FixedPoint2.New((int) MathF.Floor(amount.Float() * RefundRatio));
        }

        if (TryComp<ContainerManagerComponent>(product, out var containerManager))
        {
            var prototypes = new List<string>();
            foreach (var container in containerManager.Containers.Values)
            {
                foreach (var entity in container.ContainedEntities)
                {
                    var meta = MetaData(entity);
                    if (meta.EntityPrototype != null)
                        prototypes.Add(meta.EntityPrototype.ID);
                }
            }

            if (prototypes.Count > 0)
                refundComp.OriginalContainerPrototypes = prototypes;
        }

        if (refundComp.Currency != UplinkSystem.TelecrystalCurrencyPrototype)
        {
            refundComp.OriginalSolutionReagents = GetRefundReagents(product);
            return;
        }

        var pending = new Stack<EntityUid>();
        pending.Push(product);

        while (pending.TryPop(out var item))
        {
            var hasBattery = TryComp<BatteryComponent>(item, out var battery);
            var hasSolution = TryComp<SolutionComponent>(item, out var solution);
            var tracksUsage = hasBattery || hasSolution || HasComp<SolutionContainerManagerComponent>(item);

            if (hasBattery)
                refundComp.OriginalCharge[item] = _refundBattery.GetCharge((item, battery));

            if (hasSolution)
                refundComp.OriginalSolutions[item] = solution!.Solution.Contents.Select(reagent => reagent.Clone()).ToList();

            if (tracksUsage)
                EnsureComp<UplinkRefundUsageComponent>(item).Product = product;

            if (item != product &&
                (tracksUsage || HasComp<AutoSurgeonComponent>(item) || HasComp<AutoSurgeonMultipleComponent>(item)))
                refundComp.OriginalTrackedContents.Add(item);

            if (!TryComp<ContainerManagerComponent>(item, out var manager))
                continue;

            foreach (var container in manager.Containers.Values)
            {
                foreach (var contained in container.ContainedEntities)
                    pending.Push(contained);
            }
        }
    }

    internal Dictionary<string, FixedPoint2>? GetRefundReagents(EntityUid product)
    {
        if (!TryComp<SolutionContainerManagerComponent>(product, out var manager))
            return null;

        var reagents = new Dictionary<string, FixedPoint2>();
        foreach (var (_, solution) in _solutionContainer.EnumerateSolutions((product, manager)))
        {
            foreach (var (reagent, quantity) in solution.Comp.Solution.Contents)
            {
                var id = reagent.Prototype;
                if (reagents.TryGetValue(id, out var existing))
                    reagents[id] = existing + quantity;
                else
                    reagents[id] = quantity;
            }
        }

        return reagents;
    }
}
