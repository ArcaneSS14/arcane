// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq;
using Content.Goobstation.Common.Body;
using Content.Shared._Arcane.Genetics.Mutations;
using Content.Shared.Body.Part;
using Content.Shared.Body.Systems;
using Robust.Shared.Containers;

namespace Content.Server._Arcane.Genetics.Abilities;

[RegisterComponent]
public sealed partial class HeadlessMutationComponent : Component
{
    public EntityUid? Head;
    public string? Slot;
    public readonly List<(EntityUid Organ, string Slot)> Transferred = new();
}

/// <summary>
/// Move functional organs to the chest and keep the original head in the mutation
/// so reversing it preserves species, markings and surgical changes.
/// </summary>
public sealed partial class HeadlessMutationSystem : EntitySystem
{
    [Dependency] private SharedBodySystem _body = default!;
    [Dependency] private SharedContainerSystem _containers = default!;

    private readonly HashSet<EntityUid> _movingBrain = new();

    [SubscribeLocalEvent]
    private void OnBrainRemoved(Entity<MutatableComponent> ent, ref BeforeBrainRemovedEvent args)
    {
        args.Blocked |= _movingBrain.Contains(ent);
    }

    [SubscribeLocalEvent]
    private void OnBrainAdded(Entity<MutatableComponent> ent, ref BeforeBrainAddedEvent args)
    {
        args.Blocked |= _movingBrain.Contains(ent);
    }

    [SubscribeLocalEvent]
    private void OnAdded(Entity<HeadlessMutationComponent> ent, ref MutationAddedEvent args)
    {
        var target = args.Target.Owner;
        var (head, part) = _body.GetBodyChildrenOfType(target, BodyPartType.Head).FirstOrDefault();
        if (part == null || _body.GetParentPartAndSlotOrNull(head) is not { } parent)
            return;

        var organs = _body.GetPartOrgans(head, part).ToArray();
        if (!organs.Any(pair => pair.Component.SlotId == "brain"))
            return;

        var storage = _containers.EnsureContainer<ContainerSlot>(ent.Owner, "retracted-head");
        _movingBrain.Add(target);
        try
        {
            foreach (var (uid, organ) in organs)
            {
                var slot = organ.SlotId;
                if (string.IsNullOrEmpty(slot))
                    continue;

                if (!_body.TryCreateOrganSlot(parent.Parent, slot, out _) ||
                    !_body.InsertOrgan(parent.Parent, uid, slot))
                {
                    RestoreOrgans(ent, head);
                    return;
                }

                ent.Comp.Transferred.Add((uid, slot));
            }

            if (!_body.TryDetachPart(head, part))
            {
                RestoreOrgans(ent, head);
                return;
            }

            if (!_containers.Insert(head, storage))
            {
                _body.AttachPart(parent.Parent, parent.Slot, head);
                RestoreOrgans(ent, head);
                return;
            }

            ent.Comp.Head = head;
            ent.Comp.Slot = parent.Slot;
        }
        finally
        {
            _movingBrain.Remove(target);
        }
    }

    [SubscribeLocalEvent]
    private void OnRemoved(Entity<HeadlessMutationComponent> ent, ref MutationRemovedEvent args)
    {
        var target = args.Target.Owner;
        if (ent.Comp.Head is not { } head || ent.Comp.Slot is not { } slot ||
            !_body.TryGetRootPart(target, out var chest) || !_body.AttachPart(chest.Value.Owner, slot, head))
            return;

        _movingBrain.Add(target);
        try
        {
            RestoreOrgans(ent, head);
            ent.Comp.Head = null;
            ent.Comp.Slot = null;
        }
        finally
        {
            _movingBrain.Remove(target);
        }
    }

    private void RestoreOrgans(Entity<HeadlessMutationComponent> ent, EntityUid head)
    {
        foreach (var (organ, slot) in ent.Comp.Transferred)
        {
            if (!TerminatingOrDeleted(organ))
                _body.InsertOrgan(head, organ, slot);
        }

        ent.Comp.Transferred.Clear();
    }
}
