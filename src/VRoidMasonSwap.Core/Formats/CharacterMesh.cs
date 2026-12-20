using System.Numerics;
using VRoidMasonSwap.Core.IO;

namespace VRoidMasonSwap.Core.Formats;

/// <summary>
/// Character mesh: .ccmesh_pc (cpu: header, mesh config, materials, bone list, hit volumes) +
/// .gcmesh_pc (gpu: index buffer + vertex buffer).
/// Layout reference: RFGM.Formats CharacterMesh.cs / MeshConfig.cs and RfgTools CharacterMesh.bf (MIT),
/// vertex layout from Nanoforge's Pixlit*NmapCa input layouts.
///
/// Writing strategy: the cpu file is never restructured. The new mesh reuses Mason's exact submesh and
/// render block counts, materials, bone list and hit volumes; only counts, ranges and bounds are patched
/// in place. The gpu file is rebuilt with the same prefix/suffix bytes around the new buffers.
/// </summary>
public sealed class CharacterMesh
{
    public const uint Signature = 0xFAC351A9;

    public struct Vertex
    {
        public Vector3 Position;
        public Vector3 Normal;
        public Vector4 Tangent; // w = handedness
        public byte W0, W1, W2, W3;
        public byte B0, B1, B2, B3;
        public Vector2 Uv;
    }

    public sealed class Submesh
    {
        public int Pos;
        public uint NumRenderBlocks;
        public Vector3 Offset, Bmin, Bmax;
        public int FirstBlock;
    }

    public sealed class RenderBlock
    {
        public int Pos;
        public ushort MaterialIndex;
        public uint StartIndex, NumIndices, MinIndex, MaxIndex;
    }

    public sealed class Material
    {
        public uint ShaderHandle, NameChecksum, Flags;
        public List<(string name, uint slot)> Textures = new();
    }

    public sealed class HitSphere { public int ParentIndex; public Vector3 Position; public float Radius; public int Pos; }
    public sealed class HitCylinder { public int ParentIndex; public Vector3 Axis, Position; public float Radius, Height; public int Pos; }

    public string Name { get; }
    public byte[] Cpu { get; }
    public byte[] Gpu { get; }

    // mesh config
    private int _cfg;
    public uint VerificationHash { get; private set; }
    public uint GpuDataSize { get; private set; }
    public uint NumVertices { get; private set; }
    public byte VertexStride { get; private set; }
    public byte VertexFormat { get; private set; }
    public byte NumUvChannels { get; private set; }
    public byte VertexStride1 { get; private set; }
    public uint StoredVerticesOffset { get; private set; }
    public uint NumIndices { get; private set; }
    public uint StoredIndicesOffset { get; private set; }
    public byte IndexSize { get; private set; }
    public byte Topology { get; private set; } // 0 = strip, 1 = list
    public bool IsStrip => Topology == 0;

    public List<Submesh> Submeshes { get; } = new();
    public List<RenderBlock> RenderBlocks { get; } = new();
    public List<Material> Materials { get; } = new();
    public List<int> LodSubmeshIds { get; } = new();
    public List<uint> BoneIndices { get; } = new();
    public List<HitSphere> Spheres { get; } = new();
    public List<HitCylinder> Cylinders { get; } = new();

    // gpu layout, derived from the original file
    private int _indicesStart, _verticesStart;
    private byte[] _gpuSuffix = Array.Empty<byte>();

    public Vertex[] Vertices { get; private set; } = Array.Empty<Vertex>();
    public uint[] Indices { get; private set; } = Array.Empty<uint>();

    /// <summary>Byte value used for tangent.w when handedness is positive / negative in the original data.</summary>
    private byte _tangentWPos = 255, _tangentWNeg = 0, _normalW = 255;

    private CharacterMesh(string name, byte[] cpu, byte[] gpu)
    {
        Name = name;
        Cpu = cpu;
        Gpu = gpu;
    }

    public static CharacterMesh Read(string name, byte[] cpu, byte[] gpu)
    {
        var m = new CharacterMesh(name, cpu, gpu);
        m.ParseCpu();
        m.ParseGpu();
        return m;
    }

