using VRoidMasonSwap.Core.IO;

namespace VRoidMasonSwap.Core.Formats;

/// <summary>
/// Texture document: .cpeg_pc / .cvbm_pc (header + entry table + names) with pixel data in .gpeg_pc / .gvbm_pc.
/// Layout reference: RFGM.Formats rfg_cpeg.ksy (MIT).
/// Textures are only ever replaced with data of identical size, so neither file changes length.
/// </summary>
public sealed class PegFile
{
    public const uint Signature = 0x564B4547; // "GEKV"

    public enum Format : ushort
    {
        Dxt1 = 400, Dxt3 = 401, Dxt5 = 402, Rgb565 = 403, Argb1555 = 404, Argb4444 = 405, Rgb888 = 406, Argb8888 = 407, A8 = 410,
    }

    public sealed class Texture
    {
        public required string Name { get; init; }
        public uint DataOffset;
        public ushort Width, Height;
        public ushort FormatCode;
        public ushort Flags;
        public byte MipLevels;
        public uint FrameSize;
        public Format Format => (Format)FormatCode;
        public bool IsSrgb => (Flags & 0x200) != 0;
        public override string ToString() => $"{Name} {Width}x{Height} {Format} mips={MipLevels}";
    }

    public List<Texture> Textures { get; } = new();

    public static PegFile Read(byte[] cpu)
    {
        Bin.Require(Bin.U32(cpu, 0) == Signature, "Not a peg file");
        Bin.Require(Bin.U16(cpu, 4) == 10, $"Unsupported peg version {Bin.U16(cpu, 4)}");
        var numEntries = Bin.U16(cpu, 20);
        var peg = new PegFile();
        const int entriesStart = 24, entrySize = 48;
        var namesStart = entriesStart + numEntries * entrySize;
        var nameCursor = namesStart;
        for (var i = 0; i < numEntries; i++)
        {
            var o = entriesStart + i * entrySize;
            // Name offsets are unreliable in some files; names are stored in order, null separated.
            var name = Bin.CStr(cpu, nameCursor);
            nameCursor += name.Length + 1;
            peg.Textures.Add(new Texture
            {
                Name = name,
                DataOffset = Bin.U32(cpu, o),
                Width = Bin.U16(cpu, o + 4),
                Height = Bin.U16(cpu, o + 6),
                FormatCode = Bin.U16(cpu, o + 8),
                Flags = Bin.U16(cpu, o + 18),
                MipLevels = cpu[o + 27],
                FrameSize = Bin.U32(cpu, o + 28),
            });
        }
        return peg;
    }

    public Texture? Find(string name)
    {
        static string Bare(string n) => Path.GetFileNameWithoutExtension(n).ToLowerInvariant();
        return Textures.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? Textures.FirstOrDefault(t => Bare(t.Name) == Bare(name));
    }

    public static int BytesPerBlock(Format f) => f switch
    {
        Format.Dxt1 => 8,
        Format.Dxt3 or Format.Dxt5 => 16,
        _ => 0,
    };

    public static int BytesPerPixel(Format f) => f switch
    {
        Format.Argb8888 => 4,
        Format.Rgb888 => 3,
        Format.Rgb565 or Format.Argb1555 or Format.Argb4444 => 2,
        Format.A8 => 1,
        _ => 0,
    };

    /// <summary>
    /// The gpu frame of a texture is its mip chain, padded to the document's 16 byte alignment
    /// (e.g. a 32x32 DXT1 with 4 mips is 680 bytes of data stored as a 688 byte frame).
    /// </summary>
    public static bool FrameMatchesChain(Texture t)
    {
        var chain = MipChainSize(t.Format, t.Width, t.Height, t.MipLevels);
        return t.FrameSize == chain || t.FrameSize == (chain + 15) / 16 * 16;
    }

    public static bool CanEncode(Format f) => f is Format.Dxt1 or Format.Dxt3 or Format.Dxt5 or Format.Argb8888;

    /// <summary>Size of the full mip chain as laid out in the gpu file.</summary>
    public static long MipChainSize(Format f, int width, int height, int mips)
    {
        long total = 0;
        for (var m = 0; m < Math.Max(1, mips); m++)
        {
            var w = Math.Max(1, width >> m);
            var h = Math.Max(1, height >> m);
            var bpb = BytesPerBlock(f);
            total += bpb > 0 ? (long)((w + 3) / 4) * ((h + 3) / 4) * bpb : (long)w * h * BytesPerPixel(f);
        }
        return total;
    }
}
