// Ported from DeepLagoon by Nebula.
using System.Linq;
using System.Numerics;
using System.Text;
using Content.Client._DeepLagoon.Tattoos;
using Content.Client.Inventory;
using Content.Shared._Nebula.Humanoid.Markings;
using Content.Shared.Body;
using Content.Shared.Clothing;
using Content.Shared.Clothing.Components;
using Content.Shared.Humanoid;
using Content.Shared.Humanoid.Markings;
using Content.Shared.Inventory;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Client.Utility;
using Robust.Shared.Containers;
using Robust.Shared.Graphics;
using Robust.Shared.Graphics.RSI;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.TypeSerializers.Implementations;
using Robust.Shared.Utility;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Color = Robust.Shared.Maths.Color;

namespace Content.Client._DeepLagoon.BodyCustomization;

public sealed partial class ClothingBodyFitSystem : EntitySystem
{
    private const string ShaderId = "DeepLagoonClothingBodyFit";
    private const string UnshadedShaderId = "DeepLagoonClothingBodyFitUnshaded"; // LuaM
    private const int IdleCacheLimit = 128;

    private static readonly string[] FitSlots = ["jumpsuit", "outerClothing", "neck", "underwearb", "underweart"];
    internal static bool FitsSlot(string slot) => FitSlots.Contains(slot); // LuaM

    private static bool IsUnderwear(string slot) => slot is "underwearb" or "underweart";

    [Dependency] private SpriteSystem _sprites = default!;
    [Dependency] private InventorySystem _inventory = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private IResourceCache _resources = default!;
    [Dependency] private MarkingManager _markings = default!;
    [Dependency] private SharedContainerSystem _containers = default!;

    private readonly Dictionary<string, Map> _maps = new();
    private readonly Dictionary<EntityUid, List<Fit>> _fits = new();
    private readonly HashSet<EntityUid> _queued = new();
    private long _lastUse;

    private sealed class Map(OwnedTexture? texture, Vector2 scale)
    {
        public readonly OwnedTexture? Texture = texture;
        public readonly Vector2 Scale = scale;
        public int Users;
        public long LastUse;
    }

    private sealed record Fit(string Slot, object Key, SpriteComponent.Layer Layer, Vector2 Scale,
        ShaderInstance? OriginalShader, ProtoId<ShaderPrototype>? OriginalShaderId,
        SpriteComponent.Layer? Displacement, bool DisplacementVisible, string Helper,
        HashSet<string> Revealed, ShaderInstance Shader, Map Map);

    // LuaM Start
    private sealed record Part(HumanoidVisualLayers Kind, List<(RSI.State Shape, RSI.State Anchor)> Sides, Vector2i HipOffset);

