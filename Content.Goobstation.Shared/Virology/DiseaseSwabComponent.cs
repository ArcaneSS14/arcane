using Robust.Shared.GameStates;

namespace Content.Goobstation.Shared.Virology;

[RegisterComponent, NetworkedComponent]
public sealed partial class DiseaseSwabComponent : Component
{
    /// <summary>
    /// EntityUid of the sampled disease.
    /// </summary>
    [ViewVariables]
    public EntityUid? DiseaseUid;
}
