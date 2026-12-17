// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq;
using Content.Goobstation.Maths.FixedPoint;
using Content.Goobstation.Shared.Autosurgeon;
using Content.Goobstation.Shared.MantisBlades;
using Content.Goobstation.Shared.SmartLinkImplant;
using Content.Server.Traitor.Uplink;
using Content.Shared._Arcane.Store.Components;
using Content.Shared._Goobstation.Wizard.Refund;
using Content.Shared.Body.Part;
using Content.Shared.Body.Systems;
using Content.Shared.Chemistry.Components;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Inventory;
using Content.Shared.Mind;
using Content.Shared.Power.EntitySystems;
using Content.Shared.Store;
using Content.Shared.Store.Components;
using Content.Shared.StoreDiscount.Components;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Random;

namespace Content.IntegrationTests.Tests;

[TestFixture]
public sealed class StoreTests
{

    [TestPrototypes]
    private const string Prototypes = @"
- type: entity
  name: InventoryPdaDummy
  id: InventoryPdaDummy
  parent: BasePDA
  components:
  - type: Clothing
    QuickEquip: false
    slots:
    - idcard
  - type: Pda

- type: listing
  id: ArcaneTestRefundSupplies
  productEntity: ArcaneTestRefundSuppliesBox
  cost:
    Telecrystal: 9
  categories:
  - UplinkPointless

- type: entity
  parent: BoxCardboard
  id: ArcaneTestRefundSuppliesBox
  components:
  - type: EntityTableContainerFill
    containers:
      storagebase:
        !type:AllSelector
        children:
        - id: FlashlightLantern
        - id: DrinkWaterBottleFull
";
    [Test]
    public async Task StoreDiscountAndRefund()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;

        var testMap = await pair.CreateTestMap();
        await server.WaitIdleAsync();

        var serverRandom = server.ResolveDependency<IRobustRandom>();
        serverRandom.SetSeed(534);

        var entManager = server.ResolveDependency<IEntityManager>();

        var mapSystem = server.System<SharedMapSystem>();
        var prototypeManager = server.ProtoMan;

        Assert.That(mapSystem.IsInitialized(testMap.MapId));


        EntityUid human = default;
        EntityUid uniform = default;
        EntityUid pda = default;

        var uplinkSystem = entManager.System<UplinkSystem>();

        var listingPrototypes = prototypeManager.EnumeratePrototypes<ListingPrototype>()
                                                .ToArray();

