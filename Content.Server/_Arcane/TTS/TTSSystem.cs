using System.Threading;
using Content.Shared._Arcane.DiscordRoles;
using Content.Shared.Humanoid;
using System.Threading.Tasks;
using Content.Server._EinsteinEngines.Language;
using Content.Server.Chat.Systems;
using Content.Server.Radio.EntitySystems;
using Content.Shared._EinsteinEngines.Language;
using Content.Shared._EinsteinEngines.Language.Components;
using Content.Shared._Arcane.CVars;
using Content.Shared._Arcane.TTS;
using Content.Shared.Chat;
using Content.Shared.Examine;
using Content.Shared.GameTicking;
using Content.Shared.Ghost;
using Robust.Shared.Configuration;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;

namespace Content.Server._Arcane.TTS;

// ReSharper disable once InconsistentNaming
public sealed partial class TTSSystem : EntitySystem
{
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private IPrototypeManager _prototypeManager = default!;
    [Dependency] private TTSManager _ttsManager = default!;
    [Dependency] private SharedTransformSystem _xforms = default!;
    [Dependency] private LanguageSystem _language = default!;
    [Dependency] private ExamineSystemShared _examineSystem = default!;

    [Dependency] private readonly ISharedDiscordRoleManager _roles = default!;

    private const int MaxMessageChars = 300;
    private bool _isEnabled;


    public override void Initialize()
    {
        _cfg.OnValueChanged(ACVars.TTSEnabled, v => _isEnabled = v, true);

        SubscribeLocalEvent<TTSComponent, EntitySpokeEvent>(OnEntitySpoke, after: [typeof(RadioSystem), typeof(HeadsetSystem)]);

        SubscribeLocalEvent<TransformSpeechEvent>(OnTransformSpeech);
        SubscribeLocalEvent<RoundRestartCleanupEvent>(_ =>
        {
            _ttsManager.ResetCache();
            _pendingVoiceChange.Clear();
        });
        SubscribeLocalEvent<ActorComponent, TTSRadioPlayEvent>(OnTTSRadioPlayEvent);
        SubscribeLocalEvent<TTSAnnouncePlayEvent>(OnTTSAnnouncePlayEvent);
        SubscribeLocalEvent<PlayerDetachedEvent>(OnPlayerDetached);

        SubscribeNetworkEvent<RequestPreviewTTSEvent>(OnRequestPreviewTTS);

        SubscribeLocalEvent<TTSVoiceChangeOpenMenuEvent>(OnVoiceChangeMenu);
        SubscribeNetworkEvent<TTSVoiceChangeSelectedMessage>(OnVoiceChangeSelected);
    }

    // Check the current speaker on every use so changes of role or control take effect immediately.
    public string? GetSpeaker(EntityUid uid, TTSComponent component)
    {
        if (!_prototypeManager.TryIndex(component.VoicePrototype, out var voice))
            return null;

        var source = component.RelaySource ?? uid;
        if (!voice.Sponsor || voice.CanUse(_roles, CompOrNull<ActorComponent>(source)?.PlayerSession))
            return voice.Speaker;

        var fallback = TryComp<HumanoidAppearanceComponent>(source, out var humanoid)
            ? SharedHumanoidAppearanceSystem.DefaultSexVoice[humanoid.Sex]
            : SharedHumanoidAppearanceSystem.DefaultVoice;
        return _prototypeManager.Index<TTSVoicePrototype>(fallback).Speaker;
    }

    private void OnEntitySpoke(EntityUid uid, TTSComponent component, EntitySpokeEvent args)
    {
        if (!_isEnabled || args.Message.Length > MaxMessageChars)
            return;

        if (!args.Language.SpeechOverride.RequireSpeech)
            return;

        var speaker = GetSpeaker(uid, component);
        var effect = component.Effect;

        if (speaker == null)
            return;

        if (args.IsWhisper)
        {
            HandleWhisper(uid, args.Message, args.Language, speaker, effect);
            return;
        }

        HandleSay(uid, args.Message, args.Language, speaker, effect);
    }

    private void OnTTSRadioPlayEvent(EntityUid uid, ActorComponent comp, ref TTSRadioPlayEvent args)
    {
        if (!_isEnabled || args.Message.Length > MaxMessageChars)
            return;

        HandleReceiveRadio(Filter.SinglePlayer(comp.PlayerSession), args.Message, args.Voice, TTSEffects.RadioHeadset, args.Language, args.Frequency);
    }

    private void OnTTSAnnouncePlayEvent(ref TTSAnnouncePlayEvent args)
    {
        if (args.Sender is { } sender && TryComp<TTSComponent>(sender, out var ttsComponent) &&
            GetSpeaker(sender, ttsComponent) is { } voice)
        {
            var receivers = args.Receievers;
            var message = args.Message;
            Robust.Shared.Timing.Timer.Spawn(TimeSpan.FromSeconds(2), () => HandleReceiveRadio(receivers, message, voice, TTSEffects.Announce));
        }
    }

