using System.Linq;
using Content.Client.Humanoid;
using Content.Shared.Body;
using Content.Shared.Humanoid;
using Robust.Client.GameObjects;
using Robust.Shared.Utility;

namespace Content.Client.Body;

public sealed partial class VisualBodySystem
{
    [Dependency] private HideableHumanoidLayersSystem _hideableLayers = default!;

    private void OnMarkingLayerOrderState(Entity<VisualBodyComponent> body, ref AfterAutoHandleStateEvent args)
    {
        OnMarkingLayerOrderChanged(body);
    }

    protected override void OnMarkingLayerOrderChanged(EntityUid body)
    {
        if (!_containers.TryGetContainer(body, BodyComponent.ContainerID, out var organs))
            return;

        foreach (var organ in organs.ContainedEntities)
        {
            if (TryComp<VisualOrganMarkingsComponent>(organ, out var markings))
                RemoveMarkings((organ, markings), body);
        }

        foreach (var organ in organs.ContainedEntities)
        {
            if (TryComp<VisualOrganMarkingsComponent>(organ, out var markings))
                ApplyMarkings((organ, markings), body);
        }
    }

    private bool IsMarkingHidden(Entity<VisualOrganMarkingsComponent> organ, EntityUid body, HumanoidVisualLayers layer)
    {
        return _hideableLayers.GetOccludedLayers(body).Any(hidden => organ.Comp.HideableLayers.Contains(hidden)
            && (hidden == layer || (organ.Comp.DependentHidingLayers.TryGetValue(hidden, out var dependent)
                && dependent.Contains(layer))));
    }

    private int GetMarkingLayerIndex(Entity<SpriteComponent?> body,
        Dictionary<HumanoidVisualLayers, (HumanoidVisualLayers Anchor, int Order, bool SharedAnchor)>? anchors,
        HumanoidVisualLayers layer, int index)
    {
        if (anchors == null || !anchors.TryGetValue(layer, out var placement)
            || !_sprite.LayerMapTryGet(body, placement.Anchor, out var anchorIndex, false))
            return index;

        index = Math.Max(index, anchorIndex);
        if (!placement.SharedAnchor || !_containers.TryGetContainer(body, BodyComponent.ContainerID, out var organs))
            return index;

        foreach (var organ in organs.ContainedEntities)
        {
            if (!TryComp<VisualOrganMarkingsComponent>(organ, out var markings))
                continue;

            foreach (var marking in AllMarkings((organ, markings), body.Owner)) // LuaM
            {
                if (!_marking.TryGetMarking(marking, out var proto)
                    || !anchors.TryGetValue(proto.BodyPart, out var other)
                    || other.Anchor != placement.Anchor || other.Order >= placement.Order)
                    continue;

                foreach (var sprite in proto.Sprites.OfType<SpriteSpecifier.Rsi>())
                {
                    if (_sprite.LayerMapTryGet(body, $"{proto.ID}-{sprite.RsiState}", out var markingIndex, false))
                        index = Math.Max(index, markingIndex);
                }
            }
        }

        return index;
    }

    internal Dictionary<HumanoidVisualLayers, (int Index, int Group)> GetMarkingLayerPositions(
        Entity<SpriteComponent?> body, IEnumerable<HumanoidVisualLayers> layers)
    {
        var equipmentIndices = new List<int>();
        if (_inventory.TryGetSlots(body, out var slots))
        {
            foreach (var slot in slots)
            {
                if (_sprite.LayerMapTryGet(body, slot.Name.Id, out var index, false))
                    equipmentIndices.Add(index);
            }
        }

        // Masks can use an alternate slot between the head and hair.
        if (_sprite.LayerMapTryGet(body, "maskalt", out var maskIndex, false))
            equipmentIndices.Add(maskIndex);

        var positions = new Dictionary<HumanoidVisualLayers, (int Index, int Group)>();
        foreach (var layer in layers.Distinct())
        {
            if (_sprite.LayerMapTryGet(body, layer, out var index, false))
                positions.Add(layer, (index, equipmentIndices.Count(slot => slot < index)));
        }

        return positions;
    }

    internal static HumanoidVisualLayers[] ResolveMarkingLayerOrder(
        Dictionary<HumanoidVisualLayers, (int Index, int Group)> positions, HumanoidVisualLayers[] savedOrder)
    {
        var order = positions.Keys.OrderBy(layer => positions[layer].Index).ToArray();
        var groups = savedOrder.Distinct().Where(positions.ContainsKey).GroupBy(layer => positions[layer].Group);
        var selected = savedOrder.ToHashSet();

        foreach (var group in groups)
        {
            var slots = Enumerable.Range(0, order.Length)
                .Where(i => positions[order[i]].Group == group.Key && selected.Contains(order[i]))
                .ToArray();
            foreach (var (slot, layer) in slots.Zip(group))
                order[slot] = layer;
        }

        return order;
    }

    private Dictionary<HumanoidVisualLayers, (HumanoidVisualLayers Anchor, int Order, bool SharedAnchor)>? GetMarkingLayerAnchors(
        Entity<SpriteComponent?> body)
    {
        if (!TryComp<VisualBodyComponent>(body, out var visualBody) || visualBody.MarkingLayerOrder.Length == 0)
            return null;

        var positions = GetMarkingLayerPositions(body, Enum.GetValues<HumanoidVisualLayers>());
        var order = ResolveMarkingLayerOrder(positions, visualBody.MarkingLayerOrder);
        var anchors = new Dictionary<HumanoidVisualLayers, (HumanoidVisualLayers, int, bool)>(order.Length);
        var defaultOrder = positions.Keys.OrderBy(layer => positions[layer].Index).ToArray();
        if (order.AsSpan().SequenceEqual(defaultOrder))
            return null;

        var anchor = default(HumanoidVisualLayers);
        for (var i = 0; i < order.Length; i++)
        {
            var layer = order[i];
            var slot = defaultOrder[i];
            var minimum = positions[layer].Index > positions[slot].Index ? layer : slot;
            var sharedAnchor = i > 0 && positions[minimum].Index <= positions[anchor].Index;
            if (!sharedAnchor)
                anchor = minimum;

            anchors.Add(layer, (anchor, i, sharedAnchor));
        }

        return anchors;
    }
}
