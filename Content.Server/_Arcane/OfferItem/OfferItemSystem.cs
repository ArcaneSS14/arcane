using Content.Shared._Arcane.OfferItem;
using Content.Shared.Alert;
using Content.Shared.Hands;
using Content.Shared.Hands.Components;
using Content.Shared.Hands.EntitySystems;

namespace Content.Server._Arcane.OfferItem;

public sealed class OfferItemSystem : SharedOfferItemSystem
{
    [Dependency] private readonly SharedHandsSystem _hands = default!;
    [Dependency] private readonly AlertsSystem _alertsSystem = default!;

    private float _offerAcc = 0;
    private const float OfferAccMax = 3f;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<OfferItemComponent, EntityTerminatingEvent>(OnTerminating);
        SubscribeLocalEvent<OfferItemComponent, DidUnequipHandEvent>(OnUnequipped);
    }

    private void OnTerminating(Entity<OfferItemComponent> ent, ref EntityTerminatingEvent args)
    {
        if (ent.Comp.Target != null)
            UnOffer(ent, ent.Comp);
    }

    private void OnUnequipped(EntityUid uid, OfferItemComponent component, DidUnequipHandEvent args)
    {
        if (component.Item == args.Unequipped)
            UnOffer(uid, component);
    }

    public override void Update(float frameTime)
    {
        _offerAcc += frameTime;

        if (_offerAcc >= OfferAccMax)
            _offerAcc -= OfferAccMax;
        else
            return;

        var query = EntityQueryEnumerator<OfferItemComponent, HandsComponent>();
        while (query.MoveNext(out var uid, out var offerItem, out var hands))
        {
            if (_hands.GetActiveHand((uid, hands)) == null)
                continue;

            if (!offerItem.IsInReceiveMode)
            {
                _alertsSystem.ClearAlert(uid, OfferAlert);
                continue;
            }

            _alertsSystem.ShowAlert(uid, OfferAlert);
        }
    }
}
