using System.Numerics;
using VRoidMasonSwap.Core.Vrm;

namespace VRoidMasonSwap.Core.Mesh;

/// <summary>
/// Small software renderer for the preview panel: front and side views of the converted avatar standing next
/// to Mason's skeleton, with a z-buffer and simple lighting. Pure managed code so it can be tested anywhere.
/// </summary>
public static class PreviewRenderer
{
    public static RgbaImage Render(PreviewData d, int width, int height)
    {
        var img = new RgbaImage(width, height);
        // background
        for (var y = 0; y < height; y++)
        {
            var t = y / (float)height;
            var c = Vector3.Lerp(new Vector3(52, 40, 38), new Vector3(24, 20, 22), t);
            for (var x = 0; x < width; x++) Put(img, x, y, c);
        }
        if (d.Positions.Length == 0) return img;

        var up = d.Up; var left = d.Left; var fwd = d.Forward;
        var ups = d.Positions.Select(p => Vector3.Dot(p, up)).ToArray();
        float minUp = ups.Min(), maxUp = ups.Max();
        var bodyH = MathF.Max(1e-4f, maxUp - minUp);
        var margin = 0.06f * height;
        var half = width / 2;
        // Frame the body: medians and percentiles ignore large accessories and far-away helper bones (camera).
        static float Median(IEnumerable<float> v) { var a = v.OrderBy(x => x).ToArray(); return a[a.Length / 2]; }
        var centre = Median(d.Positions.Select(p => Vector3.Dot(p, left))) * left + Median(d.Positions.Select(p => Vector3.Dot(p, fwd))) * fwd;
        var framePoints = d.Bones.Length >= 8 ? d.Bones : d.Positions;
        var reach = framePoints.Select(p => { var q = p - centre; return MathF.Max(MathF.Abs(Vector3.Dot(q, left)), MathF.Abs(Vector3.Dot(q, fwd))); })
            .OrderBy(x => x).ToArray();
        var extent = MathF.Max(1e-4f, reach[(int)((reach.Length - 1) * 0.95f)] * 1.15f);
        var scale = MathF.Min((height - 2 * margin) / bodyH, (half / 2f - margin * 0.5f) / extent);

        var zbuf = new float[width * height];
        Array.Fill(zbuf, float.MinValue);

        // view 0: front (viewer looks at the avatar's face), view 1: side (avatar's left side)
        for (var view = 0; view < 2; view++)
        {
            // Viewer stands in front of the avatar (view 0) or at its left side (view 1).
            Vector3 toViewer = view == 0 ? fwd : left;
            var right = Vector3.Cross(-toViewer, up); // screen right as seen by that viewer
            var cx = half * view + half / 2f;
            Vector3 Project(Vector3 p)
            {
                var q = p - centre;
                return new Vector3(cx + Vector3.Dot(q, right) * scale, height - margin - (Vector3.Dot(p, up) - minUp) * scale, Vector3.Dot(q, toViewer));
            }
            var light = Vector3.Normalize(toViewer * 0.8f + up * 0.5f + right * 0.3f);
            var proj = d.Positions.Select(Project).ToArray();
            foreach (var (a, b, c) in d.Triangles)
            {
                var n = Vector3.Cross(d.Positions[b] - d.Positions[a], d.Positions[c] - d.Positions[a]);
                if (n.LengthSquared() < 1e-20f) continue;
                n = Vector3.Normalize(n);
                // Draw both sides (thin cloth, hair cards), lit by the side facing the viewer.
                if (Vector3.Dot(n, toViewer) < 0) n = -n;
                var shade = 0.35f + 0.65f * MathF.Max(0, Vector3.Dot(n, light));
                var col = (d.Colors[a] + d.Colors[b] + d.Colors[c]) / 3 * 255f * shade; // colours are 0..1
                Raster(img, zbuf, proj[a], proj[b], proj[c], col, x => x >= half * view && x < half * (view + 1));
            }
            // skeleton overlay
            for (var i = 0; i < d.Bones.Length; i++)
            {
                var p = d.BoneParents[i];
                if (p < 0 || p >= d.Bones.Length) continue;
                if (Vector3.Distance(d.Bones[p], d.Bones[i]) > bodyH * 0.6f) continue; // helper bones such as a camera
                var lo = half * view; var hi = half * (view + 1);
                Line(img, Project(d.Bones[p]), Project(d.Bones[i]), new Vector3(90, 220, 255), x => x >= lo && x < hi);
            }
        }
        return img;
    }

    private static void Raster(RgbaImage img, float[] z, Vector3 a, Vector3 b, Vector3 c, Vector3 colour, Func<int, bool> clip)
    {
        var minX = (int)MathF.Max(0, MathF.Floor(MathF.Min(a.X, MathF.Min(b.X, c.X))));
        var maxX = (int)MathF.Min(img.Width - 1, MathF.Ceiling(MathF.Max(a.X, MathF.Max(b.X, c.X))));
        var minY = (int)MathF.Max(0, MathF.Floor(MathF.Min(a.Y, MathF.Min(b.Y, c.Y))));
        var maxY = (int)MathF.Min(img.Height - 1, MathF.Ceiling(MathF.Max(a.Y, MathF.Max(b.Y, c.Y))));
        var area = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
        if (MathF.Abs(area) < 1e-6f) return;
        for (var y = minY; y <= maxY; y++)
        for (var x = minX; x <= maxX; x++)
        {
            if (!clip(x)) continue;
            float px = x + 0.5f, py = y + 0.5f;
            var w0 = ((b.X - px) * (c.Y - py) - (b.Y - py) * (c.X - px)) / area;
            var w1 = ((c.X - px) * (a.Y - py) - (c.Y - py) * (a.X - px)) / area;
            var w2 = 1 - w0 - w1;
            if (w0 < 0 || w1 < 0 || w2 < 0) continue;
            var depth = w0 * a.Z + w1 * b.Z + w2 * c.Z;
            var i = y * img.Width + x;
            if (depth <= z[i]) continue;
            z[i] = depth;
            Put(img, x, y, colour);
        }
    }

    private static void Line(RgbaImage img, Vector3 a, Vector3 b, Vector3 colour, Func<int, bool> clip)
    {
        var steps = (int)MathF.Max(1, MathF.Max(MathF.Abs(b.X - a.X), MathF.Abs(b.Y - a.Y)));
        for (var s = 0; s <= steps; s++)
        {
            var p = Vector3.Lerp(a, b, s / (float)steps);
            var x = (int)p.X; var y = (int)p.Y;
            if (x >= 0 && y >= 0 && x < img.Width && y < img.Height && clip(x)) Put(img, x, y, colour);
        }
    }

    private static void Put(RgbaImage img, int x, int y, Vector3 c)
    {
        var o = (y * img.Width + x) * 4;
        img.Pixels[o] = (byte)Math.Clamp(c.X, 0, 255);
        img.Pixels[o + 1] = (byte)Math.Clamp(c.Y, 0, 255);
        img.Pixels[o + 2] = (byte)Math.Clamp(c.Z, 0, 255);
        img.Pixels[o + 3] = 255;
    }
}
