// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared.Chat;
using Content.Shared.Mind.Components;

namespace Content.Server._Arcane.Genetics.Abilities;

public sealed partial class MindMessagesSystem : EntitySystem
{
    [Dependency] private EntityQuery<MindMessagesComponent> _query = default!;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<MindContainerComponent, EntitySpokeEvent>(OnContainerSpoke);
    }

    private void OnContainerSpoke(EntityUid uid, MindContainerComponent component, EntitySpokeEvent args)
    {
        // relay event to the mind, other systems can use it too
        if (component.Mind is {} mind)
            AddMessage(EnsureComp<MindMessagesComponent>(mind), args.Message);
    }

    public void AddMessage(MindMessagesComponent comp, string message)
    {
        comp.Messages[comp.Index] = message;
        comp.Index++;
        comp.Index %= comp.Messages.Length;
    }

    public MindMessagesComponent? GetMessages(EntityUid? mind)
        => mind is { } && _query.TryComp(mind, out var comp)
            ? comp
            : null;

    /// <summary>
    /// Get one of the last messages for a mind, with 0 being the oldest.
    /// </summary>
    public string GetMessage(MindMessagesComponent comp, int i)
        => comp.Messages[(comp.Index + i) % comp.Messages.Length];
}
