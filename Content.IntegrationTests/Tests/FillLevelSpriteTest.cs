// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq;
using Content.Shared.Chemistry;
using Content.Shared.Chemistry.Components;
using Content.Shared.Item;
using Content.Shared.Prototypes;
using Robust.Client.GameObjects;
using Robust.Client.ResourceManagement;
using Robust.Shared.GameObjects;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.IntegrationTests.Tests;

/// <summary>
/// Tests to see if any entity prototypes specify solution fill level sprites that don't exist.
/// </summary>
[TestFixture]
public sealed class FillLevelSpriteTest
{
    private static readonly string[] HandStateNames = ["left", "right"];
    private static readonly string[] EquipStateNames = ["back", "suitstorage"];

    [Test]
    public async Task FillLevelSpritesExist()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true });
        var client = pair.Client;
        var protoMan = client.ResolveDependency<IPrototypeManager>();
        var componentFactory = client.ResolveDependency<IComponentFactory>();
        var entMan = client.ResolveDependency<IEntityManager>();
        var spriteSystem = client.System<SpriteSystem>();
        var resourceCache = client.ResolveDependency<IResourceCache>();

        await client.WaitAssertion(() =>
        {
            var protos = protoMan.EnumeratePrototypes<EntityPrototype>()
                .Where(p => !p.Abstract)
                .Where(p => !pair.IsTestPrototype(p))
                .Where(p => p.TryGetComponent<SolutionContainerVisualsComponent>(out _, componentFactory))
                .OrderBy(p => p.ID)
                .ToList();

            Assert.Multiple(() =>
            {
                foreach (var proto in protos)
                {
                    Assert.That(proto.TryGetComponent<SolutionContainerVisualsComponent>(out var visuals, componentFactory));
                    if (!proto.HasComponent<SpriteComponent>(componentFactory))
                    {
                        Assert.Fail($"{proto.ID} has SolutionContainerVisualsComponent but no SpriteComponent.");
                        continue;
                    }
                    if (!proto.HasComponent<AppearanceComponent>(componentFactory))
                    {
                        Assert.Fail(@$"{proto.ID} has SolutionContainerVisualsComponent but no AppearanceComponent.");
                    }

                    // The engine resolves BaseRSI when the sprite component initializes, not on the prototype.
                    var entity = entMan.Spawn(proto.ID);
                    var sprite = entMan.GetComponent<SpriteComponent>(entity);

                    // Test base sprite fills
                    if (!string.IsNullOrEmpty(visuals.FillBaseName) && visuals.MaxFillLevels > 0)
                    {
                        if (!spriteSystem.LayerMapTryGet(entity, SolutionContainerLayers.Fill, out var fillLayerId, false))
                        {
                            Assert.Fail(@$"{proto.ID} has SolutionContainerVisualsComponent but no fill layer map.");
                            continue;
                        }
                        if (!spriteSystem.TryGetLayer(entity, fillLayerId, out var fillLayer, false))
                        {
                            Assert.Fail(@$"{proto.ID} somehow lost a layer.");
                            continue;
                        }
                        if (fillLayer.ActualRsi is not { } rsi)
                        {
                            Assert.Fail($"{proto.ID} has no RSI for its fill layer.");
                            continue;
                        }

                        for (var i = 1; i <= visuals.MaxFillLevels; i++)
                        {
                            var state = $"{visuals.FillBaseName}{i}";
                            Assert.That(rsi.TryGetState(state, out _), @$"{proto.ID} has SolutionContainerVisualsComponent with
                                MaxFillLevels = {visuals.MaxFillLevels}, but {rsi.Path} doesn't have state {state}!");
                        }
                    }

                    // Test inhand sprite fills
                    if (!string.IsNullOrEmpty(visuals.InHandsFillBaseName) && visuals.InHandsMaxFillLevels > 0)
                    {
                        // Match HandsSystem: prefer Item.RsiPath, then fall back to Sprite.BaseRSI.
                        if (!proto.TryGetComponent<ItemComponent>(out var item, componentFactory))
                        {
                            Assert.Fail($"{proto.ID} has in-hand fill levels but no ItemComponent.");
                            continue;
                        }

                        var rsi = sprite.BaseRSI;
                        if (item.RsiPath is { } path)
                        {
                            if (!resourceCache.TryGetResource(SpriteSystem.TextureRoot / new ResPath(path), out RSIResource? resource))
                            {
                                Assert.Fail($"{proto.ID} has an invalid in-hand fill RSI: {path}.");
                                continue;
                            }

                            rsi = resource.RSI;
                        }

                        if (rsi == null)
                        {
                            Assert.Fail($"{proto.ID} has no RSI for its in-hand fill states.");
                            continue;
                        }

                        var prefix = item.HeldPrefix == null ? "inhand-" : $"{item.HeldPrefix}-inhand-";
                        for (var i = 1; i <= visuals.InHandsMaxFillLevels; i++)
                        {
                            foreach (var handname in HandStateNames)
                            {
                                var state = $"{prefix}{handname}{visuals.InHandsFillBaseName}{i}";
                                Assert.That(rsi.TryGetState(state, out _), @$"{proto.ID} has SolutionContainerVisualsComponent with
                                    InHandsMaxFillLevels = {visuals.InHandsMaxFillLevels}, but {rsi.Path} doesn't have state {state}!");
                            }
                        }
                    }

                    // Test equipped sprite fills
                    if (!string.IsNullOrEmpty(visuals.EquippedFillBaseName) && visuals.EquippedMaxFillLevels > 0)
                    {
                        if (sprite.BaseRSI is not { } rsi)
                        {
                            Assert.Fail($"{proto.ID} has no RSI for its equipped fill states.");
                            continue;
                        }

                        for (var i = 1; i <= visuals.EquippedMaxFillLevels; i++)
                        {
                            foreach (var equipName in EquipStateNames)
                            {
                                var state = $"equipped-{equipName}{visuals.EquippedFillBaseName}{i}";
                                Assert.That(rsi.TryGetState(state, out _), @$"{proto.ID} has SolutionContainerVisualsComponent with
                                    EquippedMaxFillLevels = {visuals.EquippedMaxFillLevels}, but {rsi.Path} doesn't have state {state}!");
                            }
                        }
                    }
                }
            });
        });

        await pair.CleanReturnAsync();
    }
}