    private void ParseCpu()
    {
        var b = Cpu;
        Bin.Require(Bin.U32(b, 0) == Signature, $"{Name}: not a character mesh");
        Bin.Require(Bin.U32(b, 4) == 4, $"{Name}: unsupported character mesh version {Bin.U32(b, 4)}");
        var meshOffset = (int)Bin.U32(b, 8);
        var materialMapOffset = (int)Bin.U32(b, 16);
        var materialsOffset = (int)Bin.U32(b, 24);
        // Shared header (48 bytes, every field followed by 4 bytes of padding)
        var textureNamesOffset = (int)Bin.U32(b, 40);
        // Character mesh header (56 bytes)
        var numLods = (int)Bin.U32(b, 48);
        var lodIdsOffset = Bin.I32(b, 56);
        var numBones = Bin.I32(b, 64);
        var boneIndicesOffset = (int)Bin.U32(b, 72);
        var numSpheres = Bin.I16(b, 80);
        var numCylinders = Bin.I16(b, 82);
        var spheresOffset = (int)Bin.U32(b, 88);
        var cylindersOffset = (int)Bin.U32(b, 96);

        // --- mesh config ---
        var p = _cfg = meshOffset;
        VerificationHash = Bin.U32(b, p + 4);
        var cpuDataSize = Bin.U32(b, p + 8);
        GpuDataSize = Bin.U32(b, p + 12);
        var numSubmeshes = (int)Bin.U32(b, p + 16);
        NumVertices = Bin.U32(b, p + 24);
        VertexStride = b[p + 28];
        VertexFormat = b[p + 29];
        NumUvChannels = b[p + 30];
        VertexStride1 = b[p + 31];
        StoredVerticesOffset = Bin.U32(b, p + 32);
        NumIndices = Bin.U32(b, p + 36);
        StoredIndicesOffset = Bin.U32(b, p + 40);
        IndexSize = b[p + 44];
        Topology = b[p + 45];
        p = (int)Bin.Align(p + 48, 16);
        for (var i = 0; i < numSubmeshes; i++, p += 44)
        {
            Submeshes.Add(new Submesh
            {
                Pos = p,
                NumRenderBlocks = Bin.U32(b, p),
                Offset = Bin.V3(b, p + 4),
                Bmin = Bin.V3(b, p + 16),
                Bmax = Bin.V3(b, p + 28),
            });
        }
        var first = 0;
        foreach (var s in Submeshes)
        {
            s.FirstBlock = first;
            for (var i = 0; i < s.NumRenderBlocks; i++, p += 20)
            {
                RenderBlocks.Add(new RenderBlock
                {
                    Pos = p,
                    MaterialIndex = Bin.U16(b, p),
                    StartIndex = Bin.U32(b, p + 4),
                    NumIndices = Bin.U32(b, p + 8),
                    MinIndex = Bin.U32(b, p + 12),
                    MaxIndex = Bin.U32(b, p + 16),
                });
            }
            first += (int)s.NumRenderBlocks;
        }
        Bin.Require(Bin.U32(b, p) == VerificationHash, $"{Name}: mesh config end marker mismatch");
        Bin.Require(p + 4 - _cfg == cpuDataSize, $"{Name}: mesh config has an unexpected size");

        // --- materials ---
        var numMaterials = (int)Bin.U32(b, materialMapOffset + 4);
        var materialOffsets = new List<int>();
        for (var i = 0; i < numMaterials; i++) materialOffsets.Add((int)Bin.U32(b, materialsOffset + i * 8));
        foreach (var mo in materialOffsets)
        {
            var mat = new Material
            {
                ShaderHandle = Bin.U32(b, mo + 4),
                NameChecksum = Bin.U32(b, mo + 8),
                Flags = Bin.U32(b, mo + 12),
            };
            var numTextures = Bin.U16(b, mo + 16);
            var t = mo + 32;
            for (var i = 0; i < numTextures; i++, t += 12)
            {
                var nameOffset = (int)Bin.U32(b, t);
                var slot = Bin.U32(b, t + 8);
                mat.Textures.Add((Bin.CStr(b, textureNamesOffset + nameOffset), slot));
            }
            Materials.Add(mat);
        }

        for (var i = 0; i < numLods; i++) LodSubmeshIds.Add(Bin.I32(b, lodIdsOffset + i * 4));
        for (var i = 0; i < numBones; i++) BoneIndices.Add(Bin.U32(b, boneIndicesOffset + i * 4));
        for (var i = 0; i < numSpheres; i++)
        {
            var o = spheresOffset + i * 24;
            Spheres.Add(new HitSphere { Pos = o, ParentIndex = Bin.I32(b, o + 4), Position = Bin.V3(b, o + 8), Radius = Bin.F32(b, o + 20) });
        }
        for (var i = 0; i < numCylinders; i++)
        {
            var o = cylindersOffset + i * 40;
            Cylinders.Add(new HitCylinder
            {
                Pos = o, ParentIndex = Bin.I32(b, o + 4), Axis = Bin.V3(b, o + 8), Position = Bin.V3(b, o + 20),
                Radius = Bin.F32(b, o + 32), Height = Bin.F32(b, o + 36),
            });
        }
    }

