// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared.Clothing.Components;
using Content.Shared.Inventory;
using Content.Shared.Verbs;

namespace Content.Shared.Clothing.EntitySystems;

public sealed partial class MaskSystem
{
    [SubscribeLocalEvent]
    private void OnGetRelayedVerbs(Entity<MaskComponent> mask, ref InventoryRelayedEvent<GetVerbsEvent<EquipmentVerb>> args)
    {
        var ev = args.Args;
        if (ev.User == ev.Target || !_inventorySystem.InSlotWithFlags(mask.Owner, SlotFlags.MASK))
            return;

        OnGetInteractionVerbs(mask, ref ev);
    }
}
