using System.Numerics;
using VRoidMasonSwap.Core.Formats;
using VRoidMasonSwap.Core.Retarget;
using VRoidMasonSwap.Core.Textures;
using VRoidMasonSwap.Core.Vrm;

namespace VRoidMasonSwap.Core.Mesh;

/// <summary>A texture inside Mason's own container that can be overwritten.</summary>
public sealed class TextureSlot
{
    public required string Name { get; init; }
    public required PegFile.Texture Texture { get; init; }
    public required string GpuEntryName { get; init; }
    /// <summary>The archive or str2 holding the texture, plus where it lives (archive path, str2 name or null).</summary>
    public Formats.Packfile? Container { get; init; }
    public (string archive, string? str2) Owner { get; init; }
}

public enum TextureRole { Diffuse, Normal, Specular, Other }

public sealed class AssembledMesh
{
    public required byte[] Cpu { get; init; }
    public required byte[] Gpu { get; init; }
    /// <summary>New pixel data per texture name (full frame, same size as the original).</summary>
    public required Dictionary<string, byte[]> TextureFrames { get; init; }
    public required int VertexCount { get; init; }
    public required int TriangleCount { get; init; }
    public required List<string> Report { get; init; }
    public required PreviewData Preview { get; init; }
}

/// <summary>Enough data for the app to draw a picture of the result.</summary>
public sealed class PreviewData
{
    public required Vector3[] Positions { get; init; }
    public required Vector3[] Colors { get; init; }
    public required List<(int a, int b, int c)> Triangles { get; init; }
    public required Vector3[] Bones { get; init; }
    public required int[] BoneParents { get; init; }
    public required Vector3 Up { get; init; }
    public required Vector3 Left { get; init; }
    public required Vector3 Forward { get; init; }
}

public static class MeshAssembler
{
    public static TextureRole RoleOf(string textureName, uint slot, bool firstInMaterial)
    {
        var n = Path.GetFileNameWithoutExtension(textureName).ToLowerInvariant();
        bool Ends(params string[] s) => s.Any(x => n.EndsWith(x));
        if (Ends("_n", "_nm", "_nrm", "_norm", "_normal", "_normals", "_bump", "_ddn")) return TextureRole.Normal;
        if (Ends("_s", "_sp", "_spec", "_specular", "_gloss", "_g")) return TextureRole.Specular;
        if (Ends("_d", "_dif", "_diff", "_diffuse", "_c", "_col", "_color", "_colour", "_albedo", "_base", "_bc")) return TextureRole.Diffuse;
        return firstInMaterial && slot == 0 ? TextureRole.Diffuse : TextureRole.Other;
    }