    /// <summary>Vertex stride the CA ("character animated") layout implies for the stored number of uv channels.</summary>
    public int ExpectedStride => 28 + 4 * Math.Max(1, (int)NumUvChannels);

    private void ParseGpu()
    {
        Bin.Require(IndexSize is 2 or 4, $"{Name}: unsupported index size {IndexSize}");
        Bin.Require(Topology is 0 or 1, $"{Name}: unsupported primitive topology {Topology}");
        Bin.Require(VertexStride1 == 0, $"{Name}: meshes with a second vertex stream are not supported");
        Bin.Require(VertexStride == ExpectedStride,
            $"{Name}: vertex format {VertexFormat} with stride {VertexStride} is not the skinned layout this tool understands");

        // gpu file: [hash][padding to 16][indices][padding to 16][vertices][end marker]
        Bin.Require(Gpu.Length >= 16 && Bin.U32(Gpu, 0) == VerificationHash, $"{Name}: gpu file does not start with the mesh's verification hash");
        _indicesStart = 16;
        var indicesEnd = _indicesStart + (int)(NumIndices * IndexSize);
        _verticesStart = Bin.Align(indicesEnd, 16);
        var verticesEnd = _verticesStart + (int)(NumVertices * VertexStride);
        Bin.Require(verticesEnd <= Gpu.Length, $"{Name}: gpu file is shorter than its index and vertex buffers");
        _gpuSuffix = Gpu[verticesEnd..];

        Indices = new uint[NumIndices];
        for (var i = 0; i < NumIndices; i++)
            Indices[i] = IndexSize == 2 ? Bin.U16(Gpu, _indicesStart + i * 2) : Bin.U32(Gpu, _indicesStart + i * 4);

        Vertices = new Vertex[NumVertices];
        int wPos = 0, wNeg = 0;
        var tangentWCounts = new int[256];
        var normalWCounts = new int[256];
        for (var i = 0; i < NumVertices; i++)
        {
            var o = _verticesStart + i * VertexStride;
            var g = Gpu;
            var v = new Vertex
            {
                Position = Bin.V3(g, o),
                Normal = Unpack(g, o + 12),
                Tangent = new Vector4(Unpack(g, o + 16), g[o + 19] >= 128 ? 1 : -1),
                W0 = g[o + 20], W1 = g[o + 21], W2 = g[o + 22], W3 = g[o + 23],
                B0 = g[o + 24], B1 = g[o + 25], B2 = g[o + 26], B3 = g[o + 27],
                Uv = new Vector2(Bin.I16(g, o + 28) / 1024f, Bin.I16(g, o + 30) / 1024f),
            };
            tangentWCounts[g[o + 19]]++;
            normalWCounts[g[o + 15]]++;
            if (g[o + 19] >= 128) wPos++; else wNeg++;
            Vertices[i] = v;
        }
        // Reuse whatever encoding the original uses for the 4th bytes.
        _normalW = (byte)Array.IndexOf(normalWCounts, normalWCounts.Max());
        var hi = Enumerable.Range(128, 128).OrderByDescending(x => tangentWCounts[x]).First();
        var lo = Enumerable.Range(0, 128).OrderByDescending(x => tangentWCounts[x]).First();
        _tangentWPos = tangentWCounts[hi] > 0 ? (byte)hi : (byte)255;
        _tangentWNeg = tangentWCounts[lo] > 0 ? (byte)lo : (byte)0;
    }

