using Robust.Shared.GameStates;
using Robust.Shared.Prototypes;

namespace Content.Shared._Arcane.TTS;

[RegisterComponent, NetworkedComponent]
public sealed partial class TTSComponent : Component
{
    [DataField("voice")]
    public ProtoId<TTSVoicePrototype>? VoicePrototype = "Gman";

    [DataField]
    public string? Effect;

    // Original speaker while a phone or radio temporarily relays their voice.
    public EntityUid? RelaySource;
}
