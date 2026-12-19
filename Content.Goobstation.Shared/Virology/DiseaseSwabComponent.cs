using Robust.Shared.GameStates;

namespace Content.Goobstation.Shared.Virology;

[RegisterComponent, NetworkedComponent] // Arcane-Edit
public sealed partial class DiseaseSwabComponent : Component
{
    /// <summary>
    /// EntityUid of the sampled disease.
    /// </summary>
    [ViewVariables] // Arcane-Edit
    public EntityUid? DiseaseUid;
}
