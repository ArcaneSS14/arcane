using Robust.Shared.GameStates;

namespace Content.Goobstation.Shared.Virology;

[RegisterComponent, NetworkedComponent] // Orion-Edit
public sealed partial class DiseaseSwabComponent : Component
{
    /// <summary>
    /// EntityUid of the sampled disease.
    /// </summary>
    [ViewVariables] // Orion-Edit
    public EntityUid? DiseaseUid;
}
