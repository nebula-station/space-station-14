using Content.Shared.Humanoid;
using Robust.Shared.GameStates;

namespace Content.Shared.Body;

public sealed partial class VisualBodyComponent
{
    [AutoNetworkedField]
    public HumanoidVisualLayers[] MarkingLayerOrder = [];
}
