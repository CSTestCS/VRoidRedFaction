using System.IO.Compression;
using System.Numerics;
using System.Text;
using VRoidMasonSwap.Core.Formats;
using VRoidMasonSwap.Core.IO;

namespace VRoidMasonSwap.Tests;

/// <summary>
/// Builds a tiny fake game install in the formats the tool reads: a Biped-named Mason skeleton, a boxy
/// skinned body mesh (triangle strips, 16-bit indices, bone palette), a texture peg, a streaming table
/// and a character table. Lets the whole pipeline run without shipping any game files.
/// </summary>
public static class SyntheticGame
{
    public const uint MeshHash = 0x1234ABCD;

    public sealed record BoneDef(string Name, string? Parent, Vector3 Position);

    /// <summary>
    /// Mason's real bone list (names and order from the game's mason.rig_pc), with made-up positions: Y up,
    /// facing +Z, left = +X, 1.8 units tall, T pose. Mason has no plain upper arm / forearm bones, only twist
    /// bones. The exact parenting of those is not known, so two plausible layouts are offered.
    /// </summary>
    public static List<BoneDef> MasonSkeleton(bool chainedTwists = true)
    {
        var b = new List<BoneDef>();
        void Add(string n, string? p, float x, float y, float z) => b.Add(new BoneDef(n, p, new Vector3(x, y, z)));
        Add("root", null, 0, 0, 0);
        Add("pelvis", "root", 0, 1.0f, 0);
        Add("l-thigh", "pelvis", 0.1f, 0.95f, 0); Add("r-thigh", "pelvis", -0.1f, 0.95f, 0);
        Add("spine", "pelvis", 0, 1.1f, 0);
        Add("l-calf", "l-thigh", 0.1f, 0.5f, 0); Add("r-calf", "r-thigh", -0.1f, 0.5f, 0);
        Add("spine1", "spine", 0, 1.25f, 0);
        Add("l-foot", "l-calf", 0.1f, 0.08f, 0); Add("r-foot", "r-calf", -0.1f, 0.08f, 0);
        Add("spine2", "spine1", 0, 1.4f, 0);
        Add("l-toe0", "l-foot", 0.1f, 0.02f, 0.13f); Add("r-toe0", "r-foot", -0.1f, 0.02f, 0.13f);
        Add("neck", "spine2", 0, 1.55f, 0);
        Add("head", "neck", 0, 1.63f, 0);
        Add("l-clavicle", "spine2", 0.04f, 1.48f, 0); Add("r-clavicle", "spine2", -0.04f, 1.48f, 0);
        foreach (var (p, s) in new[] { ("l", 1f), ("r", -1f) })
        {
            // chained: clavicle > upperarmtwist1 > upperarmtwist2 > foretwist > foretwist1 > hand
            // branched: twist2 hangs off twist1, the forearm chain hangs off twist1, the hand off foretwist
            Add($"{p}-upperarmtwist1", $"{p}-clavicle", 0.18f * s, 1.48f, 0);
        }
        foreach (var (p, s) in new[] { ("l", 1f), ("r", -1f) }) Add($"{p}-upperarmtwist2", $"{p}-upperarmtwist1", 0.31f * s, 1.48f, 0);
        foreach (var (p, s) in new[] { ("l", 1f), ("r", -1f) }) Add($"{p}-foretwist", chainedTwists ? $"{p}-upperarmtwist2" : $"{p}-upperarmtwist1", 0.45f * s, 1.48f, 0);
        foreach (var (p, s) in new[] { ("l", 1f), ("r", -1f) }) Add($"{p}-foretwist1", $"{p}-foretwist", 0.58f * s, 1.48f, 0);
        foreach (var (p, s) in new[] { ("l", 1f), ("r", -1f) }) Add($"{p}-hand", chainedTwists ? $"{p}-foretwist1" : $"{p}-foretwist", 0.70f * s, 1.48f, 0);
        foreach (var (p, s) in new[] { ("l", 1f), ("r", -1f) })
        {
            for (var f = 1; f <= 4; f++) Add($"{p}-finger{f}", $"{p}-hand", 0.78f * s, 1.48f, 0.05f - f * 0.02f);
            Add($"{p}-handprop", $"{p}-hand", 0.74f * s, 1.46f, 0.03f);
            Add($"{p}-thumb1", $"{p}-hand", 0.74f * s, 1.47f, 0.06f);
        }
        foreach (var (p, s) in new[] { ("l", 1f), ("r", -1f) })
        {
            for (var f = 1; f <= 4; f++) Add($"{p}-finger{f}1", $"{p}-finger{f}", 0.83f * s, 1.48f, 0.05f - f * 0.02f);
            Add($"{p}-thumb11", $"{p}-thumb1", 0.78f * s, 1.47f, 0.09f);
        }
        Add("spinebend", "spine", 0, 1.18f, 0);
        Add("l-eye", "head", 0.03f, 1.7f, 0.08f); Add("r-eye", "head", -0.03f, 1.7f, 0.08f);
        Add("camera", "root", 0, 1.6f, -1.5f);
        return b;
    }

