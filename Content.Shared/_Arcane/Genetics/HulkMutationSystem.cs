using Robust.Shared.Prototypes;
using Robust.Shared.Utility;
using Content.Shared.Mech.EntitySystems;
using Content.Shared.Popups;
using Content.Shared.Weapons.Ranged.Events;
using Content.Shared._Arcane.Genetics.Mutations;

namespace Content.Shared._Arcane.Genetics;

public sealed partial class HulkMutationSystem : EntitySystem
{
    private static readonly EntProtoId<MutationComponent> HulkMutation = "MutationHulk";

    [Dependency] private MutationSystem _mutation = default!;
    [Dependency] private SharedPopupSystem _popup = default!;

    public override void Initialize()
    {
        SubscribeLocalEvent<MutatableComponent, ShotAttemptedEvent>(OnShotAttempt);
        SubscribeLocalEvent<MutatableComponent, MechPilotRelayedEvent<ShotAttemptedEvent>>(OnMechShotAttempt);
    }

    private void OnMechShotAttempt(Entity<MutatableComponent> ent, ref MechPilotRelayedEvent<ShotAttemptedEvent> args) =>
        OnShotAttempt(ent, ref args.Args);

    private void OnShotAttempt(Entity<MutatableComponent> ent, ref ShotAttemptedEvent args)
    {
        if (args.Cancelled || !_mutation.HasMutation(ent.AsNullable(), HulkMutation))
            return;

        args.Cancel();
        _popup.PopupEntity(Loc.GetString("gun-disabled"), ent.Owner, ent.Owner);
    }
}
