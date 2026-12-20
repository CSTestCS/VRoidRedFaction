using System.Text;
using VRoidMasonSwap.Core.IO;

namespace VRoidMasonSwap.Core.Formats;

/// <summary>
/// .asm_pc (asset assembler, version 5). Lists the files ("primitives") held in each .str2_pc ("container")
/// together with their sizes, the container's data-block offset and compressed size. The game uses these
/// numbers to stream the container, so they must match the str2 exactly.
/// Layout reference: RFGM.Formats rfg_asm.ksy / AsmContainer.cs (MIT).
///
/// All fields we update are fixed width, so the file is patched in place and keeps its size.
/// </summary>
public sealed class AsmFile
{
    public const uint Signature = 0xBEEFFEED;

    public sealed class Primitive
    {
        public required string Name { get; init; }
        public byte Type, Allocator, Flags, SplitExtIndex;
        public uint CpuSize, GpuSize;
        internal int CpuSizePos, GpuSizePos;
    }

    public sealed class Container
    {
        public required string Name { get; init; }
        public byte Type;
        public ushort Flags;
        public uint DataOffset, CompressedSize;
        public List<uint> Sizes = new();
        public List<Primitive> Primitives = new();
        internal int DataOffsetPos, CompressedSizePos, SizesPos;
    }

    public string Name { get; }
    public List<Container> Containers { get; } = new();
    private readonly byte[] _bytes;

    private AsmFile(string name, byte[] bytes)
    {
        Name = name;
        _bytes = (byte[])bytes.Clone();
    }

    public static AsmFile Read(string name, byte[] b)
    {
        var a = new AsmFile(name, b);
        Bin.Require(Bin.U32(b, 0) == Signature, $"{name}: not an asm_pc file");
        Bin.Require(Bin.U16(b, 4) == 5, $"{name}: unsupported asm_pc version {Bin.U16(b, 4)}");
        var count = Bin.U16(b, 6);
        var p = 8;
        for (var c = 0; c < count; c++)
        {
            var nameLen = Bin.U16(b, p); p += 2;
            var container = new Container { Name = Encoding.ASCII.GetString(b, p, nameLen) };
            p += nameLen;
            container.Type = b[p]; p += 1;
            container.Flags = Bin.U16(b, p); p += 2;
            var numPrimitives = Bin.U16(b, p); p += 2;
            container.DataOffsetPos = p; container.DataOffset = Bin.U32(b, p); p += 4;
            var numSizes = Bin.U32(b, p); p += 4;
            container.CompressedSizePos = p; container.CompressedSize = Bin.U32(b, p); p += 4;
            container.SizesPos = p;
            for (var i = 0; i < numSizes; i++) { container.Sizes.Add(Bin.U32(b, p)); p += 4; }
            for (var i = 0; i < numPrimitives; i++)
            {
                var pl = Bin.U16(b, p); p += 2;
                var prim = new Primitive { Name = Encoding.ASCII.GetString(b, p, pl) };
                p += pl;
                prim.Type = b[p]; prim.Allocator = b[p + 1]; prim.Flags = b[p + 2]; prim.SplitExtIndex = b[p + 3]; p += 4;
                prim.CpuSizePos = p; prim.CpuSize = Bin.U32(b, p); p += 4;
                prim.GpuSizePos = p; prim.GpuSize = Bin.U32(b, p); p += 4;
                container.Primitives.Add(prim);
            }
            a.Containers.Add(container);
        }
        Bin.Require(p == b.Length, $"{name}: unexpected trailing data in asm_pc");
        return a;
    }