    /// <summary>Generic Biped-named skeleton (plain upper arm / forearm bones).</summary>
    public static List<BoneDef> Skeleton()
    {
        var bones = new List<BoneDef>
        {
            new("root", null, new Vector3(0, 0, 0)),
            new("pelvis", "root", new Vector3(0, 1.0f, 0)),
            new("spine", "pelvis", new Vector3(0, 1.1f, 0)),
            new("spine1", "spine", new Vector3(0, 1.25f, 0)),
            new("spine2", "spine1", new Vector3(0, 1.4f, 0)),
            new("neck", "spine2", new Vector3(0, 1.55f, 0)),
            new("head", "neck", new Vector3(0, 1.63f, 0)),
            new("head-vid", "head", new Vector3(0, 1.8f, 0)),
        };
        foreach (var (p, s) in new[] { ("l", 1f), ("r", -1f) })
        {
            bones.Add(new($"{p}-clavicle", "spine2", new Vector3(0.04f * s, 1.48f, 0)));
            bones.Add(new($"{p}-upperarm", $"{p}-clavicle", new Vector3(0.18f * s, 1.48f, 0)));
            bones.Add(new($"{p}-forearm", $"{p}-upperarm", new Vector3(0.45f * s, 1.48f, 0)));
            bones.Add(new($"{p}-hand", $"{p}-forearm", new Vector3(0.70f * s, 1.48f, 0)));
            bones.Add(new($"{p}-finger1", $"{p}-hand", new Vector3(0.78f * s, 1.48f, 0.02f)));
            bones.Add(new($"{p}-thigh", "pelvis", new Vector3(0.1f * s, 0.95f, 0)));
            bones.Add(new($"{p}-calf", $"{p}-thigh", new Vector3(0.1f * s, 0.5f, 0)));
            bones.Add(new($"{p}-foot", $"{p}-calf", new Vector3(0.1f * s, 0.08f, 0)));
            bones.Add(new($"{p}-toe0", $"{p}-foot", new Vector3(0.1f * s, 0.02f, 0.13f)));
        }
        return bones;
    }

    public static byte[] Rig(List<BoneDef> bones)
    {
        var names = new MemoryStream();
        var nameOffsets = new List<int>();
        foreach (var b in bones) { nameOffsets.Add((int)names.Length); names.Write(Encoding.ASCII.GetBytes(b.Name + "\0")); }
        var tagNameOffset = (int)names.Length;
        names.Write(Encoding.ASCII.GetBytes("hand-r-tag\0"));
        var n = bones.Count;
        const int numTags = 1;
        var buf = new byte[64 + n * 4 + n * 36 + numTags * 60 + names.Length];
        Encoding.ASCII.GetBytes("mason").CopyTo(buf, 0);
        Bin.W32(buf, 36, (uint)n);
        Bin.W32(buf, 40, (uint)n);
        Bin.W32(buf, 48, numTags);
        var p = 64;
        for (var i = 0; i < n; i++, p += 4) Bin.W32(buf, p, (uint)bones[i].Name.GetHashCode());
        for (var i = 0; i < n; i++, p += 36)
        {
            var b = bones[i];
            var parent = b.Parent == null ? -1 : bones.FindIndex(x => x.Name == b.Parent);
            Bin.W32(buf, p, (uint)nameOffsets[i]);
            Bin.WV3(buf, p + 4, -b.Position);
            Bin.WV3(buf, p + 16, parent < 0 ? b.Position : b.Position - bones[parent].Position);
            Bin.W32(buf, p + 28, (uint)parent);
            Bin.W32(buf, p + 32, 0xFFFFFFFF);
        }
        // one attachment tag on the right hand, rotation identity
        Bin.W32(buf, p, (uint)tagNameOffset);
        Bin.WF(buf, p + 4, 1); Bin.WF(buf, p + 20, 1); Bin.WF(buf, p + 36, 1);
        Bin.WV3(buf, p + 40, new Vector3(-0.05f, 0, 0.02f));
        Bin.W32(buf, p + 52, (uint)bones.FindIndex(x => x.Name == "r-hand"));
        Bin.W32(buf, p + 56, 0xFFFFFFFF);
        p += 60;
        names.ToArray().CopyTo(buf, p);
        return buf;
    }

