using Content.Shared._Arcane.DiscordRoles;
using Content.Shared.Humanoid;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;

namespace Content.Shared._Arcane.TTS;

/// <summary>
/// Prototype represent available TTS voices
/// </summary>
[Prototype("ttsVoice")]
// ReSharper disable once InconsistentNaming
public sealed partial class TTSVoicePrototype : IPrototype
{
    [IdDataField]
    public string ID { get; private set; } = default!;

    [DataField("name")]
    public string Name { get; private set; } = string.Empty;

    [DataField("sex", required: true)]
    public Sex Sex { get; private set; } = default!;

    [ViewVariables(VVAccess.ReadWrite)]
    [DataField("speaker", required: true)]
    public string Speaker { get; private set; } = string.Empty;

    /// <summary>
    /// Whether the voice is available "at round start" (In the character editor)
    /// </summary>
    [DataField("roundStart")]
    public bool RoundStart { get; private set; } = true;

    [DataField]
    public bool Sponsor { get; private set; }

    public bool CanUse(ISharedDiscordRoleManager roles, ICommonSession? session)
    {
        return !Sponsor || session != null && roles.HasRole(session, DiscordRole.SponsorTier3);
    }
}
