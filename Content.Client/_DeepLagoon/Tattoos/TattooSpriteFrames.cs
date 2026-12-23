// Ported from DeepLagoon by Nebula.
using System.Linq;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Shared.Graphics.RSI;
using Robust.Shared.Utility;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Content.Client._DeepLagoon.Tattoos;

// LuaM Start
/// <summary>Decode each source sheet once per fitting pass, even for long animations.</summary>
internal sealed class TattooSpriteFrames(IResourceCache resources) : IDisposable
{
    private readonly Dictionary<RSI.State, Sheet> _sheets = new();
    private readonly Dictionary<AtlasTexture, Image<Rgba32>> _frames = new();

    private sealed class Sheet(RSI.State state, Image<Rgba32> image, bool packed, int left, int top, int columns)
    {
        public readonly Image<Rgba32> Image = image;

        public Rectangle Region(UIBox2 selected)
        {
            var size = state.Size;
            if (packed)
                return new Rectangle((int) selected.Left - left, (int) selected.Top - top, size.X, size.Y);

            // Robust folds directional delays. Physical atlas offsets retain the original PNG index.
            int Index(UIBox2 box) => ((int) box.Top - top) / size.Y * columns + ((int) box.Left - left) / size.X;
            var index = Index(selected) - Index(((AtlasTexture) state.Frame0).SubRegion);
            var stride = Image.Width / size.X;
            return new Rectangle(index % stride * size.X, index / stride * size.Y, size.X, size.Y);
        }
    }

    public Image<Rgba32> Read(RSI.State state, int direction, int frame)
    {
        var texture = (AtlasTexture) state.GetFrame((RsiDirection) direction, frame);
        if (_frames.TryGetValue(texture, out var result))
            return result;

        if (!_sheets.TryGetValue(state, out var sheet))
        {
            var regions = state.RSI.SelectMany(s => s.Icons).SelectMany(d => d)
                .Cast<AtlasTexture>().Select(t => t.SubRegion).ToArray();
            var left = (int) regions.Min(r => r.Left);
            var top = (int) regions.Min(r => r.Top);
            var columns = ((int) regions.Max(r => r.Right) - left) / state.Size.X;
            var root = state.RSI.Path;
            var packed = !resources.TryContentFileRead(root / (state.StateId.Name + ".png"), out var stream);
            using var input = stream ?? resources.ContentFileRead(root.WithExtension("rsic"));
            sheet = new Sheet(state, Image.Load<Rgba32>(input), packed, left, top, columns);
            _sheets.Add(state, sheet);
        }

        var region = sheet.Region(texture.SubRegion);
        result = sheet.Image.Clone(context => context.Crop(region));
        _frames.Add(texture, result);
        return result;
    }

    public void Dispose()
    {
        foreach (var frame in _frames.Values)
            frame.Dispose();
        foreach (var sheet in _sheets.Values)
            sheet.Image.Dispose();
    }
}
// LuaM End