    /// <summary>Boxes around each bone segment, skinned rigidly to the bone. Returns cpu + gpu mesh files.</summary>
    public static (byte[] cpu, byte[] gpu) Mesh(List<BoneDef> bones, string diffuse, string normal)
    {
        var verts = new List<CharacterMesh.Vertex>();
        var tris = new List<(int, int, int)>();
        // Non-identity palette: slot i -> rig bone (n-1-i), to exercise palette detection.
        var n = bones.Count;
        byte Slot(int rigBone) => (byte)(n - 1 - rigBone);

        void Box(Vector3 a, Vector3 b, float r, int bone)
        {
            var axis = b - a;
            var len = axis.Length();
            var d = axis / len;
            var t1 = Vector3.Normalize(Vector3.Cross(d, MathF.Abs(d.Y) > 0.9f ? Vector3.UnitX : Vector3.UnitY));
            var t2 = Vector3.Cross(d, t1);
            var corners = new Vector3[8];
            for (var i = 0; i < 8; i++)
                corners[i] = ((i & 4) != 0 ? b : a) + ((i & 1) != 0 ? r : -r) * t1 + ((i & 2) != 0 ? r : -r) * t2;
            var center = (a + b) / 2;
            int[][] faces = { new[] { 0, 1, 3, 2 }, new[] { 4, 6, 7, 5 }, new[] { 0, 4, 5, 1 }, new[] { 2, 3, 7, 6 }, new[] { 0, 2, 6, 4 }, new[] { 1, 5, 7, 3 } };
            foreach (var f in faces)
            {
                var baseIndex = verts.Count;
                var fc = (corners[f[0]] + corners[f[2]]) / 2;
                var nrm = Vector3.Normalize(fc - center);
                for (var k = 0; k < 4; k++)
                    verts.Add(new CharacterMesh.Vertex
                    {
                        Position = corners[f[k]], Normal = nrm, Tangent = new Vector4(t1, 1),
                        W0 = 255, B0 = Slot(bone), Uv = new Vector2(k is 1 or 2 ? 1 : 0, k >= 2 ? 1 : 0),
                    });
                // make both triangles face outward
                var n0 = Vector3.Cross(corners[f[1]] - corners[f[0]], corners[f[2]] - corners[f[0]]);
                if (Vector3.Dot(n0, nrm) >= 0) { tris.Add((baseIndex, baseIndex + 1, baseIndex + 2)); tris.Add((baseIndex, baseIndex + 2, baseIndex + 3)); }
                else { tris.Add((baseIndex, baseIndex + 2, baseIndex + 1)); tris.Add((baseIndex, baseIndex + 3, baseIndex + 2)); }
            }
        }

        for (var i = 0; i < n; i++)
        {
            var b = bones[i];
            if (b.Parent == null || b.Name.Contains("vid") || b.Name.Contains("camera") || b.Name.Contains("eye") || b.Name.Contains("prop") || b.Name == "spinebend") continue;
            var parent = bones.FindIndex(x => x.Name == b.Parent);
            if (bones[parent].Name == "root") continue;
            var r = b.Name.Contains("finger") || b.Name.Contains("toe") ? 0.025f : b.Name.StartsWith("spine") || b.Name == "neck" ? 0.12f : 0.05f;
            Box(bones[parent].Position, b.Position, r, parent);
        }
        Box(bones.First(x => x.Name == "head").Position, new Vector3(0, 1.8f, 0.0f), 0.1f, bones.FindIndex(x => x.Name == "head"));

        var indices = CharacterMesh.EncodeTriangles(tris, strip: true);
        // LOD1 draws the same triangles again (good enough for a synthetic file).
        var lod1 = CharacterMesh.EncodeTriangles(tris.Where((_, i) => i % 2 == 0).ToList(), strip: true);
        var allIndices = indices.Concat(lod1).ToList();

        // ---- gpu ----
        var gpu = new MemoryStream();
        var hdr = new byte[16];
        Bin.W32(hdr, 0, MeshHash);
        gpu.Write(hdr);
        foreach (var i in allIndices) gpu.Write(BitConverter.GetBytes((ushort)i));
        while (gpu.Length % 16 != 0) gpu.WriteByte(0);
        var vertsStart = (int)gpu.Length;
        foreach (var v in verts)
        {
            var o = new byte[32];
            Bin.WV3(o, 0, v.Position);
            static byte P(float x) => (byte)Math.Clamp((int)MathF.Round((x * 0.5f + 0.5f) * 255f), 0, 255);
            o[12] = P(v.Normal.X); o[13] = P(v.Normal.Y); o[14] = P(v.Normal.Z); o[15] = 255;
            o[16] = P(v.Tangent.X); o[17] = P(v.Tangent.Y); o[18] = P(v.Tangent.Z); o[19] = 255;
            o[20] = v.W0; o[24] = v.B0;
            Bin.W16(o, 28, (ushort)(short)(v.Uv.X * 1024)); Bin.W16(o, 30, (ushort)(short)(v.Uv.Y * 1024));
            gpu.Write(o);
        }
        gpu.Write(BitConverter.GetBytes(MeshHash));
        var gpuBytes = gpu.ToArray();

        // ---- cpu ----
        var cpu = new byte[4096];
        Bin.W32(cpu, 0, CharacterMesh.Signature);
        Bin.W32(cpu, 4, 4);
        var p = 112;
        var meshOff = p;
        // mesh config
        Bin.W32(cpu, p + 0, 1);
        Bin.W32(cpu, p + 4, MeshHash);
        Bin.W32(cpu, p + 12, (uint)gpuBytes.Length);
        Bin.W32(cpu, p + 16, 2);
        Bin.W32(cpu, p + 24, (uint)verts.Count);
        cpu[p + 28] = 32; cpu[p + 29] = 7; cpu[p + 30] = 1; cpu[p + 31] = 0;
        Bin.W32(cpu, p + 32, (uint)vertsStart);
        Bin.W32(cpu, p + 36, (uint)allIndices.Count);
        Bin.W32(cpu, p + 40, 16);
        cpu[p + 44] = 2; cpu[p + 45] = 0;
        Bin.W16(cpu, p + 46, 2);
        var q = Bin.Align(p + 48, 16);
        // submeshes
        for (var s = 0; s < 2; s++, q += 44)
        {
            Bin.W32(cpu, q, 1);
            Bin.WV3(cpu, q + 16, new Vector3(-1, 0, -1));
            Bin.WV3(cpu, q + 28, new Vector3(1, 2, 1));
        }
        // render blocks
        var ranges = new[] { (0, indices.Count), (indices.Count, lod1.Count) };
        foreach (var (start, count) in ranges)
        {
            Bin.W16(cpu, q, 0);
            Bin.W32(cpu, q + 4, (uint)start);
            Bin.W32(cpu, q + 8, (uint)count);
            Bin.W32(cpu, q + 12, 0);
            Bin.W32(cpu, q + 16, (uint)(verts.Count - 1));
            q += 20;
        }
        Bin.W32(cpu, q, MeshHash);
        q += 4;
        Bin.W32(cpu, p + 8, (uint)(q - p));
        q = Bin.Align(q, 16);

        // texture names
        var texNamesOff = q;
        var names = Encoding.ASCII.GetBytes(diffuse + "\0" + normal + "\0");
        names.CopyTo(cpu, q); q = Bin.Align(q + names.Length, 16);
        // material map
        var matMapOff = q; Bin.W32(cpu, q + 4, 1); q += 16;
        var matsOff = q; Bin.W32(cpu, q, (uint)(q + 16)); q += 16;
        var mo = q;
        Bin.W32(cpu, mo, 56); Bin.W32(cpu, mo + 4, 0xAAAA); Bin.W32(cpu, mo + 8, 0xBBBB); Bin.W16(cpu, mo + 16, 2);
        Bin.W32(cpu, mo + 32, 0); Bin.W32(cpu, mo + 40, 0);
        Bin.W32(cpu, mo + 44, (uint)(diffuse.Length + 1)); Bin.W32(cpu, mo + 52, 1);
        q = Bin.Align(mo + 56, 16);
        var lodOff = q; Bin.W32(cpu, q, 0); q += 16;
        var boneOff = q;
        for (var i = 0; i < n; i++) Bin.W32(cpu, q + i * 4, (uint)(n - 1 - i));
        q = Bin.Align(q + n * 4, 16);

        Bin.W32(cpu, 8, (uint)meshOff);
        Bin.W32(cpu, 16, (uint)matMapOff);
        Bin.W32(cpu, 24, (uint)matsOff);
        Bin.W32(cpu, 32, 1);
        Bin.W32(cpu, 40, (uint)texNamesOff);
        Bin.W32(cpu, 48, 1);
        Bin.W32(cpu, 56, (uint)lodOff);
        Bin.W32(cpu, 64, (uint)n);
        Bin.W32(cpu, 72, (uint)boneOff);
        Bin.W32(cpu, 88, (uint)q);
        Bin.W32(cpu, 96, (uint)q);
        return (cpu[..q], gpuBytes);
    }

