// SPDX-License-Identifier: AGPL-3.0-or-later

using Robust.Shared.Utility;
using Content.Shared.Body.Systems;
using Content.Shared._Arcane.Actions;
using Content.Shared.Polymorph;
using Content.Server.Polymorph.Systems;
using Content.Shared.Popups;
using Content.Shared.Throwing;

namespace Content.Server._Arcane.Actions;

public sealed partial class ShootOrganActionSystem : EntitySystem
{
    [Dependency] private SharedBodySystem _body = default!;
    [Dependency] private PolymorphSystem _polymorph = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private ThrowingSystem _throwing = default!;

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<ShootOrganActionComponent, ShootOrganActionEvent>(OnShootOrganAction);
    }

    private void OnShootOrganAction(Entity<ShootOrganActionComponent> ent, ref ShootOrganActionEvent args)
    {
        args.Handled = true;

        var user = args.Performer;
        if (RemoveOrgan(ent, user) is not {} organ)
        {
            _popup.PopupEntity(Loc.GetString("MutationTongueSpike-popup-no-organ", ("organ", ent.Comp.Organ)), user, user);
            return;
        }

        // polymorph isn't predicted so this returns false on client
        if (_polymorph.PolymorphEntity(organ, ent.Comp.Polymorph) is not {} projectile)
            return;

        // used by chemspike
        var projComp = EnsureComp<ActionProjectileComponent>(projectile);
        projComp.Container = args.Action.Comp.Container;
        Dirty(projectile, projComp);

        _throwing.TryThrow(projectile, coordinates: args.Target, user: user); // TODO: remove if polymorph gets predicted
    }

    private EntityUid? RemoveOrgan(Entity<ShootOrganActionComponent> ent, EntityUid user)
    {
        foreach (var (uid, organ) in _body.GetBodyOrgans(user))
        {
            if (organ.SlotId == ent.Comp.Organ && _body.RemoveOrgan(uid, organ))
                return uid;
        }

        return null;
    }
}
