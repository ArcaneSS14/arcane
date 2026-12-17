namespace Content.Shared._Arcane.Store.Components;

/// <summary>
/// Links a supplied battery or solution to the purchase whose refund it affects.
/// </summary>
[RegisterComponent]
public sealed partial class UplinkRefundUsageComponent : Component
{
    /// <summary>
    /// Purchased item that holds the refund receipt.
    /// </summary>
    [DataField]
    public EntityUid Product;
}
