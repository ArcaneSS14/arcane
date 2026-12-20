// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq;
using Content.Shared._Arcane.Genetics.Mutations;
using Content.Shared.Body.Organ;
using Content.Shared.Body.Part;
using Content.Shared.Body.Systems;
using Robust.Shared.Prototypes;

namespace Content.Server._Arcane.Genetics.Abilities;

[RegisterComponent]
public sealed partial class TongueSpikeMutationComponent : Component
{
    [DataField]
    public EntProtoId<OrganComponent> Tongue = "OrganGeneticTongue";

    public EntityUid? GrownTongue;
}

/// <summary>
/// Most Arcane body prototypes do not have a physical tongue. Supply one for
/// this mutation without replacing a tongue installed through surgery.
/// </summary>
public sealed partial class TongueSpikeMutationSystem : EntitySystem
{
    [Dependency] private SharedBodySystem _body = default!;

    [SubscribeLocalEvent]
    private void OnAdded(Entity<TongueSpikeMutationComponent> ent, ref MutationAddedEvent args)
    {
        if (_body.GetBodyOrgans(args.Target).Any(pair => pair.Component.SlotId == "tongue"))
            return;

        var (head, part) = _body.GetBodyChildrenOfType(args.Target, BodyPartType.Head).FirstOrDefault();
        if (part == null || !_body.TryCreateOrganSlot(head, "tongue", out _, part))
            return;

        var tongue = Spawn(ent.Comp.Tongue, Transform(head).Coordinates);
        if (!_body.InsertOrgan(head, tongue, "tongue", part))
        {
            QueueDel(tongue);
            return;
        }

        ent.Comp.GrownTongue = tongue;
    }

    [SubscribeLocalEvent]
    private void OnRemoved(Entity<TongueSpikeMutationComponent> ent, ref MutationRemovedEvent args)
    {
        if (ent.Comp.GrownTongue is { } tongue && TryComp<OrganComponent>(tongue, out var organ) &&
            organ.Body == args.Target.Owner)
            QueueDel(tongue);

        ent.Comp.GrownTongue = null;
    }
}
