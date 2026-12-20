using System.Numerics;
using VRoidMasonSwap.Core.Vrm;

namespace VRoidMasonSwap.Core.Textures;

/// <summary>
/// Packs the used part of every avatar material's texture into one atlas of a fixed size (the size of the
/// Mason texture being replaced) and remaps UVs. Relative texel density between materials is preserved.
/// </summary>
public static class AtlasBuilder
{
    public sealed class MaterialUsage
    {
        public required int Material { get; init; }
        public required List<int> Wedges { get; init; }
    }

    public sealed record Result(RgbaImage Atlas, Dictionary<int, Vector2> NewUvs);

    private const int Pad = 4;

    public static Result Build(VrmModel vrm, IReadOnlyList<Vector2> uvs, IReadOnlyList<MaterialUsage> usages, int width, int height)
    {
        var atlas = new RgbaImage(width, height);
        // Neutral fill for unused space.
        for (var i = 0; i < width * height; i++) { atlas.Pixels[i * 4] = 128; atlas.Pixels[i * 4 + 1] = 128; atlas.Pixels[i * 4 + 2] = 128; atlas.Pixels[i * 4 + 3] = 255; }
        var newUvs = new Dictionary<int, Vector2>();
        if (usages.Count == 0) return new Result(atlas, newUvs);

        // Source windows.
        var items = new List<(MaterialUsage use, RgbaImage? img, Vector2 min, Vector2 max, float w, float h)>();
        foreach (var use in usages)
        {
            var mat = vrm.Materials[use.Material];
            var img = vrm.Image(mat.ImageIndex);
            var min = new Vector2(float.MaxValue); var max = new Vector2(float.MinValue);
            foreach (var w in use.Wedges) { min = Vector2.Min(min, uvs[w]); max = Vector2.Max(max, uvs[w]); }
            if (min.X > max.X) { min = Vector2.Zero; max = Vector2.One; }
            // Keep tiny windows sane and huge (tiled) ones bounded.
            var span = max - min;
            if (span.X > 4) max.X = min.X + 4;
            if (span.Y > 4) max.Y = min.Y + 4;
            if (span.X < 1e-4f) { min.X -= 0.002f; max.X += 0.002f; }
            if (span.Y < 1e-4f) { min.Y -= 0.002f; max.Y += 0.002f; }
            float pw, ph;
            if (img == null) { pw = 8; ph = 8; }
            else { pw = MathF.Max(4, (max.X - min.X) * img.Width); ph = MathF.Max(4, (max.Y - min.Y) * img.Height); }
            items.Add((use, img, min, max, pw, ph));
        }

        // Largest uniform scale at which everything fits (shelf packing).
        float lo = 0.001f, hi = 1f;
        if (Pack(items.Select(x => (x.w, x.h)).ToList(), hi, width, height) == null)
        {
            for (var it = 0; it < 30; it++)
            {
                var mid = (lo + hi) / 2;
                if (Pack(items.Select(x => (x.w, x.h)).ToList(), mid, width, height) != null) lo = mid; else hi = mid;
            }
            hi = lo;
        }
        var rects = Pack(items.Select(x => (x.w, x.h)).ToList(), hi, width, height)
                    ?? throw new InvalidOperationException("Could not fit the avatar's textures into Mason's texture.");

        for (var i = 0; i < items.Count; i++)
        {
            var (use, img, min, max, _, _) = items[i];
            var mat = vrm.Materials[use.Material];
            var (rx, ry, rw, rh) = rects[i];
            // Bake, including a clamped border so mipmaps do not bleed between neighbours.
            Parallel.For(ry - Pad, ry + rh + Pad, y =>
            {
                if (y < 0 || y >= height) return;
                for (var x = rx - Pad; x < rx + rw + Pad; x++)
                {
                    if (x < 0 || x >= width) continue;
                    var cx = Math.Clamp(x, rx, rx + rw - 1);
                    var cy = Math.Clamp(y, ry, ry + rh - 1);
                    var u = min.X + (cx + 0.5f - rx) / rw * (max.X - min.X);
                    var v = min.Y + (cy + 0.5f - ry) / rh * (max.Y - min.Y);
                    var c = (img?.Sample(u, v) ?? Vector4.One) * mat.BaseColorFactor;
                    c.W = mat.AlphaMode switch
                    {
                        "OPAQUE" => 1f,
                        "MASK" => c.W >= mat.AlphaCutoff ? 1f : 0f,
                        _ => c.W,
                    };
                    TextureEncoder.Put(atlas, x, y, Vector4.Clamp(c, Vector4.Zero, Vector4.One));
                }
            });
            foreach (var w in use.Wedges)
            {
                var src = uvs[w];
                var tu = Math.Clamp((src.X - min.X) / (max.X - min.X), 0, 1);
                var tv = Math.Clamp((src.Y - min.Y) / (max.Y - min.Y), 0, 1);
                newUvs[w] = new Vector2((rx + tu * rw) / width, (ry + tv * rh) / height);
            }
        }
        return new Result(atlas, newUvs);
    }

    /// <summary>Shelf packing; returns pixel rects (without padding) or null when it does not fit.</summary>
    private static List<(int x, int y, int w, int h)>? Pack(List<(float w, float h)> sizes, float scale, int width, int height)
    {
        var order = Enumerable.Range(0, sizes.Count).OrderByDescending(i => sizes[i].h).ToList();
        var result = new (int x, int y, int w, int h)[sizes.Count];
        int cx = 0, cy = 0, shelf = 0;
        foreach (var i in order)
        {
            var w = Math.Max(1, (int)MathF.Ceiling(sizes[i].w * scale));
            var h = Math.Max(1, (int)MathF.Ceiling(sizes[i].h * scale));
            var bw = w + Pad * 2; var bh = h + Pad * 2;
            if (bw > width || bh > height) return null;
            if (cx + bw > width) { cx = 0; cy += shelf; shelf = 0; }
            if (cy + bh > height) return null;
            result[i] = (cx + Pad, cy + Pad, w, h);
            cx += bw;
            shelf = Math.Max(shelf, bh);
        }
        return result.ToList();
    }
}
