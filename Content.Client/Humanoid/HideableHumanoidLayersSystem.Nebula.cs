using Content.Shared.Humanoid;

namespace Content.Client.Humanoid;

public sealed partial class HideableHumanoidLayersSystem
{
    internal IEnumerable<HumanoidVisualLayers> GetOccludedLayers(EntityUid body)
    {
        return TryComp<HideableHumanoidLayersComponent>(body, out var hiding) ? hiding.HiddenLayers.Keys : [];
    }
}
