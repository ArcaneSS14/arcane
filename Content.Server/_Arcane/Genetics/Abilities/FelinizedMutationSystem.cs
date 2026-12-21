// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq;
using Content.Server.Body.Components;
using Content.Server.Humanoid;
using Content.Shared._Arcane.Genetics.Mutations;
using Content.Shared.Body.Systems;
using Content.Shared.Humanoid;

namespace Content.Server._Arcane.Genetics.Abilities;

[RegisterComponent]
public sealed partial class FelinizedMutationComponent : Component
{
    public readonly List<string> AddedMarkings = new();
    public readonly HashSet<EntityUid> ChangedOrgans = new();
}

/// <summary>
/// Arcane represents feline ears and tails as markings, like cosmetic surgery.
/// Keep native felinids and organs with a pre-existing animal metabolism intact.
/// </summary>
public sealed partial class FelinizedMutationSystem : EntitySystem
{
    [Dependency] private HumanoidAppearanceSystem _appearance = default!;
    [Dependency] private SharedBodySystem _body = default!;

    [SubscribeLocalEvent]
    private void OnAdded(Entity<FelinizedMutationComponent> ent, ref MutationAddedEvent args)
    {
        if (!TryComp<HumanoidAppearanceComponent>(args.Target, out var appearance) || appearance.Species == "Felinid")
            return;

        foreach (var id in new[] { "FelinidEarsBasic", "FelinidTailBasic" })
        {
            if (appearance.MarkingSet.Markings.Values.Any(list => list.Any(marking => marking.MarkingId == id)))
                continue;

            _appearance.AddMarking(args.Target, id, forced: true);
            ent.Comp.AddedMarkings.Add(id);
        }

        foreach (var (uid, _) in _body.GetBodyOrgans(args.Target))
        {
            if (!TryComp<MetabolizerComponent>(uid, out var organ) ||
                organ.MetabolizerTypes is not { } types || types.Contains("Animal") || !types.Remove("Human"))
                continue;

            types.Add("Animal");
            ent.Comp.ChangedOrgans.Add(uid);
        }
    }

    [SubscribeLocalEvent]
    private void OnRemoved(Entity<FelinizedMutationComponent> ent, ref MutationRemovedEvent args)
    {
        foreach (var id in ent.Comp.AddedMarkings)
            _appearance.RemoveMarking(args.Target, id);

        foreach (var uid in ent.Comp.ChangedOrgans)
        {
            if (TryComp<MetabolizerComponent>(uid, out var organ) &&
                organ.MetabolizerTypes is { } types && types.Remove("Animal"))
                types.Add("Human");
        }

        ent.Comp.AddedMarkings.Clear();
        ent.Comp.ChangedOrgans.Clear();
    }
}
