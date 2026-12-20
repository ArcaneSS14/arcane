// SPDX-License-Identifier: AGPL-3.0-or-later

using Robust.Shared.Utility;

namespace Content.Shared._Arcane.Genetics.Mutations;

public sealed class ComponentMutationSystem : EntitySystem
{
    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<ComponentMutationComponent, MutationAddedEvent>(OnAdded);
        SubscribeLocalEvent<ComponentMutationComponent, MutationRemovedEvent>(OnRemoved);
    }

    private void OnAdded(Entity<ComponentMutationComponent> ent, ref MutationAddedEvent args)
    {
        var target = args.Target.Owner;
        if (ent.Comp.Added is { } added)
        {
            foreach (var (name, entry) in added)
            {
                if (!EntityManager.HasComponent(target, Factory.GetRegistration(name)))
                    ent.Comp.Granted[name] = entry;
            }

            EntityManager.AddComponents(target, ent.Comp.Granted, removeExisting: false);
        }

        if (ent.Comp.Removed is { } removed)
        {
            foreach (var (name, entry) in removed)
            {
                if (EntityManager.HasComponent(target, Factory.GetRegistration(name)))
                    ent.Comp.Suppressed[name] = entry;
            }

            EntityManager.RemoveComponents(target, ent.Comp.Suppressed);
        }
    }

    private void OnRemoved(Entity<ComponentMutationComponent> ent, ref MutationRemovedEvent args)
    {
        EntityManager.RemoveComponents(args.Target, ent.Comp.Granted);
        EntityManager.AddComponents(args.Target, ent.Comp.Suppressed, removeExisting: false);
        ent.Comp.Granted.Clear();
        ent.Comp.Suppressed.Clear();
    }
}