    /// <summary>Peg pair holding the given textures (format codes 400/401/402/407), all mips present.</summary>
    public static (byte[] cpu, byte[] gpu) Peg(params (string name, int size, ushort format)[] textures)
    {
        var cpu = new MemoryStream();
        var header = new byte[24];
        Bin.W32(header, 0, PegFile.Signature);
        Bin.W16(header, 4, 10);
        Bin.W16(header, 20, (ushort)textures.Length);
        Bin.W16(header, 22, 16);
        cpu.Write(header);
        var gpuSize = 0L;
        foreach (var (name, size, format) in textures)
        {
            var mips = (int)Math.Log2(size) + 1;
            var chain = PegFile.MipChainSize((PegFile.Format)format, size, size, mips);
            var frame = (chain + 15) / 16 * 16;
            var e = new byte[48];
            Bin.W32(e, 0, (uint)gpuSize);
            Bin.W16(e, 4, (ushort)size); Bin.W16(e, 6, (ushort)size);
            Bin.W16(e, 8, format);
            Bin.W16(e, 18, 0x200);
            e[27] = (byte)mips;
            Bin.W32(e, 28, (uint)frame);
            cpu.Write(e);
            gpuSize += frame;
        }
        foreach (var t in textures) cpu.Write(Encoding.ASCII.GetBytes(t.name + "\0"));
        var gpu = new byte[gpuSize];
        Array.Fill(gpu, (byte)0x5A);
        return (cpu.ToArray(), gpu);
    }

