// SPDX-License-Identifier: AGPL-3.0-or-later

using Robust.Shared.Utility;
using Content.Shared.Speech;
using Robust.Shared.Random;
using System.Text;

namespace Content.Shared._Arcane.Speech;

public sealed partial class CharactersAccentSystem : EntitySystem
{
    [Dependency] private IRobustRandom _random = default!;

    private StringBuilder _builder = new();

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<CharactersAccentComponent, AccentGetEvent>(OnAccentGet);
    }

    private void OnAccentGet(EntityUid entity, CharactersAccentComponent component, AccentGetEvent args)
    {
        _builder.Clear();
        var chars = component.Chars;
        foreach (var c in args.Message)
        {
            if (!chars.TryGetValue(c, out var replacements))
            {
                _builder.Append(c);
                continue;
            }

            _builder.Append(_random.Pick(replacements));
        }
        args.Message = _builder.ToString();
    }
}
