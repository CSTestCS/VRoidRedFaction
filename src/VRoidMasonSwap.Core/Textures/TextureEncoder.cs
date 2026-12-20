using System.Numerics;
using VRoidMasonSwap.Core.Formats;
using VRoidMasonSwap.Core.Vrm;

namespace VRoidMasonSwap.Core.Textures;

/// <summary>Mip generation and DXT1/DXT3/DXT5/A8R8G8B8 encoding for replacing textures inside .gpeg_pc files.</summary>
public static class TextureEncoder
{
    public static List<RgbaImage> MipChain(RgbaImage top, int levels)
    {
        var chain = new List<RgbaImage> { top };
        for (var m = 1; m < levels; m++)
        {
            var src = chain[^1];
            var w = Math.Max(1, src.Width / 2);
            var h = Math.Max(1, src.Height / 2);
            var dst = new RgbaImage(w, h);
            for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                for (var c = 0; c < 4; c++)
                {
                    int sum = 0, n = 0;
                    for (var dy = 0; dy < 2; dy++)
                    for (var dx = 0; dx < 2; dx++)
                    {
                        var sx = Math.Min(src.Width - 1, x * 2 + dx);
                        var sy = Math.Min(src.Height - 1, y * 2 + dy);
                        sum += src.Pixels[(sy * src.Width + sx) * 4 + c];
                        n++;
                    }
                    dst.Pixels[(y * w + x) * 4 + c] = (byte)((sum + n / 2) / n);
                }
            }
            chain.Add(dst);
        }
        return chain;
    }

    /// <summary>Encode a full mip chain, exactly <paramref name="frameSize"/> bytes long (zero padded).</summary>
    public static byte[] EncodeFrame(RgbaImage top, PegFile.Texture t)
    {
        if (!PegFile.CanEncode(t.Format)) throw new NotSupportedException($"Texture format {t.Format} is not supported");
        var data = new byte[t.FrameSize];
        var pos = 0;
        foreach (var level in MipChain(Resize(top, t.Width, t.Height), Math.Max(1, (int)t.MipLevels)))
        {
            var bytes = t.Format switch
            {
                PegFile.Format.Dxt1 => EncodeBc(level, 8),
                PegFile.Format.Dxt3 => EncodeBc(level, 16, explicitAlpha: true),
                PegFile.Format.Dxt5 => EncodeBc(level, 16),
                PegFile.Format.Argb8888 => EncodeBgra(level),
                _ => throw new NotSupportedException(),
            };
            if (pos + bytes.Length > data.Length) throw new InvalidOperationException($"Mip chain of {t.Name} does not fit its frame");
            Array.Copy(bytes, 0, data, pos, bytes.Length);
            pos += bytes.Length;
        }
        return data;
    }

    public static RgbaImage Resize(RgbaImage src, int w, int h)
    {
        if (src.Width == w && src.Height == h) return src;
        var dst = new RgbaImage(w, h);
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            // Area average when shrinking, bilinear when growing.
            float x0 = x * (float)src.Width / w, x1 = (x + 1) * (float)src.Width / w;
            float y0 = y * (float)src.Height / h, y1 = (y + 1) * (float)src.Height / h;
            Vector4 acc = Vector4.Zero; var n = 0;
            for (var sy = (int)y0; sy < Math.Max((int)y0 + 1, (int)MathF.Ceiling(y1)); sy++)
            for (var sx = (int)x0; sx < Math.Max((int)x0 + 1, (int)MathF.Ceiling(x1)); sx++)
            {
                acc += src.Texel(Math.Min(sx, src.Width - 1), Math.Min(sy, src.Height - 1));
                n++;
            }
            Put(dst, x, y, acc / n);
        }
        return dst;
    }

    public static void Put(RgbaImage img, int x, int y, Vector4 c)
    {
        var o = (y * img.Width + x) * 4;
        img.Pixels[o] = ToByte(c.X); img.Pixels[o + 1] = ToByte(c.Y); img.Pixels[o + 2] = ToByte(c.Z); img.Pixels[o + 3] = ToByte(c.W);
    }

    private static byte ToByte(float v) => (byte)Math.Clamp((int)MathF.Round(v * 255f), 0, 255);

    private static byte[] EncodeBgra(RgbaImage img)
    {
        var r = new byte[img.Width * img.Height * 4];
        for (var i = 0; i < img.Width * img.Height; i++)
        {
            r[i * 4] = img.Pixels[i * 4 + 2];
            r[i * 4 + 1] = img.Pixels[i * 4 + 1];
            r[i * 4 + 2] = img.Pixels[i * 4];
            r[i * 4 + 3] = img.Pixels[i * 4 + 3];
        }
        return r;
    }

    private static byte[] EncodeBc(RgbaImage img, int blockBytes, bool explicitAlpha = false)
    {
        var bw = (img.Width + 3) / 4;
        var bh = (img.Height + 3) / 4;
        var output = new byte[bw * bh * blockBytes];
        var block = new Vector4[16];
        var alpha = new byte[16];
        Parallel.For(0, bh, by =>
        {
            var blk = new Vector4[16];
            var alp = new byte[16];
            for (var bx = 0; bx < bw; bx++)
            {
                for (var i = 0; i < 16; i++)
                {
                    var x = Math.Min(img.Width - 1, bx * 4 + (i & 3));
                    var y = Math.Min(img.Height - 1, by * 4 + (i >> 2));
                    var o = (y * img.Width + x) * 4;
                    blk[i] = new Vector4(img.Pixels[o], img.Pixels[o + 1], img.Pixels[o + 2], 0);
                    alp[i] = img.Pixels[o + 3];
                }
                var dst = (by * bw + bx) * blockBytes;
                if (blockBytes == 16)
                {
                    if (explicitAlpha) EncodeAlphaExplicit(alp, output, dst);
                    else EncodeAlphaBlock(alp, output, dst);
                    EncodeColorBlock(blk, output, dst + 8);
                }
                else EncodeColorBlock(blk, output, dst);
            }
        });
        _ = block; _ = alpha;
        return output;
    }

    private static ushort To565(Vector4 c)
    {
        var r = Math.Clamp((int)MathF.Round(c.X * 31f / 255f), 0, 31);
        var g = Math.Clamp((int)MathF.Round(c.Y * 63f / 255f), 0, 63);
        var b = Math.Clamp((int)MathF.Round(c.Z * 31f / 255f), 0, 31);
        return (ushort)((r << 11) | (g << 5) | b);
    }

    private static Vector4 From565(ushort v)
    {
        var r = (v >> 11) & 31; var g = (v >> 5) & 63; var b = v & 31;
        return new Vector4((r << 3) | (r >> 2), (g << 2) | (g >> 4), (b << 3) | (b >> 2), 0);
    }

    /// <summary>BC1 colour block (4-colour mode), endpoints from the principal axis of the block's colours.</summary>
    private static void EncodeColorBlock(Vector4[] px, byte[] dst, int o)
    {
        var mean = Vector4.Zero;
        foreach (var p in px) mean += p;
        mean /= 16f;
        // Principal axis by power iteration on the covariance matrix.
        float cxx = 0, cxy = 0, cxz = 0, cyy = 0, cyz = 0, czz = 0;
        foreach (var p in px)
        {
            var d = p - mean;
            cxx += d.X * d.X; cxy += d.X * d.Y; cxz += d.X * d.Z; cyy += d.Y * d.Y; cyz += d.Y * d.Z; czz += d.Z * d.Z;
        }
        var axis = new Vector3(1, 1, 1);
        for (var i = 0; i < 8; i++)
        {
            axis = new Vector3(cxx * axis.X + cxy * axis.Y + cxz * axis.Z, cxy * axis.X + cyy * axis.Y + cyz * axis.Z, cxz * axis.X + cyz * axis.Y + czz * axis.Z);
            var len = axis.Length();
            if (len < 1e-6f) { axis = new Vector3(0.577f); break; }
            axis /= len;
        }
        float minT = float.MaxValue, maxT = float.MinValue;
        foreach (var p in px)
        {
            var t = Vector3.Dot(new Vector3(p.X - mean.X, p.Y - mean.Y, p.Z - mean.Z), axis);
            minT = MathF.Min(minT, t); maxT = MathF.Max(maxT, t);
        }
        var a3 = new Vector4(axis, 0);
        var c0 = To565(Vector4.Clamp(mean + a3 * maxT, Vector4.Zero, new Vector4(255)));
        var c1 = To565(Vector4.Clamp(mean + a3 * minT, Vector4.Zero, new Vector4(255)));
        if (c0 < c1) (c0, c1) = (c1, c0);
        uint indices = 0;
        if (c0 != c1)
        {
            var e0 = From565(c0); var e1 = From565(c1);
            var palette = new[] { e0, e1, (2 * e0 + e1) / 3f, (e0 + 2 * e1) / 3f };
            for (var i = 0; i < 16; i++)
            {
                var best = 0; var bestD = float.MaxValue;
                for (var k = 0; k < 4; k++)
                {
                    var d = Vector4.DistanceSquared(px[i], palette[k]);
                    if (d < bestD) { bestD = d; best = k; }
                }
                indices |= (uint)best << (i * 2);
            }
        }
        dst[o] = (byte)c0; dst[o + 1] = (byte)(c0 >> 8);
        dst[o + 2] = (byte)c1; dst[o + 3] = (byte)(c1 >> 8);
        dst[o + 4] = (byte)indices; dst[o + 5] = (byte)(indices >> 8); dst[o + 6] = (byte)(indices >> 16); dst[o + 7] = (byte)(indices >> 24);
    }

    /// <summary>BC3 alpha block, 8-value interpolation mode.</summary>
    private static void EncodeAlphaBlock(byte[] a, byte[] dst, int o)
    {
        byte max = a.Max(), min = a.Min();
        dst[o] = max; dst[o + 1] = min;
        ulong bits = 0;
        if (max != min)
        {
            var palette = new float[8];
            palette[0] = max; palette[1] = min;
            for (var k = 1; k < 7; k++) palette[k + 1] = ((7 - k) * max + k * min) / 7f;
            for (var i = 0; i < 16; i++)
            {
                var best = 0; var bestD = float.MaxValue;
                for (var k = 0; k < 8; k++)
                {
                    var d = MathF.Abs(a[i] - palette[k]);
                    if (d < bestD) { bestD = d; best = k; }
                }
                bits |= (ulong)best << (i * 3);
            }
        }
        for (var i = 0; i < 6; i++) dst[o + 2 + i] = (byte)(bits >> (i * 8));
    }

    private static void EncodeAlphaExplicit(byte[] a, byte[] dst, int o)
    {
        for (var i = 0; i < 8; i++)
        {
            var lo = (a[i * 2] * 15 + 127) / 255;
            var hi = (a[i * 2 + 1] * 15 + 127) / 255;
            dst[o + i] = (byte)(lo | (hi << 4));
        }
    }
}