    public sealed record PackEntry(string Name, byte[] Data);

    /// <summary>Packfile v3. compacted = one sync-flushed zlib stream (like str2_pc files), else plain 2048-aligned.</summary>
    public static byte[] Pack(string name, IReadOnlyList<PackEntry> entries, bool compacted, int alignment = 2048, CompressionLevel level = CompressionLevel.SmallestSize)
    {
        var header = new byte[2048];
        Bin.W32(header, 0, Packfile.Signature);
        Bin.W32(header, 4, 3);
        Encoding.ASCII.GetBytes(name).CopyTo(header, 8);
        header[332] = (byte)(compacted ? 3 : 0);
        Bin.W32(header, 340, (uint)entries.Count);
        Bin.W32(header, 348, (uint)(entries.Count * 28));
        var names = new MemoryStream();
        var nameOffsets = new List<int>();
        foreach (var e in entries) { nameOffsets.Add((int)names.Length); names.Write(Encoding.ASCII.GetBytes(e.Name + "\0")); }
        Bin.W32(header, 352, (uint)names.Length);
        var entryBlock = new byte[entries.Count * 28];
        var namesOffset = Bin.Align(2048 + entryBlock.Length, 2048);
        var dataOffset = Bin.Align(namesOffset + (int)names.Length, 2048);

        var data = new MemoryStream();
        long offset = 0;
        uint compressedTotal = 0xFFFFFFFF;
        if (compacted)
        {
            var block = new MemoryStream();
            block.Write(new byte[] { 0x78, 0xDA });
            using var deflate = new DeflateStream(block, level, leaveOpen: true);
            for (var i = 0; i < entries.Count; i++)
            {
                var before = i == 0 ? 0 : block.Length; // first entry includes the zlib header
                deflate.Write(entries[i].Data);
                var end = offset + entries[i].Data.Length;
                var next = i < entries.Count - 1 ? Bin.Align(end, alignment) : end;
                if (next > end) deflate.Write(new byte[next - end]);
                deflate.Flush();
                WriteEntry(entryBlock, i, nameOffsets[i], offset, entries[i].Data.Length, (uint)(block.Length - before));
                offset = next;
            }
            var bytes = block.ToArray();
            data.Write(bytes);
            compressedTotal = (uint)bytes.Length;
        }
        else
        {
            for (var i = 0; i < entries.Count; i++)
            {
                data.Position = offset;
                data.Write(entries[i].Data);
                WriteEntry(entryBlock, i, nameOffsets[i], offset, entries[i].Data.Length, 0xFFFFFFFF);
                var end = offset + entries[i].Data.Length;
                offset = i < entries.Count - 1 ? Bin.Align(end, alignment) : end;
            }
        }
        Bin.W32(header, 356, (uint)offset);
        Bin.W32(header, 360, compressedTotal);
        var file = new byte[dataOffset + data.Length];
        Bin.W32(header, 344, (uint)file.Length);
        header.CopyTo(file, 0);
        entryBlock.CopyTo(file, 2048);
        names.ToArray().CopyTo(file, namesOffset);
        data.ToArray().CopyTo(file, dataOffset);
        return file;
    }