        var coordinates = testMap.GridCoords;
        await server.WaitAssertion(() =>
        {
            var invSystem = entManager.System<InventorySystem>();
            var mindSystem = entManager.System<SharedMindSystem>();

            human = entManager.SpawnEntity("HumanUniformDummy", coordinates);
            uniform = entManager.SpawnEntity("UniformDummy", coordinates);
            pda = entManager.SpawnEntity("InventoryPdaDummy", coordinates);

            Assert.That(invSystem.TryEquip(human, uniform, "jumpsuit"));
            Assert.That(invSystem.TryEquip(human, pda, "id"));

            var mind = mindSystem.CreateMind(null);
            mindSystem.TransferTo(mind, human, mind: mind);

            // <Trauma>
            FixedPoint2 originalBalance = 1000; // It is so high to prevent this test from choosing listing that the store is unable to buy
            uplinkSystem.AddUplink(human, originalBalance, null, out _, out _, pda, true);
            // </Trauma>

            var storeComponent = entManager.GetComponent<StoreComponent>(pda);
            var discountComponent = entManager.GetComponent<StoreDiscountComponent>(pda);
            Assert.That(
                discountComponent.Discounts,
                Has.Exactly(8).Items,
                $"After applying discount total discounted items count was expected to be '8' "
                + $"but was actually {discountComponent.Discounts.Count}- this can be due to discount "
                + $"categories settings (maxItems, weight) not being realistically set, or default "
                + $"discounted count being changed from '8' in StoreDiscountSystem.InitializeDiscounts."
            );
            var discountedListingItems = storeComponent.FullListingsCatalog
                                                       .Where(x => x.IsCostModified)
                                                       .OrderBy(x => x.ID)
                                                       .ToArray();
            Assert.That(discountComponent.Discounts
                                         .Select(x => x.ListingId.Id),
                Is.EquivalentTo(discountedListingItems.Select(x => x.ID)),
                $"{nameof(StoreComponent)}.{nameof(StoreComponent.FullListingsCatalog)} does not contain all "
                + $"items that are marked as discounted, or they don't have flag '{nameof(ListingDataWithCostModifiers.IsCostModified)}'"
                + $"flag as 'true'. This marks the fact that cost modifier of discount is not applied properly!"
            );

            // The storeComponent returns discounted items with conditions randomly, so we remove these to sanitize the data.
            foreach (var discountedItem in discountedListingItems)
            {
                discountedItem.Conditions = null;
            }

            // Refund action requests re-generation of listing items so we will be re-acquiring items from component a lot of times.
            var itemIds = discountedListingItems.Select(x => x.ID);
            foreach (var itemId in itemIds)
            {
                Assert.Multiple(() =>
                {
                    storeComponent.RefundAllowed = true;

                    var discountedListingItem = storeComponent.FullListingsCatalog.First(x => x.ID == itemId);
                    var plainDiscountedCost = discountedListingItem.Cost[UplinkSystem.TelecrystalCurrencyPrototype];

                    var prototype = listingPrototypes.First(x => x.ID == discountedListingItem.ID);

                    var prototypeCost = prototype.Cost[UplinkSystem.TelecrystalCurrencyPrototype];
                    var discountDownTo = prototype.DiscountDownTo[UplinkSystem.TelecrystalCurrencyPrototype];
                    Assert.That(plainDiscountedCost.Value, Is.GreaterThanOrEqualTo(discountDownTo.Value), "Expected discounted cost to be greater then DiscountDownTo value.");
                    Assert.That(plainDiscountedCost.Value, Is.LessThan(prototypeCost.Value), "Expected discounted cost to be lower then prototype cost.");


                    var buyMsg = new StoreBuyListingMessage(discountedListingItem.ID){Actor = human};
                    server.EntMan.EventBus.RaiseLocalEvent(pda, buyMsg);

                    var newBalance = storeComponent.Balance[UplinkSystem.TelecrystalCurrencyPrototype];
                    Assert.That(newBalance.Value, Is.EqualTo((originalBalance - plainDiscountedCost).Value), "Expected to have balance reduced by discounted cost");
                    Assert.That(
                        discountedListingItem.IsCostModified,
                        Is.False,
                        $"Expected item cost to not be modified after Buying discounted item."
                    );
                    var costAfterBuy = discountedListingItem.Cost[UplinkSystem.TelecrystalCurrencyPrototype];
                    Assert.That(costAfterBuy.Value, Is.EqualTo(prototypeCost.Value), "Expected cost after discount refund to be equal to prototype cost.");

                    var refundMsg = new StoreRefundAllListingsMessage { Actor = human }; // Trauma
                    server.EntMan.EventBus.RaiseLocalEvent(pda, refundMsg);

                    // get refreshed item after refund re-generated items
                    discountedListingItem = storeComponent.FullListingsCatalog.First(x => x.ID == itemId);

                    // The storeComponent can give a discounted item a condition at random, so we remove it to sanitize the data.
                    discountedListingItem.Conditions = null;

                    var afterRefundBalance = storeComponent.Balance[UplinkSystem.TelecrystalCurrencyPrototype];
                    Assert.That(afterRefundBalance.Value, Is.EqualTo(originalBalance.Value), "Expected refund to return all discounted cost value.");
                    Assert.That(
                        discountComponent.Discounts.First(x => x.ListingId == discountedListingItem.ID).Count,
                        Is.EqualTo(0),
                        "Discounted count should still be zero even after refund."
                    );

                    Assert.That(
                        discountedListingItem.IsCostModified,
                        Is.False,
                        $"Expected item cost to not be modified after Buying discounted item (even after refund was done)."
                    );
                    var costAfterRefund = discountedListingItem.Cost[UplinkSystem.TelecrystalCurrencyPrototype];
                    Assert.That(costAfterRefund.Value, Is.EqualTo(prototypeCost.Value), "Expected cost after discount refund to be equal to prototype cost.");
                });
            }

        });