    public Container? FindContainer(string str2Name)
    {
        var bare = str2Name.EndsWith(".str2_pc", StringComparison.OrdinalIgnoreCase) ? str2Name[..^8] : str2Name;
        return Containers.FirstOrDefault(c => c.Name.Equals(bare, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Expected primitive sizes for a container, computed from the files inside the str2.
    /// Primitives are named after their cpu file; split formats store the gpu file right after it.
    /// </summary>
    public static (uint cpu, uint gpu)? SizesFor(Primitive prim, Packfile str2)
    {
        var cpu = str2.Find(prim.Name);
        if (cpu == null) return null;
        uint gpuSize = 0;
        if (prim.GpuSize != 0)
        {
            var gpuName = PairedFiles.GpuNameFor(prim.Name);
            var gpu = gpuName == null ? null : str2.Find(gpuName);
            if (gpu == null) return null;
            gpuSize = (uint)gpu.Data.Length;
        }
        return ((uint)cpu.Data.Length, gpuSize);
    }

    /// <summary>
    /// Check that a container entry describes the given str2 (used on the untouched original as a sanity check).
    /// Returns a list of mismatches, empty when everything agrees.
    /// </summary>
    public static List<string> Verify(Container c, Packfile str2)
    {
        var problems = new List<string>();
        if (c.DataOffset != (uint)str2.DataBlockOffset) problems.Add($"data offset {c.DataOffset} vs {str2.DataBlockOffset}");
        if (c.CompressedSize != str2.HeaderCompressedDataSize) problems.Add($"compressed size {c.CompressedSize} vs {str2.HeaderCompressedDataSize}");
        foreach (var p in c.Primitives)
        {
            var s = SizesFor(p, str2);
            if (s == null) { problems.Add($"primitive {p.Name} not found in {str2.Name}"); continue; }
            if (s.Value.cpu != p.CpuSize || s.Value.gpu != p.GpuSize)
                problems.Add($"primitive {p.Name} sizes {p.CpuSize}/{p.GpuSize} vs {s.Value.cpu}/{s.Value.gpu}");
        }
        return problems;
    }

    /// <summary>Update the container's numbers so they describe the (rewritten) str2.</summary>
    public void UpdateContainer(Container c, Packfile rewrittenStr2, byte[] rewrittenStr2Bytes)
    {
        var reparsed = Packfile.Read(rewrittenStr2.Name, rewrittenStr2Bytes);
        Bin.W32(_bytes, c.DataOffsetPos, (uint)reparsed.DataBlockOffset);
        Bin.W32(_bytes, c.CompressedSizePos, reparsed.HeaderCompressedDataSize);
        c.DataOffset = (uint)reparsed.DataBlockOffset;
        c.CompressedSize = reparsed.HeaderCompressedDataSize;

        var sizes = new List<uint>();
        foreach (var p in c.Primitives)
        {
            var s = SizesFor(p, rewrittenStr2) ?? throw new FormatException($"Primitive {p.Name} missing from {rewrittenStr2.Name}");
            p.CpuSize = s.cpu; p.GpuSize = s.gpu;
            Bin.W32(_bytes, p.CpuSizePos, s.cpu);
            Bin.W32(_bytes, p.GpuSizePos, s.gpu);
            if (s.cpu != 0) sizes.Add(s.cpu);
            if (s.gpu != 0) sizes.Add(s.gpu);
        }
        // The size list (when present) mirrors the primitive sizes in order: cpu, then gpu if any.
        if (c.Sizes.Count == sizes.Count)
        {
            for (var i = 0; i < sizes.Count; i++) Bin.W32(_bytes, c.SizesPos + i * 4, sizes[i]);
            c.Sizes = sizes;
        }
        else if (c.Sizes.Count != 0)
        {
            throw new FormatException($"{Name}: container {c.Name} has an unexpected size list layout");
        }
    }

    public byte[] ToBytes() => (byte[])_bytes.Clone();
}

public static class PairedFiles
{
    /// <summary>cpu/gpu file pairs differ only in the first letter of the extension: x.ccmesh_pc / x.gcmesh_pc.</summary>
    public static string? GpuNameFor(string cpuName)
    {
        var dot = cpuName.LastIndexOf('.');
        if (dot < 0 || dot + 1 >= cpuName.Length) return null;
        var ext = cpuName[(dot + 1)..];
        if (ext[0] != 'c' && ext[0] != 'C') return null;
        return cpuName[..(dot + 1)] + (char.IsUpper(ext[0]) ? "G" : "g") + ext[1..];
    }
}
