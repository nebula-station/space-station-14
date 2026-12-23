// SPDX-FileCopyrightText: 2026 C_Quarian
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq; // LuaM
using Content.Client._DeepLagoon.BodyCustomization;
using Content.Shared._Nebula.Humanoid.Markings;
using Content.Shared.Body;
using Content.Shared.Humanoid;
using Content.Shared.Humanoid.Markings;
using Content.Shared.Inventory;
using Content.Shared.Inventory.Events;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Shared.Containers;

namespace Content.Client.Body;

public sealed partial class VisualBodySystem
{
    [Dependency] private InventorySystem _inventory = default!;
    [Dependency] private SharedContainerSystem _containers = default!;
    [Dependency] private ClothingBodyFitSystem _bodyFit = default!;

    private const SlotFlags GenitalCoveringSlots = SlotFlags.INNERCLOTHING | SlotFlags.OUTERCLOTHING;

    private void InitializeGenitals()
    {
        SubscribeLocalEvent<HumanoidProfileComponent, DidEquipEvent>(OnGenitalsEquip);
        SubscribeLocalEvent<HumanoidProfileComponent, DidUnequipEvent>(OnGenitalsUnequip);
    }

    private void OnGenitalsEquip(EntityUid uid, HumanoidProfileComponent comp, DidEquipEvent args)
    {
        if ((args.SlotFlags & GenitalCoveringSlots) != 0)
            RefreshGenitals(uid);
        else if (ClothingBodyFitSystem.FitsSlot(args.Slot)) // LuaM
            _bodyFit.Queue(uid);
    }

    private void OnGenitalsUnequip(EntityUid uid, HumanoidProfileComponent comp, DidUnequipEvent args)
    {
        if ((args.SlotFlags & GenitalCoveringSlots) != 0)
            RefreshGenitals(uid);
        else if (ClothingBodyFitSystem.FitsSlot(args.Slot)) // LuaM
            _bodyFit.Queue(uid);
    }

    private void RefreshGenitals(EntityUid body)
    {
        _bodyFit.Queue(body);
        if (!_containers.TryGetContainer(body, BodyComponent.ContainerID, out var organs))
            return;

        foreach (var organ in organs.ContainedEntities)
        {
            if (!TryComp<VisualOrganMarkingsComponent>(organ, out var markings)
                || !markings.MarkingData.Layers.Any(GenitalLayers.IsGenital)) // LuaM
                continue;

            RemoveMarkings((organ, markings), body);
            ApplyMarkings((organ, markings), body);
        }
    }

    private void QueueBodyFit(Entity<VisualOrganMarkingsComponent> organ, EntityUid body)
    {
        if (organ.Comp.MarkingData.Layers.Any(GenitalLayers.IsGenital)) // LuaM
            _bodyFit.Queue(body);
    }

    private bool GenitalsCovered(EntityUid body) // LuaM
    {
        if (!_inventory.TryGetContainerSlotEnumerator(body, out var slots, GenitalCoveringSlots))
            return false;

        return slots.NextItem(out _);
    }

    private void ApplySizedState(Entity<VisualOrganMarkingsComponent> organ,
        Entity<SpriteComponent> target,
        int spriteLayer,
        MarkingPrototype proto,
        Marking marking,
        int spriteIndex)
    {
        if (proto.SizedStates is not { } sized
            || !_sprite.TryGetLayer(target.AsNullable(), spriteLayer, out var layer, false)
            || layer.ActualRsi is not { } rsi)
            return;

        var tone = ProtoMan.Resolve(organ.Comp.MarkingData.Group, out var group) ? group.ArtTone : string.Empty;

        if (TrySetState(target, spriteLayer, rsi, sized.State(spriteIndex, marking.Size, tone))
            || tone.Length > 0 && TrySetState(target, spriteLayer, rsi, sized.State(spriteIndex, marking.Size, string.Empty)))
            return;

        _sprite.LayerSetRsiState(target.AsNullable(), spriteLayer, RSI.StateId.Invalid);
    }

    private bool TrySetState(Entity<SpriteComponent> target, int spriteLayer, RSI rsi, string? state)
    {
        if (state == null || !rsi.TryGetState(state, out _))
            return false;

        _sprite.LayerSetRsiState(target.AsNullable(), spriteLayer, state);
        return true;
    }
}
