using System.Linq;
using Content.Shared.Body;
using Content.Shared.Humanoid;
using Robust.Client.GameObjects;

namespace Content.Client.Body;

public sealed partial class VisualBodySystem
{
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
            if (!TryComp<VisualOrganMarkingsComponent>(organ, out var markings))
                continue;

            RemoveMarkings((organ, markings), body);
            ApplyMarkings((organ, markings), body);
        }
    }

    private int GetMarkingLayerIndex(Entity<SpriteComponent?> body,
        Dictionary<HumanoidVisualLayers, HumanoidVisualLayers>? anchors, HumanoidVisualLayers layer, int index)
    {
        // Use the original layer for visibility and displacement, and the reordered slot for drawing.
        return anchors?.TryGetValue(layer, out var anchor) == true &&
            _sprite.LayerMapTryGet(body, anchor, out var anchorIndex, false)
            ? anchorIndex
            : index;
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

    private Dictionary<HumanoidVisualLayers, HumanoidVisualLayers>? GetMarkingLayerAnchors(Entity<SpriteComponent?> body)
    {
        if (!TryComp<VisualBodyComponent>(body, out var visualBody) || visualBody.MarkingLayerOrder.Length == 0)
            return null;

        var positions = GetMarkingLayerPositions(body, visualBody.MarkingLayerOrder);
        var groups = visualBody.MarkingLayerOrder.Distinct().Where(positions.ContainsKey)
            .GroupBy(layer => positions[layer].Group);

        // Only exchange slots on the same side of each equipment layer.
        return groups.SelectMany(group => group.Zip(group.OrderBy(layer => positions[layer].Index)))
            .ToDictionary(pair => pair.First, pair => pair.Second);
    }
}
