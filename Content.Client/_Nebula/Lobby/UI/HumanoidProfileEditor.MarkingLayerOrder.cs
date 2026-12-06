using System.Linq;
using Content.Client.Body;
using Content.Shared.Body;
using Content.Shared.Humanoid;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Map;

namespace Content.Client.Lobby.UI;

public sealed partial class HumanoidProfileEditor
{
    [Dependency] private ILocalizationManager _markingLoc = default!;

    private readonly BoxContainer _markingLayerOrderRows = new() { Orientation = BoxContainer.LayoutOrientation.Vertical, SeparationOverride = 4 };
    private readonly ScrollContainer _markingLayerOrderScroll = new() { Visible = false, VerticalExpand = true };

    private void InitializeMarkingLayerOrder()
    {
        var button = new Button
        {
            Text = Loc.GetString("marking-layer-order-title"),
            HorizontalAlignment = HAlignment.Left,
        };
        button.OnPressed += _ => ShowMarkingLayerOrder(!_markingLayerOrderScroll.Visible);
        OnSetProfile += _ => ShowMarkingLayerOrder(false);
        _markingsModel.OrganDataChanged += () => ShowMarkingLayerOrder(false);
        _markingsModel.OrganProfileDataChanged += refresh =>
        {
            if (refresh)
                ShowMarkingLayerOrder(false);
        };

        _markingLayerOrderScroll.AddChild(_markingLayerOrderRows);
        MarkingsTab.AddChild(_markingLayerOrderScroll);
        MarkingsTab.AddChild(button);
        button.SetPositionInParent(Markings.GetPositionInParent());
    }

    private void ShowMarkingLayerOrder(bool show)
    {
        _markingLayerOrderScroll.Visible = show && Profile != null;
        Markings.Visible = !_markingLayerOrderScroll.Visible;
        if (_markingLayerOrderScroll.Visible)
            UpdateMarkingLayerOrder();
    }

    private void UpdateMarkingLayerOrder()
    {
        if (Profile is not { } profile)
            return;

        _markingLayerOrderRows.RemoveAllChildren();

        var categories = _markingsModel.OrganData.Values
            .SelectMany(data => data.Layers
                .Where(layer => _markingManager.MarkingsByLayerAndGroupAndSex(layer, data.Group, profile.Sex).Count > 0)
                .Select(layer => (Layer: layer, data.Group)))
            .DistinctBy(category => category.Layer)
            .ToDictionary(category => category.Layer, category => category.Group);

        var speciesLayers = _markingsModel.OrganData.Values.SelectMany(data => data.Layers);
        var visualBody = _entManager.System<VisualBodySystem>();
        var dummy = SpriteView.PreviewDummy;
        var temporary = !_entManager.HasComponent<VisualBodyComponent>(dummy);
        if (temporary)
            dummy = _entManager.SpawnEntity(_prototypeManager.Index(profile.Species).DollPrototype, MapCoordinates.Nullspace);

        Dictionary<HumanoidVisualLayers, (int Index, int Group)> positions;
        try
        {
            positions = visualBody.GetMarkingLayerPositions(dummy, speciesLayers);
        }
        finally
        {
            if (temporary)
                _entManager.DeleteEntity(dummy);
        }

        var order = VisualBodySystem.ResolveMarkingLayerOrder(positions, profile.Appearance.MarkingLayerOrder);
        var visibleIndices = Enumerable.Range(0, order.Length).Where(i => categories.ContainsKey(order[i])).ToArray();

        _markingLayerOrderRows.AddChild(new Label { Text = Loc.GetString("marking-layer-order-front-first") });
        _markingLayerOrderRows.AddChild(new Label { Text = Loc.GetString("marking-layer-order-equipment-boundary") });
        for (var i = visibleIndices.Length - 1; i >= 0; i--)
        {
            var rowIndex = i;
            var layer = order[visibleIndices[i]];
            var label = _markingLoc.TryGetString($"markings-layer-{layer}-{categories[layer].Id}", out var title)
                ? title
                : Loc.GetString($"markings-layer-{layer}");
            var row = new BoxContainer();
            row.AddChild(new Label { Text = label, HorizontalExpand = true });
            var up = new Button { Text = "↑", ToolTip = Loc.GetString("marking-layer-order-up"), Disabled = !CanMove(i, i + 1) };
            var down = new Button { Text = "↓", ToolTip = Loc.GetString("marking-layer-order-down"), Disabled = !CanMove(i, i - 1) };
            up.OnPressed += _ => MoveLayer(visibleIndices[rowIndex], visibleIndices[rowIndex + 1]);
            down.OnPressed += _ => MoveLayer(visibleIndices[rowIndex], visibleIndices[rowIndex - 1]);
            row.AddChild(up);
            row.AddChild(down);
            _markingLayerOrderRows.AddChild(row);
        }

        bool CanMove(int from, int to)
        {
            return to >= 0 && to < visibleIndices.Length &&
                positions[order[visibleIndices[from]]].Group == positions[order[visibleIndices[to]]].Group;
        }

        void MoveLayer(int from, int to)
        {
            if (Profile is not { } currentProfile)
                return;

            var saved = currentProfile.Appearance.MarkingLayerOrder;
            var included = saved.ToHashSet();
            included.Add(order[from]);
            included.Add(order[to]);
            (order[from], order[to]) = (order[to], order[from]);

            var updated = order.Where(included.Contains).Concat(saved.Where(layer => !positions.ContainsKey(layer))).ToArray();
            Profile = currentProfile.WithCharacterAppearance(currentProfile.Appearance.WithMarkingLayerOrder(updated));
            ReloadProfilePreview();
            UpdateMarkingLayerOrder();
        }
    }
}