    private static void WriteEntry(byte[] block, int i, int nameOffset, long offset, int size, uint compSize)
    {
        var o = i * 28;
        Bin.W32(block, o, (uint)nameOffset);
        Bin.W32(block, o + 8, (uint)offset);
        Bin.W32(block, o + 12, (uint)(i * 7919));
        Bin.W32(block, o + 16, (uint)size);
        Bin.W32(block, o + 20, compSize);
    }

    /// <summary>asm_pc with one container describing a str2.</summary>
    public static byte[] Asm(string containerName, Packfile str2, IReadOnlyList<string> primitives)
    {
        var ms = new MemoryStream();
        void U16(int v) => ms.Write(BitConverter.GetBytes((ushort)v));
        void U32(uint v) => ms.Write(BitConverter.GetBytes(v));
        void Str(string s) { U16(s.Length); ms.Write(Encoding.ASCII.GetBytes(s)); }
        U32(AsmFile.Signature); U16(5); U16(1);
        Str(containerName);
        ms.WriteByte(2); U16(0x80); U16(primitives.Count);
        U32((uint)str2.DataBlockOffset);
        var sizes = new List<uint>();
        var prims = new List<(string, uint, uint)>();
        foreach (var p in primitives)
        {
            var cpu = (uint)str2.Find(p)!.Data.Length;
            var gpuName = PairedFiles.GpuNameFor(p);
            var gpu = gpuName != null && str2.Find(gpuName) is { } g ? (uint)g.Data.Length : 0;
            sizes.Add(cpu); if (gpu != 0) sizes.Add(gpu);
            prims.Add((p, cpu, gpu));
        }
        U32((uint)sizes.Count);
        U32(str2.HeaderCompressedDataSize);
        foreach (var s in sizes) U32(s);
        foreach (var (p, c, g) in prims) { Str(p); ms.Write(new byte[] { 1, 0, 0, 0 }); U32(c); U32(g); }
        return ms.ToArray();
    }