        await pair.CleanReturnAsync();
    }
    [TestCase("UplinkAutosurgeonRightMantisBlade", false, false)]
    [TestCase("UplinkAutosurgeonSmartLink", false, true)]
    [TestCase("UplinkAutosurgeonSmartLink", true, true)]
    public async Task AutosurgeonRefundTracksInstalledParts(string listing, bool removeRightArm, bool removeLeftArm)
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entities = server.EntMan;
        var map = await pair.CreateTestMap();
        var hands = server.System<SharedHandsSystem>();
        var body = server.System<SharedBodySystem>();
        var interaction = server.System<SharedInteractionSystem>();
        var installed = !removeRightArm;
        EntityUid buyer = default;
        EntityUid patient = default;
        EntityUid uplink = default;
        EntityUid device = default;

        await server.WaitAssertion(() =>
        {
            buyer = entities.SpawnAttachedTo("MobHuman", map.GridCoords);
            patient = entities.SpawnAttachedTo("MobHuman", map.GridCoords);
            uplink = CreateRefundUplink(entities, buyer, map.GridCoords);

            entities.EventBus.RaiseLocalEvent(uplink, new StoreBuyListingMessage(listing) { Actor = buyer });
            Assert.That(hands.TryGetActiveItem(buyer, out var item), Is.True);
            device = item!.Value;
            Assert.That(entities.GetComponent<UplinkRefundableComponent>(device).OriginalUplink, Is.EqualTo(uplink));
            Assert.That(hands.TryDrop(buyer, device), Is.True);

            if (entities.TryGetComponent<AutoSurgeonComponent>(device, out var single))
                single.DoAfterTime = TimeSpan.FromSeconds(0.1);
            else
                entities.GetComponent<AutoSurgeonMultipleComponent>(device).DoAfterTime = TimeSpan.FromSeconds(0.1);

            if (removeLeftArm)
            {
                var left = body.GetBodyChildrenOfType(patient, BodyPartType.Arm, symmetry: BodyPartSymmetry.Left).Single();
                Assert.That(body.TryDetachPart(left.Id), Is.True);
            }

            if (removeRightArm)
            {
                var right = body.GetBodyChildrenOfType(patient, BodyPartType.Arm, symmetry: BodyPartSymmetry.Right).Single();
                Assert.That(body.TryDetachPart(right.Id), Is.True);
            }

            Assert.That(interaction.InteractionActivate(patient, device), Is.True);
        });

        await pair.RunTicksSync(20);
        await server.WaitAssertion(() =>
        {
            var paidBalance = entities.GetComponent<StoreComponent>(uplink).Balance;
            var refund = entities.GetComponent<UplinkRefundableComponent>(device);
            Assert.That(refund.RefundAmount, Is.GreaterThan(FixedPoint2.Zero));
            var expected = paidBalance[refund.Currency] + (installed ? FixedPoint2.Zero : refund.RefundAmount);

            var used = entities.TryGetComponent<AutoSurgeonComponent>(device, out var single)
                ? single.Used
                : entities.GetComponent<AutoSurgeonMultipleComponent>(device).Used;
            var implanted = body.GetBodyChildrenOfType(patient, BodyPartType.Arm)
                .Any(part => entities.HasComponent<MantisBladeArmComponent>(part.Id)) ||
                body.GetBodyChildrenOfType(patient, BodyPartType.Hand)
                    .Any(part => entities.HasComponent<SmartLinkArmComponent>(part.Id));

            Assert.That(implanted, Is.EqualTo(installed));
            Assert.That(used, Is.EqualTo(installed));
            Assert.That(hands.TryPickup(buyer, device), Is.True);
            Assert.That(hands.TryGetActiveItem(buyer, out var held) && held == device, Is.True);
            interaction.InteractUsing(buyer, device, uplink, map.GridCoords);
            Assert.That(paidBalance[refund.Currency], Is.EqualTo(expected));
        });

        await pair.CleanReturnAsync();
    }
    [Test]
    public async Task RefilledUplinkSuppliesCannotBeRefunded()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var entities = server.EntMan;
        var map = await pair.CreateTestMap();
        var hands = server.System<SharedHandsSystem>();
        var interaction = server.System<SharedInteractionSystem>();
        var batteries = server.System<SharedBatterySystem>();
        var solutions = server.System<SharedSolutionContainerSystem>();

        await server.WaitAssertion(() =>
        {
            foreach (var (drainBattery, drainSolution) in new[] { (false, false), (true, false), (false, true) })
            {
                var buyer = entities.SpawnAttachedTo("MobHuman", map.GridCoords);
                var uplink = CreateRefundUplink(entities, buyer, map.GridCoords);
                entities.EventBus.RaiseLocalEvent(uplink,
                    new StoreBuyListingMessage("ArcaneTestRefundSupplies") { Actor = buyer });
                Assert.That(hands.TryGetActiveItem(buyer, out var item), Is.True);

                var device = item!.Value;
                var refund = entities.GetComponent<UplinkRefundableComponent>(device);
                var balance = entities.GetComponent<StoreComponent>(uplink).Balance;
                Assert.That(refund.RefundAmount, Is.GreaterThan(FixedPoint2.Zero));
                var expected = balance[refund.Currency] +
                               (drainBattery || drainSolution ? FixedPoint2.Zero : refund.RefundAmount);

                if (drainBattery)
                {
                    var cell = refund.OriginalCharge.Keys.Single();
                    var charge = batteries.GetCharge(cell);
                    Assert.That(charge, Is.Positive);
                    Assert.That(batteries.TryUseCharge(cell, charge / 2), Is.True);
                    batteries.SetCharge(cell, charge);
                    Assert.That(batteries.GetCharge(cell), Is.EqualTo(charge));
                }

                if (drainSolution)
                {
                    var water = refund.OriginalSolutions.Keys.Select(uid =>
                        new Entity<SolutionComponent>(uid, entities.GetComponent<SolutionComponent>(uid)))
                        .Single(entry => entry.Comp.Solution.GetTotalPrototypeQuantity("Water") > FixedPoint2.Zero);
                    Assert.That(solutions.RemoveReagent(water, "Water", 1), Is.EqualTo((FixedPoint2) 1));
                    Assert.That(solutions.TryAddReagent(water, "Water", 1, out var restored), Is.True);
                    Assert.That(restored, Is.EqualTo((FixedPoint2) 1));
                }

                interaction.InteractUsing(buyer, device, uplink, map.GridCoords);
                Assert.That(balance[refund.Currency], Is.EqualTo(expected),
                    $"Affecting battery: {drainBattery}; affecting solution: {drainSolution}.");
            }
        });

        await pair.CleanReturnAsync();
    }

    private static EntityUid CreateRefundUplink(IEntityManager entities, EntityUid buyer, EntityCoordinates coordinates)
    {
        var uplink = entities.SpawnAttachedTo("InventoryPdaDummy", coordinates);
        var minds = entities.System<SharedMindSystem>();
        var mind = minds.CreateMind(null);
        minds.TransferTo(mind, buyer, mind: mind);
        Assert.That(entities.System<UplinkSystem>().AddUplink(buyer, 100, null, out _, out _, uplink), Is.True);
        return uplink;
    }
}
