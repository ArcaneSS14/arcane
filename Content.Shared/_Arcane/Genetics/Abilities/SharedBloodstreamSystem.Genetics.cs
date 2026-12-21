// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Goobstation.Maths.FixedPoint;
using Content.Shared.Body.Components;

namespace Content.Shared.Body.Systems;

public abstract partial class SharedBloodstreamSystem
{
    internal void SetRefreshAmount(Entity<BloodstreamComponent> ent, FixedPoint2 amount)
    {
        ent.Comp.BloodRefreshAmount = amount;
        Dirty(ent);
    }
}