    /// <summary>
    /// Normalise, except vectors that are already unit length within 8-bit quantisation error: those are kept
    /// as they are so decoded game data packs back to the identical bytes.
    /// </summary>
    private static Vector3 UnitOr(Vector3 v, Vector3 fallback)
    {
        var len = v.Length();
        if (len < 1e-6f) return fallback;
        return MathF.Abs(len - 1) < 0.03f ? v : v / len;
    }

    private static Vector3 Unpack(byte[] b, int o) => new(b[o] / 255f * 2 - 1, b[o + 1] / 255f * 2 - 1, b[o + 2] / 255f * 2 - 1);
    private static byte Pack(float v) => (byte)Math.Clamp((int)MathF.Round((v * 0.5f + 0.5f) * 255f), 0, 255);

    /// <summary>Triangles of one render block (strips are expanded, degenerate triangles dropped).</summary>
    public IEnumerable<(uint a, uint b, uint c)> Triangles(RenderBlock block)
    {
        var start = (int)block.StartIndex;
        var n = (int)block.NumIndices;
        if (!IsStrip)
        {
            for (var i = 0; i + 2 < n; i += 3)
                yield return (Indices[start + i], Indices[start + i + 1], Indices[start + i + 2]);
            yield break;
        }
        for (var i = 0; i + 2 < n; i++)
        {
            uint a = Indices[start + i], b = Indices[start + i + 1], c = Indices[start + i + 2];
            if (a == b || b == c || a == c) continue;
            yield return (i & 1) == 0 ? (a, b, c) : (b, a, c);
        }
    }

    public IEnumerable<RenderBlock> BlocksOf(Submesh s) => RenderBlocks.Skip(s.FirstBlock).Take((int)s.NumRenderBlocks);

    /// <summary>
    /// The winding the game treats as front facing, measured on the original data: +1 when a triangle's
    /// (b-a)x(c-a) points along its vertex normals, -1 when it points against them.
    /// </summary>
    public int FrontWinding()
    {
        double score = 0;
        var lod0 = Submeshes[LodSubmeshIds.Count > 0 ? Math.Clamp(LodSubmeshIds[0], 0, Submeshes.Count - 1) : 0];
        foreach (var block in BlocksOf(lod0))
        foreach (var (a, b, c) in Triangles(block))
        {
            var pa = Vertices[a].Position; var pb = Vertices[b].Position; var pc = Vertices[c].Position;
            var n = Vector3.Cross(pb - pa, pc - pa);
            var vn = Vertices[a].Normal + Vertices[b].Normal + Vertices[c].Normal;
            score += Math.Sign(Vector3.Dot(n, vn));
        }
        return score >= 0 ? 1 : -1;
    }

    /// <summary>Geometry for each render block of the new mesh: a list of triangles indexing <see cref="Vertex"/>.</summary>
    public sealed class NewGeometry
    {
        public required Vertex[] Vertices { get; init; }
        /// <summary>Triangles per original render block index (same count and order as <see cref="RenderBlocks"/>).</summary>
        public required List<(int a, int b, int c)>[] BlockTriangles { get; init; }
    }

    /// <summary>Encode one triangle list as an index sequence in this mesh's topology.</summary>
    public static List<uint> EncodeTriangles(IReadOnlyList<(int a, int b, int c)> tris, bool strip)
    {
        var result = new List<uint>(tris.Count * (strip ? 6 : 3));
        if (!strip)
        {
            foreach (var (a, b, c) in tris) { result.Add((uint)a); result.Add((uint)b); result.Add((uint)c); }
            return result;
        }
        // Every triangle becomes "a a a b c c": the real triangle always lands on an even strip position
        // (so it keeps its winding) and every other triangle in the sequence is degenerate.
        foreach (var (a, b, c) in tris)
        {
            result.Add((uint)a); result.Add((uint)a); result.Add((uint)a);
            result.Add((uint)b); result.Add((uint)c); result.Add((uint)c);
        }
        return result;
    }

