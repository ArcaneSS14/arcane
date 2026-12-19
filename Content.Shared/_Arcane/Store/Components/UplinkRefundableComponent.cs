using Content.Goobstation.Maths.FixedPoint;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.Store;
using Robust.Shared.Prototypes;

namespace Content.Shared._Arcane.Store.Components;

[RegisterComponent]
public sealed partial class UplinkRefundableComponent : Component
{
    [DataField]
    public EntityUid OriginalUplink;

    [DataField]
    public FixedPoint2 RefundAmount;

    [DataField]
    public bool IsUsed;

    [DataField]
    public ProtoId<CurrencyPrototype> Currency = "Telecrystal";

    [DataField]
    public List<string>? OriginalContainerPrototypes;

    /// <summary>
    /// Combined reagent quantities kept by the existing non-telecrystal refund path.
    /// </summary>
    [DataField]
    public Dictionary<string, FixedPoint2>? OriginalSolutionReagents;

    /// <summary>
    /// Original resource and implant entities inside the purchase, excluding the purchase itself.
    /// </summary>
    [DataField]
    public HashSet<EntityUid> OriginalTrackedContents = new();

    /// <summary>
    /// Reagent quantities and data in each solution supplied with the purchase.
    /// </summary>
    [DataField]
    public Dictionary<EntityUid, List<ReagentQuantity>> OriginalSolutions = new();

    /// <summary>
    /// Charge of each supplied battery at the time of sale.
    /// </summary>
    [DataField]
    public Dictionary<EntityUid, float> OriginalCharge = new();
}