    public const string CharacterXtbl =
        "<root>\r\n<Table>\r\n" +
        "\t<Character>\r\n\t\t<Name>rfg_PC</Name>\r\n\t\t<Model>\r\n\t\t\t<Filename>Mason.cmeshx</Filename>\r\n\t\t</Model>\r\n" +
        "\t\t<Rig>\r\n\t\t\t<Filename>Mason.rigx</Filename>\r\n\t\t</Rig>\r\n" +
        "\t\t<Props>\r\n\t\t\t<Prop>\r\n\t\t\t\t<Name>Torso</Name>\r\n\t\t\t\t<Item>\r\n\t\t\t\t\t<Name>Mason_Coat</Name>\r\n\t\t\t\t\t<Chance>100</Chance>\r\n\t\t\t\t</Item>\r\n\t\t\t\t<Chance>100</Chance>\r\n\t\t\t</Prop>\r\n\t\t</Props>\r\n" +
        "\t\t<Heads>\r\n\t\t\t<Head>\r\n\t\t\t\t<Base_Head>mason_head</Base_Head>\r\n\t\t\t</Head>\r\n\t\t</Heads>\r\n" +
        "\t</Character>\r\n" +
        "\t<Character>\r\n\t\t<Name>guerrilla_01</Name>\r\n\t\t<Model>\r\n\t\t\t<Filename>guerrilla.cmeshx</Filename>\r\n\t\t</Model>\r\n" +
        "\t\t<Heads>\r\n\t\t\t<Head>\r\n\t\t\t\t<Base_Head>base_hires_head</Base_Head>\r\n\t\t\t</Head>\r\n\t\t</Heads>\r\n\t</Character>\r\n" +
        "</Table>\r\n</root>\r\n";

    /// <summary>Writes a complete fake install to <paramref name="root"/>.</summary>
    public static void Create(string root, bool chainedTwists = true, bool texturesElsewhere = false)
    {
        Directory.CreateDirectory(Path.Combine(root, "data"));
        File.WriteAllBytes(Path.Combine(root, "rfg.exe"), new byte[] { 0x4D, 0x5A });

        var bones = MasonSkeleton(chainedTwists);
        var (mc, mg) = Mesh(bones, "mason_body_d.tga", "mason_body_n.tga");
        var rig = Rig(bones);
        var (pc, pg) = Peg(("mason_body_d.tga", 256, 400), ("mason_body_n.tga", 128, 402));
        // As in the game: the skeleton lives in misc.vpp_pc (a "compressed" archive), not next to the mesh.
        var meshEntries = new List<PackEntry> { new("mason.ccmesh_pc", mc) };
        if (!texturesElsewhere) meshEntries.Add(new("mason.cpeg_pc", pc));
        meshEntries.Add(new("mason.gcmesh_pc", mg));
        if (!texturesElsewhere) meshEntries.Add(new("mason.gpeg_pc", pg));
        var str2Bytes = Pack("rfg_PC.str2_pc", meshEntries, compacted: true, alignment: 1);
        var str2 = Packfile.Read("rfg_PC.str2_pc", str2Bytes);
        var asm = Asm("rfg_PC", str2, meshEntries.Where(e => e.Name.StartsWith("mason.c") || e.Name.EndsWith("rig_pc")).Select(e => e.Name).ToList());
        File.WriteAllBytes(Path.Combine(root, "data", "humans.vpp_pc"), Pack("humans.vpp_pc", new[]
        {
            new PackEntry("humans.asm_pc", asm), new PackEntry("rfg_PC.str2_pc", str2Bytes), new PackEntry("readme.txt", "x"u8.ToArray()),
        }, compacted: false));
        if (texturesElsewhere)
        {
            var texStr2Bytes = Pack("mason_textures.str2_pc", new[] { new PackEntry("mason_body.cpeg_pc", pc), new PackEntry("mason_body.gpeg_pc", pg) }, compacted: true, alignment: 1);
            var texAsm = Asm("mason_textures", Packfile.Read("mason_textures.str2_pc", texStr2Bytes), new[] { "mason_body.cpeg_pc" });
            File.WriteAllBytes(Path.Combine(root, "data", "skins.vpp_pc"), Pack("skins.vpp_pc", new[]
            {
                new PackEntry("skins.asm_pc", texAsm), new PackEntry("mason_textures.str2_pc", texStr2Bytes),
            }, compacted: false));
        }
        File.WriteAllBytes(Path.Combine(root, "data", "misc.vpp_pc"), CompressedArchive.Build(new[]
        {
            new PackEntry("anims.xtbl", Encoding.ASCII.GetBytes(new string('a', 5000))), new PackEntry("mason.rig_pc", rig),
            new PackEntry("character.xtbl", Encoding.Latin1.GetBytes(CharacterXtbl)), new PackEntry("weapons.xtbl", new byte[7000]),
        }, offsetsAreCompressedPositions: true, lengthRule: 0, trailingPad: false));
        File.WriteAllBytes(Path.Combine(root, "data", "table.vpp_pc"), Pack("table.vpp_pc", new[]
        {
            new PackEntry("character.xtbl", Encoding.Latin1.GetBytes(CharacterXtbl)),
        }, compacted: true, alignment: 64));
        File.WriteAllBytes(Path.Combine(root, "data", "unrelated.vpp_pc"), Pack("unrelated.vpp_pc", new[] { new PackEntry("a.txt", new byte[100]) }, compacted: false));
    }
}

