using System.IO.Compression;
using VRoidMasonSwap.Core.Vrm;

namespace VRoidMasonSwap.Tests;

/// <summary>Minimal PNG writer so tests can save preview renders for inspection.</summary>
public static class Png
{
    public static void Save(RgbaImage img, string path)
    {
        using var f = File.Create(path);
        f.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var ihdr = new byte[13];
        BE(ihdr, 0, (uint)img.Width); BE(ihdr, 4, (uint)img.Height);
        ihdr[8] = 8; ihdr[9] = 6;
        Chunk(f, "IHDR", ihdr);
        var raw = new MemoryStream();
        for (var y = 0; y < img.Height; y++) { raw.WriteByte(0); raw.Write(img.Pixels, y * img.Width * 4, img.Width * 4); }
        var z = new MemoryStream();
        using (var zs = new ZLibStream(z, CompressionLevel.Fastest, true)) raw.WriteTo(zs);
        Chunk(f, "IDAT", z.ToArray());
        Chunk(f, "IEND", Array.Empty<byte>());
    }

    private static void BE(byte[] b, int o, uint v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4]; BE(len, 0, (uint)data.Length); s.Write(len);
        var td = System.Text.Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
        s.Write(td);
        var crc = new byte[4]; BE(crc, 0, Crc(td)); s.Write(crc);
    }

    private static uint Crc(byte[] d)
    {
        uint c = 0xFFFFFFFF;
        foreach (var b in d)
        {
            c ^= b;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        }
        return c ^ 0xFFFFFFFF;
    }
}