    private readonly record struct BodyLayer(SpriteComponent.Layer Layer, SpriteComponent.Layer? Displacement);
    // LuaM End

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<ClothingComponent, EquipmentVisualsUpdatedEvent>(OnEquipmentVisualsUpdated); // LuaM
        EntityManager.ComponentRemoved += OnComponentRemoved;
    }

    // LuaM Start
    // ClientClothingSystem raises this event on the item, including when a suit changes state.
    private void OnEquipmentVisualsUpdated(EntityUid uid, ClothingComponent component, EquipmentVisualsUpdatedEvent args)
    {
        if (FitsSlot(args.Slot) && HasComp<HumanoidProfileComponent>(args.Equipee))
            Queue(args.Equipee);
    }
    // LuaM End

    private void OnComponentRemoved(RemovedComponentEventArgs args)
    {
        if (args.BaseArgs.Component is SpriteComponent or HumanoidProfileComponent)
        {
            _queued.Remove(args.BaseArgs.Owner);
            Clear(args.BaseArgs.Owner);
        }
    }

    public void Queue(EntityUid uid)
    {
        _queued.Add(uid);
    }

    public override void FrameUpdate(float frameTime)
    {
        base.FrameUpdate(frameTime);

        if (_queued.Count == 0)
            return;

        var queued = _queued.ToArray();
        _queued.Clear();
        foreach (var uid in queued)
        {
            if (!Deleted(uid))
                Refresh(uid);
        }
    }

    private void Refresh(EntityUid uid)
    {
        foreach (var slot in FitSlots)
            ClearSlot(uid, slot);

        if (!TryComp<SpriteComponent>(uid, out var sprite) ||
            !TryComp<InventoryComponent>(uid, out var inventory) ||
            !TryComp<InventorySlotsComponent>(uid, out var slots))
            return;

        var parts = GenitalParts(uid, sprite);
        if (parts.Count == 0)
            return;

        var body = BodyLayers(sprite, HumanoidVisualLayers.Chest, HumanoidVisualLayers.LLeg, HumanoidVisualLayers.RLeg);
        var hands = BodyLayers(sprite, HumanoidVisualLayers.LHand, HumanoidVisualLayers.RHand);

        using var frames = new TattooSpriteFrames(_resources); // LuaM
        var items = _inventory.GetSlotEnumerator((uid, inventory));
        while (items.NextItem(out var item, out var slot))
        {
            if (FitsSlot(slot.Name) &&
                HasComp<ClothingComponent>(item) &&
                slots.VisualLayerKeys.TryGetValue(slot.Name, out var keys))
                ApplyParts(uid, slot.Name, sprite, keys, body, parts, hands, frames);
        }
    }

    private List<Part> GenitalParts(EntityUid uid, SpriteComponent sprite)
    {
        var parts = new List<Part>();
        if (!_containers.TryGetContainer(uid, BodyComponent.ContainerID, out var organs) ||
            !sprite.LayerMapTryGet(HumanoidVisualLayers.Chest, out var chestIndex) ||
            sprite[chestIndex] is not SpriteComponent.Layer { ActualState: not null })
            return parts;

        foreach (var organ in organs.ContainedEntities)
        {
            if (!TryComp<VisualOrganMarkingsComponent>(organ, out var organMarkings))
                continue;

            var tone = _prototypes.Resolve(organMarkings.MarkingData.Group, out var group) ? group.ArtTone : string.Empty;
            foreach (var (layer, markings) in organMarkings.Markings)
            {
                if (!GenitalLayers.IsGenital(layer))
                    continue;

                foreach (var marking in markings)
                {
                    // LuaM - the parent's shape already includes its child sprites.
                    if (marking.IsChildMarking || !_markings.TryGetMarking(marking, out var proto) || proto.SizedStates == null)
                        continue;

                    var sides = new List<(RSI.State Shape, RSI.State Anchor)>();
                    var size = proto.SizedStates.StepIndex(marking.Size);
                    AddSides(proto, size, tone, sides);
                    foreach (var suffix in proto.ChildMarkingsSuffix)
                    {
                        if (_prototypes.Resolve<MarkingPrototype>($"{proto.ID}{suffix}", out var child))
                            AddSides(child, size, tone, sides);
                    }

                    if (sides.Count > 0)
                        parts.Add(new Part(proto.BodyPart, sides, group?.HipFitOffset ?? default)); // LuaM
                }
            }
        }

        return parts;
    }

    private void AddSides(MarkingPrototype proto, int? size, string tone, List<(RSI.State Shape, RSI.State Anchor)> sides)
    {
        if (proto.SizedStates is not { } sized)
            return;

        for (var i = 0; i < proto.Sprites.Count; i++)
        {
            if (proto.Sprites[i] is not SpriteSpecifier.Rsi spec)
                continue;

            var rsi = _resources.GetResource<RSIResource>(SpriteSpecifierSerializer.TextureRoot / spec.RsiPath).RSI;
            if (FindState(rsi, sized, i, size, tone) is not { } shape)
                continue;

            RSI.State? anchor = null;
            for (var step = 0; step < sized.Steps.Count && anchor == null; step++)
                anchor = FindState(rsi, sized, i, step, tone);

            sides.Add((shape, anchor ?? shape));
        }
    }

    private static RSI.State? FindState(RSI rsi, MarkingSizedStates sized, int sprite, int? size, string tone)
    {
        if (sized.State(sprite, size, tone) is { } toned && rsi.TryGetState(toned, out var state))
            return state;

        if (tone.Length > 0 && sized.State(sprite, size, string.Empty) is { } neutral && rsi.TryGetState(neutral, out state))
            return state;

        return null;
    }

    private void ApplyParts(EntityUid uid, string slot, SpriteComponent sprite, HashSet<string> keys,
        List<BodyLayer> body, List<Part> parts, List<BodyLayer> hands, TattooSpriteFrames frames)
    {
        var equipment = new List<(string Key, SpriteComponent.Layer Layer, SpriteComponent.Layer? Displacement)>();
        foreach (var key in keys.ToArray())
        {
            if (!sprite.LayerMapTryGet(key, out var index) ||
                sprite[index] is not SpriteComponent.Layer { ActualState: { } state } layer ||
                layer.CopyToShaderParameters != null ||
                state.RsiDirections is not (RsiDirectionType.Dir4 or RsiDirectionType.Dir8) ||
                state.Size.X > 64 || state.Size.Y > 64)
                continue;
            var shaderName = layer.ShaderPrototype?.Id;
            // LuaM - keep custom effects that cannot be composed with a fit shader.
            if (shaderName is not (null or "shaded" or "unshaded" or "StencilDraw" or "DisplacedDraw"
                or "DisplacedDrawUnshaded" or "DisplacedStencilDraw") || shaderName == null && layer.Shader != null)
                continue;
            SpriteComponent.Layer? displacement = null;
            if (sprite.LayerMapTryGet(key + "-displacement", out var displacementIndex))
                displacement = sprite[displacementIndex] as SpriteComponent.Layer;
            if (displacement != null && (displacement.ActualState == null || displacement.ActualState.DelayCount != 1))
                continue;
            equipment.Add((key, layer, displacement));
        }
        var fabric = equipment.Select(e => new SpriteComponent.Layer(e.Layer, sprite)).ToList();
        foreach (var (key, layer, displacement) in equipment)
        {
            try
            {
                FitLayer(uid, slot, key, sprite, layer, displacement, body, parts, fabric, hands, keys, IsUnderwear(slot), frames);
            }
            catch (Exception exception)
            {
                Log.Warning($"Could not fit clothing {key} on {ToPrettyString(uid)}: {exception.Message}");
                ClearSlot(uid, slot);
                break;
            }
        }
        TrimCache();
    }

    // LuaM Start
    private static List<BodyLayer> BodyLayers(SpriteComponent sprite, params HumanoidVisualLayers[] parts)
    {
        var result = new List<BodyLayer>(parts.Length);
        foreach (var part in parts)
        {
            if (!sprite.LayerMapTryGet(part, out var index) ||
                sprite[index] is not SpriteComponent.Layer { ActualState: not null } native)
                continue;
            var map = sprite.LayerMapTryGet($"{part}-displacement", out var mapIndex)
                ? sprite[mapIndex] as SpriteComponent.Layer
                : null;
            result.Add(new BodyLayer(native, map));
        }
        return result;
    }
    // LuaM End

    private void FitLayer(EntityUid uid, string slot, string key, SpriteComponent sprite,
        SpriteComponent.Layer layer, SpriteComponent.Layer? displacement, List<BodyLayer> body,
        List<Part> parts, List<SpriteComponent.Layer> fabric, List<BodyLayer> hands, HashSet<string> keys,
        bool partialCoverage, TattooSpriteFrames frames)
    {
        var signature = new StringBuilder().Append(sprite.NoRotation).Append(partialCoverage);
        AppendKey(signature, layer);
        if (displacement != null) AppendKey(signature, displacement);
        signature.Append("|fabric|");
        foreach (var f in fabric) AppendKey(signature, f);
        signature.Append("|body|");
        foreach (var b in body) AppendBodyKey(signature, b);
        signature.Append("|hands|");
        foreach (var h in hands) AppendBodyKey(signature, h);
        foreach (var part in parts)
        {
            signature.Append("|part|").Append(part.Kind).Append(part.HipOffset);
            foreach (var (shape, anchor) in part.Sides)
            {
                AppendKey(signature, body[0].Layer, shape);
                AppendKey(signature, body[0].Layer, anchor);
            }
        }
        var mapKey = signature.ToString();
        if (!_maps.TryGetValue(mapKey, out var map))
        {
            map = BuildMap(layer, displacement, body, parts, fabric, hands, partialCoverage, frames);
            _maps.Add(mapKey, map);
        }
        map.LastUse = ++_lastUse;
        if (map.Texture == null) return;
        ApplyMap(uid, slot, key, sprite, layer, displacement, keys, map);
    }

    private void ApplyMap(EntityUid uid, string slot, object key, SpriteComponent sprite,
        SpriteComponent.Layer layer, SpriteComponent.Layer? displacement, HashSet<string> keys, Map map)
    {
        if (map.Texture == null) return;
        // LuaM - emissive details must follow the garment without losing their lighting mode.
        var shaderId = layer.ShaderPrototype?.Id is "unshaded" or "DisplacedDrawUnshaded" ? UnshadedShaderId : ShaderId;
        var shader = _prototypes.Index<ShaderPrototype>(shaderId).InstanceUnique();
        var helperKey = key + "-body-fit-source";
        var fit = new Fit(slot, key, layer, layer.Scale, layer.Shader, layer.ShaderPrototype,
            displacement, displacement?.Visible ?? false, helperKey, keys, shader, map);
        if (!_fits.TryGetValue(uid, out var fits)) _fits[uid] = fits = new List<Fit>();
        fits.Add(fit);
        map.Users++;
        if (layer.Shader != null) shader.Stencil = layer.Shader.Stencil;
        shader.SetParameter("fitMap", map.Texture);
        var state = layer.ActualState!;
        shader.SetParameter("frameSize", (Vector2) state.Size);
        // LuaM Start
        shader.SetParameter("directionCount", state.Icons.Length);
        var bounds = new Color[8];
        for (var direction = 0; direction < state.Icons.Length; direction++)
        {
            var texture = state.GetFrame((RsiDirection) direction, 0);
            var region = texture is AtlasTexture atlas ? atlas.SubRegion : new UIBox2(0, 0, texture.Width, texture.Height);
            var backing = texture is AtlasTexture a ? a.SourceTexture : texture;
            bounds[direction] = Color.ToSrgb(new Color(
                region.Left / backing.Width, 1 - region.Bottom / backing.Height,
                region.Right / backing.Width, 1 - region.Top / backing.Height));
        }
        shader.SetParameter("directionBounds", bounds);
        // LuaM End
        var helper = new SpriteComponent.Layer(layer, sprite)
        {
            CopyToShaderParameters = new SpriteComponent.CopyToShaderParameters(key) { ParameterUV = "sourceUV" },
        };
        sprite.LayerMapTryGet(key, out var index);
        var helperIndex = _sprites.AddLayer((uid, sprite), helper, index);
        sprite.LayerMapSet(helperKey, helperIndex);
        keys.Add(helperKey);
        if (displacement != null) displacement.Visible = false;
        sprite.LayerMapTryGet(key, out index);
        sprite.LayerSetShader(index, shader, shaderId);
        sprite.LayerSetScale(index, fit.Scale * map.Scale);
    }

    private static void AppendKey(StringBuilder key, SpriteComponent.Layer layer, RSI.State? shape = null)
    {
        var state = shape ?? layer.ActualState;
        key.Append('|').Append(state?.RSI.Path).Append(':').Append(state?.StateId)
            .Append(':').Append(layer.Scale).Append(':').Append(layer.Offset).Append(':').Append(layer.Rotation)
            .Append(':').Append(layer.DirOffset);
    }

    // LuaM Start
    private static void AppendBodyKey(StringBuilder key, BodyLayer part)
    {
        AppendKey(key, part.Layer);
        if (part.Displacement != null)
            AppendKey(key.Append("|body-map|"), part.Displacement);
    }

    private static Map BuildMap(SpriteComponent.Layer garment, SpriteComponent.Layer? displacement,
        List<BodyLayer> body, List<Part> parts, List<SpriteComponent.Layer> fabric,
        List<BodyLayer> hands, bool partialCoverage, TattooSpriteFrames frames)
    {
        var state = garment.ActualState!;
        var width = state.Size.X;
        var height = state.Size.Y;
        var padding = Math.Max(width, height) / 2;
        var directions = state.Icons.Length;
        using var atlas = new Image<Rgba32>(width + padding * 2, (height + padding * 2) * directions);
        var changed = false;
        for (var direction = 0; direction < directions; direction++)
        {
            var worldDirection = direction;
            for (var d = 0; d < directions; d++)
                if ((int) ((RsiDirection) d).OffsetRsiDir(garment.DirOffset) == direction) worldDirection = d;
            garment.GetLayerDrawMatrix((RsiDirection) worldDirection, out var garmentMatrix);
            using var skin = new Image<Rgba32>(width, height);
            foreach (var (layer, mapLayer) in body)
                Composite(skin, layer, layer.ActualState!, worldDirection, garmentMatrix, mapLayer: mapLayer);
            using var handMask = new Image<Rgba32>(width, height);
            foreach (var (layer, mapLayer) in hands)
                Composite(handMask, layer, layer.ActualState!, worldDirection, garmentMatrix, mapLayer: mapLayer);
            // LuaM End
            using var coverage = new Image<Rgba32>(width, height);
            foreach (var layer in fabric)
            {
                var rsi = layer.ActualState!;
                for (var frame = 0; frame < rsi.DelayCount; frame++)
                    Composite(coverage, layer, rsi, worldDirection, garmentMatrix, frame);
            }
            var shapes = new List<ClothingBodyFitMap.Anatomy>();
            var contours = new List<ClothingBodyFitMap.Contour>();
            try
            {
                foreach (var part in parts)
                {
                    var shape = new Image<Rgba32>(width, height);
                    var anchor = new Image<Rgba32>(width, height);
                    // LuaM Start
                    var rear = part.Kind == HumanoidVisualLayers.Buttocks;
                    shapes.Add(new(shape, anchor, StretchVertically: !rear, PartialCoverage: partialCoverage));
                    if (part.Kind == HumanoidVisualLayers.Breasts && worldDirection == (int) RsiDirection.South)
                        contours.Add(new ClothingBodyFitMap.Contour(shape));
                    if (rear && worldDirection == (int) RsiDirection.North)
                        contours.Add(new ClothingBodyFitMap.Contour(shape, BelowWaist: true));
                    var offset = Vector2i.Zero;
                    if (rear && part.HipOffset != Vector2i.Zero &&
                        worldDirection is (int) RsiDirection.East or (int) RsiDirection.West)
                    {
                        offset = part.HipOffset;
                        if (worldDirection == (int) RsiDirection.West)
                            offset.X = -offset.X;
                        contours.Add(new ClothingBodyFitMap.Contour(shape));
                    }
                    // The first body layer is the torso. Its displacement also positions the attached markings.
                    foreach (var side in part.Sides)
                    {
                        Composite(shape, body[0].Layer, side.Shape, worldDirection, garmentMatrix, mapLayer: body[0].Displacement, offset: offset);
                        Composite(anchor, body[0].Layer, side.Anchor, worldDirection, garmentMatrix, mapLayer: body[0].Displacement, offset: offset);
                    }
                    // LuaM End
                }
                var displaced = displacement?.ActualState is { } displacementState
                    ? frames.Read(displacementState, DirectionFor(displacement!, displacementState, worldDirection), 0) : null;
                using var fitted = ClothingBodyFitMap.Build(skin, shapes, coverage, displaced, padding, hands: handMask, contours: contours);
                changed |= fitted != null;
                using var identity = fitted == null ? ClothingBodyFitMap.Build(skin, [], coverage, displaced, padding, true) : null;
                var map = fitted ?? identity;
                if (map == null) continue;
                var pixels = map.GetPixelSpan();
                var atlasPixels = atlas.GetPixelSpan();
                for (var y = 0; y < map.Height; y++)
                for (var x = 0; x < map.Width; x++)
                    atlasPixels[(direction * map.Height + y) * atlas.Width + x] = pixels[y * map.Width + x];
            }
            finally
            {
                foreach (var anatomy in shapes) { anatomy.Shape.Dispose(); anatomy.Anchor.Dispose(); }
            }
        }
        if (!changed) return new Map(null, Vector2.One);
        var texture = (OwnedTexture) Texture.LoadFromImage(atlas, "clothing-body-fit", new TextureLoadParameters
        { Srgb = false, SampleParameters = new TextureSampleParameters { Filter = false } });
        return new Map(texture, new Vector2((width + padding * 2f) / width, (height + padding * 2f) / height));

        void Composite(Image<Rgba32> output, SpriteComponent.Layer layer, RSI.State rsi, int worldDirection, Matrix3x2 targetMatrix,
            int frame = 0, SpriteComponent.Layer? mapLayer = null, Vector2i offset = default)
        {
            var direction = DirectionFor(layer, rsi, worldDirection);
            var image = frames.Read(rsi, direction, frame);
            var matrixDirection = rsi.RsiDirections == RsiDirectionType.Dir1 ? RsiDirection.South :
                rsi.RsiDirections == RsiDirectionType.Dir4 ? ((RsiDirection) worldDirection).RoundToCardinal() : (RsiDirection) worldDirection;
            layer.GetLayerDrawMatrix(matrixDirection, out var matrix);
            if (!Matrix3x2.Invert(matrix, out var inverse)) return;
            var relative = targetMatrix * inverse;
            var pixels = image.GetPixelSpan();
            // LuaM Start
            var map = mapLayer?.ActualState is { } mapState
                ? frames.Read(mapState, DirectionFor(mapLayer, mapState, worldDirection), 0)
                : null;
            var mapPixels = map != null ? map.GetPixelSpan() : default;
            var outputPixels = output.GetPixelSpan();
            for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var p = Vector2.Transform(new Vector2((x + .5f - width / 2f) / EyeManager.PixelsPerMeter,
                    (height / 2f - y - .5f) / EyeManager.PixelsPerMeter), relative);
                var sx = (int) MathF.Floor(p.X * EyeManager.PixelsPerMeter + image.Width / 2f) - offset.X;
                var sy = (int) MathF.Floor(image.Height / 2f - p.Y * EyeManager.PixelsPerMeter) - offset.Y;
                if (map != null)
                {
                    var mx = sx + (map.Width - image.Width) / 2;
                    var my = sy + (map.Height - image.Height) / 2;
                    if (mx >= 0 && mx < map.Width && my >= 0 && my < map.Height)
                    {
                        var sample = mapPixels[my * map.Width + mx];
                        if (sample.A < 128) continue;
                        sx += sample.R - 128;
                        sy += sample.G - 128;
                    }
                }
                // LuaM End
                if (sx >= 0 && sy >= 0 && sx < image.Width && sy < image.Height && pixels[sy * image.Width + sx].A >= 128)
                    outputPixels[y * output.Width + x] = new Rgba32(255, 255, 255, 255);
            }
        }
    }

    private static int DirectionFor(SpriteComponent.Layer layer, RSI.State state, int worldDirection)
    {
        if (state.RsiDirections == RsiDirectionType.Dir1) return 0;
        var direction = (RsiDirection) worldDirection;
        if (state.RsiDirections == RsiDirectionType.Dir4) direction = DirExt.RoundToCardinal(direction);
        return (int) direction.OffsetRsiDir(layer.DirOffset);
    }

    public void ClearSlot(EntityUid uid, string slot)
    {
        if (!_fits.TryGetValue(uid, out var fits)) return;
        TryComp<SpriteComponent>(uid, out var sprite);
        for (var i = fits.Count - 1; i >= 0; i--)
        {
            var fit = fits[i];
            if (fit.Slot != slot) continue;
            if (sprite != null)
            {
                if (sprite.LayerMapTryGet(fit.Helper, out var helper)) _sprites.RemoveLayer((uid, sprite), helper);
                if (sprite.LayerMapTryGet(fit.Key, out var index) && ReferenceEquals(sprite[index], fit.Layer))
                {
                    sprite.LayerSetScale(index, fit.Scale);
                    // LuaM - unshaded is a special sprite flag and has no shader instance.
                    if (fit.OriginalShaderId?.Id == "unshaded")
                        sprite.LayerSetShader(index, "unshaded");
                    else
                        sprite.LayerSetShader(index, fit.OriginalShader, fit.OriginalShaderId?.Id);
                    if (fit.Displacement != null) fit.Displacement.Visible = fit.DisplacementVisible;
                }
            }
            fit.Revealed.Remove(fit.Helper);
            fit.Shader.Dispose();
            fit.Map.Users--;
            fit.Map.LastUse = ++_lastUse;
            fits.RemoveAt(i);
        }
        if (fits.Count == 0) _fits.Remove(uid);
        TrimCache();
    }

    private void Clear(EntityUid uid)
    {
        if (!_fits.TryGetValue(uid, out var fits)) return;
        foreach (var slot in fits.Select(f => f.Slot).Distinct().ToArray()) ClearSlot(uid, slot);
        TrimCache();
    }

    private void TrimCache()
    {
        if (_maps.Count <= IdleCacheLimit) return;
        // LuaM Start
        // Copied sprites (e.g. drag previews) can still hold the texture through a duplicate
        // shader. Let OwnedTexture release it when the last reference is gone.
        var idle = _maps.Where(p => p.Value.Users == 0).ToArray();
        if (idle.Length <= IdleCacheLimit) return;
        foreach (var pair in idle.OrderBy(p => p.Value.LastUse).Take(idle.Length - IdleCacheLimit))
            _maps.Remove(pair.Key);
        // LuaM End
    }

    public override void Shutdown()
    {
        EntityManager.ComponentRemoved -= OnComponentRemoved;
        foreach (var uid in _fits.Keys.ToArray()) Clear(uid);
        foreach (var map in _maps.Values) map.Texture?.Dispose();
        _maps.Clear();
        base.Shutdown();
    }
}
