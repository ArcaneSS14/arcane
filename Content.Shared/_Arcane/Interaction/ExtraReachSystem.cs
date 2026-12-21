// SPDX-License-Identifier: AGPL-3.0-or-later

using Robust.Shared.Utility;
using Content.Shared.Interaction;

namespace Content.Shared._Arcane.Interaction;

public sealed partial class ExtraReachSystem : EntitySystem
{
    [SubscribeLocalEvent(before: [typeof(TelekinesisSystem)])]
    private void OnRangeOverride(Entity<ExtraReachComponent> ent, ref InRangeOverrideEvent args)
    {
        args.Range += ent.Comp.Bonus;
    }
}