    public static AssembledMesh Assemble(
        RetargetedMesh r, VrmModel vrm, CharacterMesh mason, BoneSpace boneSpace, RigFile rig,
        IReadOnlyDictionary<string, TextureSlot> textures, MasonReference reference, int maxVertices, Action<string>? progress = null)
    {
        var report = new List<string>();

        // ---------- 1. drop triangles that are fully transparent (eye highlights, lash cut-outs, ...) ----------
        var tris = new List<(int a, int b, int c, int material)>();
        var culled = 0;
        foreach (var t in r.Triangles)
        {
            var mat = vrm.Materials[t.material];
            if (mat.IsTransparent && vrm.Image(mat.ImageIndex) is { } img)
            {
                var threshold = mat.AlphaMode == "MASK" ? mat.AlphaCutoff : 0.35f;
                float A(Vector2 uv) => img.Sample(uv.X, uv.Y).W * mat.BaseColorFactor.W;
                var center = (r.Uvs[t.a] + r.Uvs[t.b] + r.Uvs[t.c]) / 3;
                if (A(r.Uvs[t.a]) < threshold && A(r.Uvs[t.b]) < threshold && A(r.Uvs[t.c]) < threshold && A(center) < threshold)
                {
                    culled++;
                    continue;
                }
            }
            tris.Add(t);
        }
        if (culled > 0) report.Add($"Removed {culled} fully transparent triangles.");

        // ---------- 2. polygon reduction ----------
        var used = tris.SelectMany(t => new[] { t.a, t.b, t.c }).Distinct().Count();
        var triMaterial = new Dictionary<(int, int, int), int>();
        foreach (var t in tris) triMaterial[(t.a, t.b, t.c)] = t.material;
        var wedgeMaterial = new int[r.Positions.Length];
        foreach (var t in tris) { wedgeMaterial[t.a] = t.material; wedgeMaterial[t.b] = t.material; wedgeMaterial[t.c] = t.material; }
        List<(int a, int b, int c)> kept;
        if (used > maxVertices)
        {
            progress?.Invoke($"Reducing {used:N0} vertices to at most {maxVertices:N0}...");
            var s = Simplifier.Simplify(r.Positions, tris.Select(t => (t.a, t.b, t.c)).ToList(), maxVertices);
            kept = s.Triangles;
            report.Add($"Polygon reduction: {used:N0} -> {s.Vertices:N0} vertices, {tris.Count:N0} -> {kept.Count:N0} triangles.");
            if (s.Vertices > 65535)
                throw new InvalidOperationException($"The avatar still has {s.Vertices:N0} vertices after reduction; please choose a lower detail level.");
        }
        else kept = tris.Select(t => (t.a, t.b, t.c)).ToList();

        // ---------- 3. Mason's texture slots ----------
        var lodIds = mason.LodSubmeshIds.Count > 0 ? mason.LodSubmeshIds : new List<int> { 0 };
        var lod0 = mason.Submeshes[Math.Clamp(lodIds[0], 0, mason.Submeshes.Count - 1)];
        string? DiffuseOf(int materialIndex)
        {
            if (materialIndex < 0 || materialIndex >= mason.Materials.Count) return null;
            var mat = mason.Materials[materialIndex];
            for (var i = 0; i < mat.Textures.Count; i++)
            {
                var (name, slot) = mat.Textures[i];
                if (RoleOf(name, slot, i == 0) == TextureRole.Diffuse && textures.TryGetValue(name, out var ts)
                    && PegFile.CanEncode(ts.Texture.Format) && PegFile.FrameMatchesChain(ts.Texture))
                    return name;
            }
            return null;
        }
        var groups = mason.BlocksOf(lod0).Select(b => DiffuseOf(b.MaterialIndex)).Where(n => n != null).Select(n => n!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (groups.Count == 0)
        {
            var detail = string.Join("; ", mason.Materials.Select((m, i) => $"material {i}: " + string.Join(", ", m.Textures.Select(t =>
                textures.TryGetValue(t.name, out var ts) ? $"{t.name} [slot {t.slot}, {ts.Texture.Width}x{ts.Texture.Height} {ts.Texture.Format}, frame ok={PegFile.FrameMatchesChain(ts.Texture)}]" : $"{t.name} [slot {t.slot}, not found]"))));
            throw new InvalidOperationException("None of Mason's textures could be identified as a replaceable colour texture. " + detail);
        }
        report.Add("Mason texture slots used for the avatar: " + string.Join(", ", groups.Select(g => $"{g} ({textures[g].Texture.Width}x{textures[g].Texture.Height} {textures[g].Texture.Format})")));

        // ---------- 4. distribute avatar materials over the slots ----------
        var matTris = kept.GroupBy(t => triMaterial.TryGetValue(t, out var m) ? m : wedgeMaterial[t.a]).ToDictionary(g => g.Key, g => g.ToList());
        float NeedOf(int m)
        {
            var img = vrm.Image(vrm.Materials[m].ImageIndex);
            var ws = matTris[m].SelectMany(t => new[] { t.a, t.b, t.c }).ToList();
            var min = new Vector2(float.MaxValue); var max = new Vector2(float.MinValue);
            foreach (var w in ws) { min = Vector2.Min(min, r.Uvs[w]); max = Vector2.Max(max, r.Uvs[w]); }
            var span = Vector2.Clamp(max - min, new Vector2(0.01f), new Vector2(4));
            return img == null ? 64 : span.X * img.Width * span.Y * img.Height;
        }
        var groupLoad = groups.ToDictionary(g => g, _ => 0f, StringComparer.OrdinalIgnoreCase);
        var groupOf = new Dictionary<int, string>();
        bool HasAlpha(string g) => textures[g].Texture.Format is PegFile.Format.Dxt3 or PegFile.Format.Dxt5 or PegFile.Format.Argb8888;
        foreach (var m in matTris.Keys.OrderByDescending(NeedOf))
        {
            var candidates = vrm.Materials[m].IsTransparent && groups.Any(HasAlpha) ? groups.Where(HasAlpha).ToList() : groups;
            // Fill the slot with the most room left, relative to its size.
            var best = candidates.OrderBy(g => groupLoad[g] / (textures[g].Texture.Width * (float)textures[g].Texture.Height)).First();
            groupOf[m] = best;
            groupLoad[best] += NeedOf(m);
        }

        // ---------- 5. atlases ----------
        var finalUv = new Dictionary<int, Vector2>();
        var frames = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var atlases = new Dictionary<string, RgbaImage>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in groups)
        {
            var usages = groupOf.Where(kv => kv.Value.Equals(g, StringComparison.OrdinalIgnoreCase))
                .Select(kv => new AtlasBuilder.MaterialUsage { Material = kv.Key, Wedges = matTris[kv.Key].SelectMany(t => new[] { t.a, t.b, t.c }).Distinct().ToList() })
                .ToList();
            var tex = textures[g].Texture;
            progress?.Invoke($"Baking texture atlas {g} ({usages.Count} materials)...");
            var atlas = AtlasBuilder.Build(vrm, r.Uvs, usages, tex.Width, tex.Height);
            foreach (var (w, uv) in atlas.NewUvs) finalUv[w] = uv;
            atlases[g] = atlas.Atlas;
            frames[g] = TextureEncoder.EncodeFrame(atlas.Atlas, tex);
        }

        // Other textures of the materials we draw with: flat normal maps, dull specular, neutral masks.
        var drawnMaterials = mason.RenderBlocks.Select(b => (int)b.MaterialIndex).Distinct().ToList();
        foreach (var mi in drawnMaterials)
        {
            if (mi < 0 || mi >= mason.Materials.Count) continue;
            var mat = mason.Materials[mi];
            for (var i = 0; i < mat.Textures.Count; i++)
            {
                var (name, slot) = mat.Textures[i];
                if (frames.ContainsKey(name) || !textures.TryGetValue(name, out var ts)) continue;
                if (!PegFile.CanEncode(ts.Texture.Format) || !PegFile.FrameMatchesChain(ts.Texture)) continue;
                var role = RoleOf(name, slot, i == 0);
                if (role == TextureRole.Diffuse) continue; // a colour map of a material we do not use for the avatar
                var fill = role switch
                {
                    TextureRole.Normal => new Vector4(128, 128, 255, 128) / 255f,
                    TextureRole.Specular => new Vector4(24, 24, 24, 255) / 255f,
                    _ => new Vector4(0, 0, 0, 0),
                };
                var img = new RgbaImage(ts.Texture.Width, ts.Texture.Height);
                for (var p = 0; p < img.Width * img.Height; p++) TextureEncoder.Put(img, p % img.Width, p / img.Width, fill);
                frames[name] = TextureEncoder.EncodeFrame(img, ts.Texture);
                report.Add($"Texture {name}: replaced with a neutral {role.ToString().ToLowerInvariant()} map.");
            }
        }

        // ---------- 6. vertices ----------
        var usedWedges = kept.SelectMany(t => new[] { t.a, t.b, t.c }).Distinct().OrderBy(x => x).ToList();
        var remap = new Dictionary<int, int>();
        for (var i = 0; i < usedWedges.Count; i++) remap[usedWedges[i]] = i;

        var front = mason.FrontWinding();
        var finalTris = new List<(int a, int b, int c, string group)>();
        foreach (var t in kept)
        {
            int a = remap[t.a], b = remap[t.b], c = remap[t.c];
            var pa = r.Positions[t.a]; var pb = r.Positions[t.b]; var pc = r.Positions[t.c];
            var n = Vector3.Cross(pb - pa, pc - pa);
            var vn = r.Normals[t.a] + r.Normals[t.b] + r.Normals[t.c];
            if (Math.Sign(Vector3.Dot(n, vn)) != front) (b, c) = (c, b);
            var m = triMaterial.TryGetValue(t, out var mm) ? mm : wedgeMaterial[t.a];
            finalTris.Add((a, b, c, groupOf[m]));
        }

        var verts = new CharacterMesh.Vertex[usedWedges.Count];
        var tangents = ComputeTangents(usedWedges.Select(w => r.Positions[w]).ToArray(), usedWedges.Select(w => r.Normals[w]).ToArray(),
            usedWedges.Select(w => finalUv.GetValueOrDefault(w)).ToArray(), finalTris.Select(t => (t.a, t.b, t.c)).ToList());
        for (var i = 0; i < usedWedges.Count; i++)
        {
            var w = usedWedges[i];
            var (bytesW, bytesB) = QuantizeWeights(r.Weights[w], boneSpace);
            verts[i] = new CharacterMesh.Vertex
            {
                Position = r.Positions[w],
                Normal = r.Normals[w],
                Tangent = tangents[i],
                Uv = finalUv.GetValueOrDefault(w),
                W0 = bytesW[0], W1 = bytesW[1], W2 = bytesW[2], W3 = bytesW[3],
                B0 = bytesB[0], B1 = bytesB[1], B2 = bytesB[2], B3 = bytesB[3],
            };
        }

        // ---------- 7. render blocks: one block per slot in every LOD ----------
        var blockTris = Enumerable.Range(0, mason.RenderBlocks.Count).Select(_ => new List<(int, int, int)>()).ToArray();
        foreach (var sub in mason.Submeshes)
        {
            var blocks = Enumerable.Range(sub.FirstBlock, (int)sub.NumRenderBlocks).ToList();
            if (blocks.Count == 0) continue;
            foreach (var g in groups)
            {
                var target = blocks.FirstOrDefault(i => string.Equals(DiffuseOf(mason.RenderBlocks[i].MaterialIndex), g, StringComparison.OrdinalIgnoreCase), -1);
                if (target < 0) target = blocks[0];
                blockTris[target].AddRange(finalTris.Where(t => t.group.Equals(g, StringComparison.OrdinalIgnoreCase)).Select(t => (t.a, t.b, t.c)));
            }
        }
        var (cpu, gpu) = mason.Build(new CharacterMesh.NewGeometry { Vertices = verts, BlockTriangles = blockTris });

        // ---------- 8. preview ----------
        var colors = new Vector3[usedWedges.Count];
        foreach (var t in finalTris)
            foreach (var vi in new[] { t.a, t.b, t.c })
            {
                var uv = verts[vi].Uv;
                var c = atlases[t.group].Sample(uv.X, uv.Y);
                colors[vi] = new Vector3(c.X, c.Y, c.Z);
            }
        var preview = new PreviewData
        {
            Positions = verts.Select(v => v.Position).ToArray(),
            Colors = colors,
            Triangles = finalTris.Select(t => (t.a, t.b, t.c)).ToList(),
            Bones = r.BindPositions,
            BoneParents = rig.Bones.Select(b => b.Parent).ToArray(),
            Up = reference.Up,
            Left = reference.Left,
            Forward = reference.Forward,
        };

        return new AssembledMesh
        {
            Cpu = cpu, Gpu = gpu, TextureFrames = frames, VertexCount = verts.Length, TriangleCount = finalTris.Count,
            Report = report, Preview = preview,
        };
    }