public static class CompressedArchive
{
    /// <summary>
    /// A compressed (not condensed) packfile: each entry its own zlib stream, padded to 2048 in the file.
    /// The offset / length conventions are parameters because no vanilla sample of this mode was available.
    /// </summary>
    public static byte[] Build(IReadOnlyList<SyntheticGame.PackEntry> entries, bool offsetsAreCompressedPositions, int lengthRule, bool trailingPad)
    {
        var header = new byte[2048];
        VRoidMasonSwap.Core.IO.Bin.W32(header, 0, VRoidMasonSwap.Core.Formats.Packfile.Signature);
        VRoidMasonSwap.Core.IO.Bin.W32(header, 4, 3);
        header[332] = 1;
        VRoidMasonSwap.Core.IO.Bin.W32(header, 340, (uint)entries.Count);
        VRoidMasonSwap.Core.IO.Bin.W32(header, 348, (uint)(entries.Count * 28));
        var names = new MemoryStream();
        var nameOffsets = new List<int>();
        foreach (var e in entries) { nameOffsets.Add((int)names.Length); names.Write(System.Text.Encoding.ASCII.GetBytes(e.Name + "\0")); }
        VRoidMasonSwap.Core.IO.Bin.W32(header, 352, (uint)names.Length);
        var namesOffset = VRoidMasonSwap.Core.IO.Bin.Align(2048 + entries.Count * 28, 2048);
        var dataOffset = VRoidMasonSwap.Core.IO.Bin.Align(namesOffset + (int)names.Length, 2048);
        var entryBlock = new byte[entries.Count * 28];
        var data = new MemoryStream();
        long uncompressed = 0, sizeSum = 0, padded2048 = 0;
        for (var i = 0; i < entries.Count; i++)
        {
            var ms = new MemoryStream();
            using (var z = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionLevel.Optimal, true)) z.Write(entries[i].Data);
            var comp = ms.ToArray();
            var pos = data.Length;
            data.Write(comp);
            if (i < entries.Count - 1 || trailingPad) while (data.Length % 2048 != 0) data.WriteByte(0);
            var o = i * 28;
            VRoidMasonSwap.Core.IO.Bin.W32(entryBlock, o, (uint)nameOffsets[i]);
            VRoidMasonSwap.Core.IO.Bin.W32(entryBlock, o + 8, (uint)(offsetsAreCompressedPositions ? pos : uncompressed));
            VRoidMasonSwap.Core.IO.Bin.W32(entryBlock, o + 12, (uint)(i * 31));
            VRoidMasonSwap.Core.IO.Bin.W32(entryBlock, o + 16, (uint)entries[i].Data.Length);
            VRoidMasonSwap.Core.IO.Bin.W32(entryBlock, o + 20, (uint)comp.Length);
            sizeSum += entries[i].Data.Length;
            var end = uncompressed + entries[i].Data.Length;
            uncompressed = i < entries.Count - 1 ? VRoidMasonSwap.Core.IO.Bin.Align(end, 2048) : end;
            padded2048 = uncompressed;
        }
        long lenData = lengthRule switch { 1 => sizeSum, 2 => data.Length, _ => uncompressed };
        _ = padded2048;
        VRoidMasonSwap.Core.IO.Bin.W32(header, 356, (uint)lenData);
        VRoidMasonSwap.Core.IO.Bin.W32(header, 360, (uint)data.Length);
        var file = new byte[dataOffset + data.Length];
        VRoidMasonSwap.Core.IO.Bin.W32(header, 344, (uint)file.Length);
        header.CopyTo(file, 0);
        entryBlock.CopyTo(file, 2048);
        names.ToArray().CopyTo(file, namesOffset);
        data.ToArray().CopyTo(file, dataOffset);
        return file;
    }
}