    private async void HandleReceiveRadio(Filter filter, string message, string speaker, string effect, LanguagePrototype? language = null, int? frequency = null)
    {
        var soundData = await GenerateTTS(message, speaker, effect);
        if (soundData is null)
            return;

        foreach (var recipient in filter.Recipients)
        {
            var uid = recipient.AttachedEntity;
            if (uid == null)
                continue;

            if (language != null && !_language.CanUnderstand(uid.Value, language.ID))
                continue;

            RaiseNetworkEvent(new PlayTTSEvent(soundData, null, false, frequency), recipient);
        }
    }

    private async void HandleSay(EntityUid uid, string message, LanguagePrototype language, string speaker, string? effect)
    {
        var normal = await GenerateTTS(message, speaker, effect);
        if (normal is null)
            return;

        // var obfuscated = await GenerateTTS(_language.ObfuscateSpeech(message, language), speaker);
        // if (obfuscated is null)
        //     return;

        var nilter = Filter.Empty();
        var lilter = Filter.Empty();
        foreach (var session in Filter.Pvs(uid).Recipients)
        {
            if (!session.AttachedEntity.HasValue)
                continue;

            if (!message.EndsWith("!") && !InLocalChatRangeUnOccluded(uid, session.AttachedEntity.Value, ChatSystem.VoiceRange))
                continue;

            EntityManager.TryGetComponent(session.AttachedEntity.Value, out LanguageSpeakerComponent? lang);
            if (_language.CanUnderstand(new(session.AttachedEntity.Value, lang), language.ID))
                nilter.AddPlayer(session);
            else
                lilter.AddPlayer(session);
        }

        RaiseNetworkEvent(new PlayTTSEvent(normal, GetNetEntity(uid)), nilter);
        // RaiseNetworkEvent(new PlayTTSEvent(obfuscated, GetNetEntity(uid)), lilter, false);
    }

    private async void HandleWhisper(EntityUid uid, string message, LanguagePrototype language, string speaker, string? effect = null)
    {
        var normal = await GenerateTTS(message, speaker, effect);
        if (normal is null)
            return;

        // var obfuscated = await GenerateTTS(_language.ObfuscateSpeech(message, language), speaker);
        // if (obfuscated is null)
        //     return;

        var xformQuery = GetEntityQuery<TransformComponent>();
        var sourcePos = _xforms.GetWorldPosition(xformQuery.GetComponent(uid), xformQuery);
        var nilter = Filter.Empty();
        var lilter = Filter.Empty();
        foreach (var session in Filter.Pvs(uid).Recipients)
        {
            if (!session.AttachedEntity.HasValue)
                continue;

            var xform = xformQuery.GetComponent(session.AttachedEntity.Value);
            var distance = (sourcePos - _xforms.GetWorldPosition(xform, xformQuery)).Length();
            if (distance > ChatSystem.WhisperMuffledRange)
                continue;

            if (!InLocalChatRangeUnOccluded(uid, session.AttachedEntity.Value, ChatSystem.WhisperMuffledRange))
                continue;

            EntityManager.TryGetComponent(session.AttachedEntity.Value, out LanguageSpeakerComponent? lang);
            if (_language.CanUnderstand(new(session.AttachedEntity.Value, lang), language.ID)
                && distance <= ChatSystem.WhisperClearRange)
                nilter.AddPlayer(session);
            else
                lilter.AddPlayer(session);
        }

        RaiseNetworkEvent(new PlayTTSEvent(normal, GetNetEntity(uid), true), nilter);
        // RaiseNetworkEvent(new PlayTTSEvent(obfuscated, GetNetEntity(uid), true), lilter, false);
    }

    private bool InLocalChatRangeUnOccluded(EntityUid source, EntityUid listener, float range)
    {
        return HasComp<GhostHearingComponent>(listener)
            || _examineSystem.InRangeUnOccluded(source, listener, range);
    }

    private readonly Dictionary<string, Task<byte[]?>> _ttsTasks = new();
    private readonly SemaphoreSlim _lock = new(1, 1);

    private async Task<byte[]?> GenerateTTS(string text, string speaker, string? effect = null)
    {
        var textSanitized = Sanitize(text);
        if (string.IsNullOrEmpty(textSanitized))
            return null;

        if (char.IsLetter(textSanitized[^1]))
            textSanitized += ".";

        var taskKey = $"{textSanitized}_{speaker}_{effect}";

        await _lock.WaitAsync();
        Task<byte[]?> task;
        try
        {
            if (_ttsTasks.TryGetValue(taskKey, out var existing))
                return await existing;

            task = _ttsManager.ConvertTextToSpeech(speaker, textSanitized, effect);
            _ttsTasks[taskKey] = task;
        }
        finally
        {
            _lock.Release();
        }

        try
        {
            return await task;
        }
        finally
        {
            await _lock.WaitAsync();
            try { _ttsTasks.Remove(taskKey); }
            finally { _lock.Release(); }
        }
    }
}