    /// <summary>Four weights as bytes summing to 255 and four bone bytes.</summary>
    public static (byte[] w, byte[] b) QuantizeWeights((int bone, float weight)[] influences, BoneSpace space)
    {
        var merged = new Dictionary<byte, float>();
        foreach (var (bone, weight) in influences)
        {
            var key = space.FromRig(bone);
            merged[key] = merged.GetValueOrDefault(key) + weight;
        }
        var top = merged.OrderByDescending(kv => kv.Value).Take(4).ToList();
        var sum = top.Sum(kv => kv.Value);
        if (sum <= 0) { top = new() { new(space.FromRig(0), 1) }; sum = 1; }
        var w = new byte[4]; var b = new byte[4];
        var raw = top.Select(kv => kv.Value / sum * 255f).ToArray();
        var ints = raw.Select(x => (int)MathF.Floor(x)).ToArray();
        var remainder = 255 - ints.Sum();
        foreach (var i in Enumerable.Range(0, raw.Length).OrderByDescending(i => raw[i] - ints[i]))
        {
            if (remainder <= 0) break;
            ints[i]++; remainder--;
        }
        for (var i = 0; i < top.Count; i++) { w[i] = (byte)ints[i]; b[i] = top[i].Key; }
        for (var i = top.Count; i < 4; i++) b[i] = top[0].Key; // unused slots point at a real bone with zero weight
        return (w, b);
    }

