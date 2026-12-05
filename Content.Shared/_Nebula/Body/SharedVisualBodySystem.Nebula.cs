using Content.Shared.Humanoid;

namespace Content.Shared.Body;

public abstract partial class SharedVisualBodySystem
{
    private void CopyMarkingLayerOrder(EntityUid source, EntityUid target)
    {
        if (TryComp<VisualBodyComponent>(target, out var targetVisual) &&
            TryComp<VisualBodyComponent>(source, out var sourceVisual))
            SetMarkingLayerOrder((target, targetVisual), sourceVisual.MarkingLayerOrder);
    }

    internal HumanoidVisualLayers[] GetMarkingLayerOrder(EntityUid body)
    {
        return TryComp<VisualBodyComponent>(body, out var visualBody) ? [.. visualBody.MarkingLayerOrder] : [];
    }

    private void SetMarkingLayerOrder(Entity<VisualBodyComponent> body, HumanoidVisualLayers[] order)
    {
        if (body.Comp.MarkingLayerOrder.AsSpan().SequenceEqual(order))
            return;

        body.Comp.MarkingLayerOrder = order;
        Dirty(body);
        OnMarkingLayerOrderChanged(body);
    }

    protected virtual void OnMarkingLayerOrderChanged(EntityUid body)
    {
    }
}