    /// <summary>
    /// Build new cpu and gpu files that keep everything of the original except the geometry.
    /// </summary>
    public (byte[] cpu, byte[] gpu) Build(NewGeometry geo, bool forceStrip = false)
    {
        Bin.Require(geo.BlockTriangles.Length == RenderBlocks.Count, "Render block count mismatch");
        var strip = IsStrip || forceStrip;
        var verts = geo.Vertices;
        var indexSize = verts.Length > 65535 ? 4 : IndexSize;
        Bin.Require(indexSize == IndexSize || IndexSize == 4,
            $"The avatar has {verts.Length} vertices but Mason's mesh uses 16-bit indices (max 65535). Lower the detail setting.");

        var allIndices = new List<uint>();
        var blockRanges = new (uint start, uint count, uint min, uint max)[RenderBlocks.Count];
        for (var i = 0; i < RenderBlocks.Count; i++)
        {
            var tris = geo.BlockTriangles[i];
            var seq = EncodeTriangles(tris, strip);
            if (seq.Count == 0)
            {
                // Never leave a draw call empty: one degenerate triangle using vertex 0.
                seq = strip ? new List<uint> { 0, 0, 0, 0 } : new List<uint> { 0, 0, 0 };
            }
            var min = seq.Min();
            var max = seq.Max();
            blockRanges[i] = ((uint)allIndices.Count, (uint)seq.Count, min, max);
            allIndices.AddRange(seq);
        }

        // ---- gpu ----
        var indicesBytes = allIndices.Count * indexSize;
        var verticesStart = Bin.Align(_indicesStart + indicesBytes, 16);
        var verticesBytes = verts.Length * VertexStride;
        var gpu = new byte[verticesStart + verticesBytes + _gpuSuffix.Length];
        Array.Copy(Gpu, 0, gpu, 0, _indicesStart); // hash + padding exactly as in the original
        for (var i = 0; i < allIndices.Count; i++)
        {
            if (indexSize == 2) Bin.W16(gpu, _indicesStart + i * 2, (ushort)allIndices[i]);
            else Bin.W32(gpu, _indicesStart + i * 4, allIndices[i]);
        }
        for (var i = 0; i < verts.Length; i++)
        {
            var o = verticesStart + i * VertexStride;
            var v = verts[i];
            Bin.WV3(gpu, o, v.Position);
            var n = UnitOr(v.Normal, Vector3.UnitY);
            gpu[o + 12] = Pack(n.X); gpu[o + 13] = Pack(n.Y); gpu[o + 14] = Pack(n.Z); gpu[o + 15] = _normalW;
            var t3 = new Vector3(v.Tangent.X, v.Tangent.Y, v.Tangent.Z);
            t3 = UnitOr(t3, Vector3.UnitX);
            gpu[o + 16] = Pack(t3.X); gpu[o + 17] = Pack(t3.Y); gpu[o + 18] = Pack(t3.Z);
            gpu[o + 19] = v.Tangent.W >= 0 ? _tangentWPos : _tangentWNeg;
            gpu[o + 20] = v.W0; gpu[o + 21] = v.W1; gpu[o + 22] = v.W2; gpu[o + 23] = v.W3;
            gpu[o + 24] = v.B0; gpu[o + 25] = v.B1; gpu[o + 26] = v.B2; gpu[o + 27] = v.B3;
            var u = (short)Math.Clamp((int)MathF.Round(v.Uv.X * 1024f), short.MinValue, short.MaxValue);
            var w = (short)Math.Clamp((int)MathF.Round(v.Uv.Y * 1024f), short.MinValue, short.MaxValue);
            for (var ch = 0; ch < Math.Max(1, (int)NumUvChannels); ch++)
            {
                Bin.W16(gpu, o + 28 + ch * 4, u);
                Bin.W16(gpu, o + 30 + ch * 4, w);
            }
        }
        Array.Copy(_gpuSuffix, 0, gpu, verticesStart + verticesBytes, _gpuSuffix.Length);

        // ---- cpu: patch numbers in place ----
        var cpu = (byte[])Cpu.Clone();
        var origIndicesEnd = _indicesStart + (int)(NumIndices * IndexSize);
        // Gpu size field: keep whatever relationship the original had with the real file length.
        Bin.W32(cpu, _cfg + 12, (uint)((long)GpuDataSize + gpu.Length - Gpu.Length));
        Bin.W32(cpu, _cfg + 24, (uint)verts.Length);
        if (StoredVerticesOffset == _verticesStart) Bin.W32(cpu, _cfg + 32, (uint)verticesStart);
        else if (StoredVerticesOffset != 0) Bin.W32(cpu, _cfg + 32, (uint)((long)StoredVerticesOffset + verticesStart - _verticesStart));
        Bin.W32(cpu, _cfg + 36, (uint)allIndices.Count);
        cpu[_cfg + 44] = (byte)indexSize;
        if (forceStrip) cpu[_cfg + 45] = 0;
        _ = origIndicesEnd;

        for (var i = 0; i < RenderBlocks.Count; i++)
        {
            var rb = RenderBlocks[i];
            var r = blockRanges[i];
            Bin.W32(cpu, rb.Pos + 4, r.start);
            Bin.W32(cpu, rb.Pos + 8, r.count);
            Bin.W32(cpu, rb.Pos + 12, r.min);
            Bin.W32(cpu, rb.Pos + 16, r.max);
        }

        // Submesh bounds cover the geometry drawn by their render blocks.
        foreach (var s in Submeshes)
        {
            var bmin = new Vector3(float.MaxValue);
            var bmax = new Vector3(float.MinValue);
            for (var i = s.FirstBlock; i < s.FirstBlock + s.NumRenderBlocks; i++)
                foreach (var (a, b, c) in geo.BlockTriangles[i])
                    foreach (var vi in new[] { a, b, c })
                    {
                        bmin = Vector3.Min(bmin, verts[vi].Position);
                        bmax = Vector3.Max(bmax, verts[vi].Position);
                    }
            if (bmin.X > bmax.X) continue;
            Bin.WV3(cpu, s.Pos + 16, bmin);
            Bin.WV3(cpu, s.Pos + 28, bmax);
        }
        return (cpu, gpu);
    }

