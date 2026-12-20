// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Server.Ghost.Roles.Components;
using Content.Shared.ActionBlocker;
using Content.Shared.Interaction;
using Content.Shared.Popups;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Map;

namespace Content.Server._Arcane.GuardShepherd;

public sealed class GuardShepherdWhistleSystem : EntitySystem
{
    [Dependency] private readonly ActionBlockerSystem _actionBlocker = default!;
    [Dependency] private readonly SharedAudioSystem _audio = default!;
    [Dependency] private readonly SharedPopupSystem _popup = default!;

    public override void Initialize()
    {
        SubscribeLocalEvent<GuardShepherdWhistleComponent, ActivateInWorldEvent>(OnActivate);
    }

    private void OnActivate(Entity<GuardShepherdWhistleComponent> ent, ref ActivateInWorldEvent args)
    {
        if (args.Handled)
            return;

        if (args.Complex)
            TryBlow(ent.AsNullable(), args.User);

        args.Handled = true;
    }

    public bool TryBlow(Entity<GuardShepherdWhistleComponent?> ent, EntityUid user)
    {
        if (!Resolve(ent, ref ent.Comp) || !CanBlow(ent.Owner, user))
            return false;

        EntityManager.AddComponents(ent.Owner, ent.Comp.RoleComponents, removeExisting: false);
        _audio.PlayPvs(ent.Comp.Sound, user);
        _popup.PopupEntity(Loc.GetString(ent.Comp.Popup), user, user);
        return true;
    }

    private bool CanBlow(EntityUid whistle, EntityUid user)
    {
        return !HasComp<GhostRoleComponent>(whistle)
            && Transform(whistle).MapID != MapId.Nullspace
            && _actionBlocker.CanInteract(user, whistle);
    }
}
