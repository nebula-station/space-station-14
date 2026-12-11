// SPDX-FileCopyrightText: 2026 Lytheriia
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared.Charges.Components;

namespace Content.Shared.Charges.Systems;

public abstract partial class SharedChargesSystem
{
    /// <summary>
    /// Cuts the remaining auto-recharge time of an entity by the given fraction.
    /// </summary>
    public void ReduceRechargeTime(Entity<LimitedChargesComponent?, AutoRechargeComponent?> entity, float fraction)
    {
        if (!Resolve(entity.Owner, ref entity.Comp1, ref entity.Comp2, false)
            || GetCurrentCharges(entity) >= entity.Comp1.MaxCharges)
            return;

        var fullTime = (entity.Comp1.MaxCharges - entity.Comp1.LastCharges) * entity.Comp2.RechargeDuration
            + entity.Comp1.LastUpdate;
        var remaining = fullTime - _timing.CurTime;
        if (remaining <= TimeSpan.Zero)
            return;

        entity.Comp1.LastUpdate -= remaining * fraction;
        Dirty(entity.Owner, entity.Comp1);
        UpdateChargeVisuals(entity);
    }
}