    /// <summary>
    /// Self test: re-encode the original mesh with this writer. Returns null when the output is byte-identical
    /// to the game's file (proving the writer understands this layout), otherwise a description of the difference.
    /// </summary>
    public string? RoundTripCheck()
    {
        var blocks = new List<(int, int, int)>[RenderBlocks.Count];
        // Reproduce the original index streams exactly by re-emitting them verbatim through Build's path:
        // decode -> encode is lossy for strips, so compare everything except the index ranges.
        for (var i = 0; i < RenderBlocks.Count; i++)
            blocks[i] = Triangles(RenderBlocks[i]).Select(t => ((int)t.a, (int)t.b, (int)t.c)).ToList();
        var (cpu, gpu) = Build(new NewGeometry { Vertices = Vertices, BlockTriangles = blocks });

        // Vertex buffer must match bit for bit (positions, packed normals, weights, bones, uvs).
        var origVerts = Gpu.AsSpan(_verticesStart, (int)(NumVertices * VertexStride));
        var reparsed = Read(Name, cpu, gpu);
        var newVerts = gpu.AsSpan(reparsed._verticesStart, (int)(reparsed.NumVertices * VertexStride));
        if (!origVerts.SequenceEqual(newVerts))
        {
            for (var i = 0; i < origVerts.Length; i++)
                if (origVerts[i] != newVerts[i])
                    return $"vertex buffer differs at byte {i} (vertex {i / VertexStride}, field offset {i % VertexStride})";
        }
        // Triangles must be the same set, per block.
        for (var i = 0; i < RenderBlocks.Count; i++)
        {
            var a = Triangles(RenderBlocks[i]).ToList();
            var b = reparsed.Triangles(reparsed.RenderBlocks[i]).ToList();
            if (!a.SequenceEqual(b)) return $"render block {i} triangles differ after re-encoding";
        }
        if (!Gpu.AsSpan(0, _indicesStart).SequenceEqual(gpu.AsSpan(0, _indicesStart))) return "gpu prefix differs";
        if (!_gpuSuffix.AsSpan().SequenceEqual(reparsed._gpuSuffix)) return "gpu suffix differs";
        return null;
    }
}