    private static Vector4[] ComputeTangents(Vector3[] p, Vector3[] n, Vector2[] uv, List<(int a, int b, int c)> tris)
    {
        var tan = new Vector3[p.Length];
        var bit = new Vector3[p.Length];
        foreach (var (a, b, c) in tris)
        {
            var e1 = p[b] - p[a]; var e2 = p[c] - p[a];
            var d1 = uv[b] - uv[a]; var d2 = uv[c] - uv[a];
            var det = d1.X * d2.Y - d2.X * d1.Y;
            if (MathF.Abs(det) < 1e-12f) continue;
            var rr = 1f / det;
            var t = (e1 * d2.Y - e2 * d1.Y) * rr;
            var bt = (e2 * d1.X - e1 * d2.X) * rr;
            tan[a] += t; tan[b] += t; tan[c] += t;
            bit[a] += bt; bit[b] += bt; bit[c] += bt;
        }
        var result = new Vector4[p.Length];
        for (var i = 0; i < p.Length; i++)
        {
            var t = tan[i] - n[i] * Vector3.Dot(n[i], tan[i]);
            if (t.LengthSquared() < 1e-12f)
            {
                t = Vector3.Cross(n[i], MathF.Abs(n[i].Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX);
            }
            t = Vector3.Normalize(t);
            var w = Vector3.Dot(Vector3.Cross(n[i], t), bit[i]) < 0 ? -1f : 1f;
            result[i] = new Vector4(t, w);
        }
        return result;
    }
}
