namespace Content.Shared._DV.Holosign;

[RegisterComponent, Access(typeof(ChargeHolosignSystem))]
public sealed partial class ChargeHolosignOwnedSignComponent : Component
{
    public EntityUid? Projector;
}
