using System.Numerics;
using VRoidMasonSwap.Core.Formats;
using VRoidMasonSwap.Core.Vrm;

namespace VRoidMasonSwap.Core.Retarget;

public enum ProportionMode
{
    /// <summary>Move Mason's bones to the avatar's joints (avatar keeps its own body shape).</summary>
    KeepAvatarProportions,
    /// <summary>Leave Mason's skeleton alone and stretch the avatar onto it (most compatible).</summary>
    MatchMasonSkeleton,
}

/// <summary>What we know about Mason in the game's coordinate system.</summary>
public sealed class MasonReference
{
    public required Vector3 Up { get; init; }
    public required Vector3 Left { get; init; }
    public required Vector3 Forward { get; init; }
    public required float Ground { get; init; }
    public required float Height { get; init; }
}

/// <summary>A mesh ready to encode: game space positions, mapped bone weights, per-triangle material.</summary>
public sealed class RetargetedMesh
{
    public required Vector3[] Positions { get; init; }
    public required Vector3[] Normals { get; init; }
    public required Vector2[] Uvs { get; init; } // in the avatar material's texture space
    public required (int bone, float weight)[][] Weights { get; init; } // rig bone indices
    public required List<(int a, int b, int c, int material)> Triangles { get; init; }
    public required Vector3[] BindPositions { get; init; } // new rig bind pose, one per rig bone
    public required float[] TagScale { get; init; } // per rig bone, for attachment tags
    public required List<string> Report { get; init; }
}

public static class Retargeter
{
    public static MasonReference DescribeMason(RigFile rig, BoneMap map, CharacterMesh body, Vector3[]? headVertices)
    {
        Vector3 P(string h) => rig.Bones[map.HumanoidToRig[h]].BindPosition;
        var left = Vector3.Normalize(P("leftUpperArm") - P("rightUpperArm") + P("leftUpperLeg") - P("rightUpperLeg"));
        var upRaw = P("head") - P("hips");
        var up = Vector3.Normalize(upRaw - Vector3.Dot(upRaw, left) * left);
        var fwd0 = Vector3.Cross(up, left);
        var fwdSign = ForwardSign(fwd0, map.HumanoidToRig.ContainsKey("leftToes") && map.HumanoidToRig["leftToes"] != map.HumanoidToRig["leftFoot"]
            ? new[] { P("leftToes") - P("leftFoot"), P("rightToes") - P("rightFoot") }
            : FootVerticesDirection(rig, map, body));
        var forward = fwd0 * fwdSign;

        // Height: lowest point of the body to the top of the head.
        var lod0 = body.Submeshes[body.LodSubmeshIds.Count > 0 ? Math.Clamp(body.LodSubmeshIds[0], 0, body.Submeshes.Count - 1) : 0];
        var used = body.BlocksOf(lod0).SelectMany(b => body.Triangles(b)).SelectMany(t => new[] { t.a, t.b, t.c }).Distinct().ToList();
        var ups = used.Select(i => Vector3.Dot(body.Vertices[i].Position, up)).ToList();
        var ground = ups.Min();
        var top = ups.Max();
        var headUp = Vector3.Dot(P("head"), up);
        if (headVertices is { Length: > 0 })
        {
            var headTop = headVertices.Max(v => Vector3.Dot(v, up));
            // Only trust the head mesh when it actually sits on Mason's head bone.
            if (headTop > headUp && headTop < headUp + (headUp - ground) * 0.3f) top = MathF.Max(top, headTop);
        }
        if (top < headUp + (headUp - ground) * 0.05f) top = ground + (headUp - ground) / 0.92f; // no head geometry in the body mesh
        return new MasonReference { Up = up, Left = left, Forward = forward, Ground = ground, Height = top - ground };
    }

    private static float ForwardSign(Vector3 fwd0, IEnumerable<Vector3> footDirections)
    {
        var s = footDirections.Sum(d => Vector3.Dot(d, fwd0));
        return s >= 0 ? 1 : -1;
    }

    /// <summary>Feet extend forward from the ankle: average offset of foot-weighted vertices.</summary>
    private static Vector3[] FootVerticesDirection(RigFile rig, BoneMap map, CharacterMesh body)
    {
        var lf = map.HumanoidToRig["leftFoot"];
        var rf = map.HumanoidToRig["rightFoot"];
        var palette = BoneSpace.Detect(body, rig);
        var sum = Vector3.Zero;
        foreach (var v in body.Vertices)
        {
            var bone = palette.ToRig(v.B0);
            if (bone == lf || bone == rf) sum += v.Position - rig.Bones[bone].BindPosition;
        }
        return new[] { sum };
    }

    public static RetargetedMesh Run(VrmModel vrm, RigFile rig, BoneMap map, MasonReference mason, ProportionMode mode, float heightScale)
    {
        var report = new List<string>();
        var H = vrm.Humanoid;
        Vector3 A(string h) => vrm.Nodes[H[h]].WorldPosition;
        bool Has(string h) => H.ContainsKey(h);

        // ---------- 1. axis conversion: avatar (glTF) -> Mason's frame ----------
        var leftA = Vector3.Normalize(A("leftUpperArm") - A("rightUpperArm") + A("leftUpperLeg") - A("rightUpperLeg"));
        var upRawA = A("head") - A("hips");
        var upA = Vector3.Normalize(upRawA - Vector3.Dot(upRawA, leftA) * leftA);
        var fwd0A = Vector3.Cross(upA, leftA);
        Vector3[] toeDirs = Has("leftToes") && Has("rightToes")
            ? new[] { A("leftToes") - A("leftFoot"), A("rightToes") - A("rightFoot") }
            : new[] { vrm.SpecVersion == 0 ? -Vector3.UnitZ : Vector3.UnitZ };
        var fwdA = fwd0A * ForwardSign(fwd0A, toeDirs);

        Vector3 ToMason(Vector3 p) => Vector3.Dot(p, leftA) * mason.Left + Vector3.Dot(p, upA) * mason.Up + Vector3.Dot(p, fwdA) * mason.Forward;
        var basisA = new Matrix4x4(leftA.X, leftA.Y, leftA.Z, 0, upA.X, upA.Y, upA.Z, 0, fwdA.X, fwdA.Y, fwdA.Z, 0, 0, 0, 0, 1);
        var basisM = new Matrix4x4(mason.Left.X, mason.Left.Y, mason.Left.Z, 0, mason.Up.X, mason.Up.Y, mason.Up.Z, 0, mason.Forward.X, mason.Forward.Y, mason.Forward.Z, 0, 0, 0, 0, 1);
        var mirrored = basisA.GetDeterminant() * basisM.GetDeterminant() < 0;
        if (mirrored) report.Add("Converted the avatar from glTF's right-handed axes to the game's axes.");

        var restPos = vrm.Nodes.Select(n => ToMason(n.WorldPosition)).ToArray();

        // ---------- 2. pose matching: rotate limbs to Mason's bind directions ----------
        var masonPos = rig.Bones.Select(b => b.BindPosition).ToArray();
        var aligned = new Dictionary<int, (int childNode, Vector3 target)>();
        foreach (var (bone, child) in BoneMap.AlignedSegments())
        {
            if (!Has(bone) || !Has(child)) continue;
            if (!map.HumanoidToRig.TryGetValue(bone, out var rb) || !map.HumanoidToRig.TryGetValue(child, out var rc) || rb == rc) continue;
            var node = H[bone];
            if (aligned.ContainsKey(node)) continue; // first listed child wins (chest->neck before upperChest)
            // The child must be a descendant of the bone in the avatar hierarchy.
            if (!IsDescendant(vrm, node, H[child])) continue;
            var target = masonPos[rc] - masonPos[rb];
            if (target.LengthSquared() < 1e-10f) continue;
            aligned[node] = (H[child], Vector3.Normalize(target));
        }
        // If the avatar has an upper chest, the chest aims at the upper chest instead.
        if (Has("chest") && Has("upperChest") && aligned.ContainsKey(H["chest"]) && map.HumanoidToRig.TryGetValue("upperChest", out var ucb) && map.HumanoidToRig["chest"] != ucb)
            aligned[H["chest"]] = (H["upperChest"], Vector3.Normalize(masonPos[ucb] - masonPos[map.HumanoidToRig["chest"]]));

        var rot = new Quaternion[vrm.Nodes.Count];
        var posed = new Vector3[vrm.Nodes.Count];
        void Walk(int n, int parent)
        {
            if (parent < 0) { rot[n] = Quaternion.Identity; posed[n] = restPos[n]; }
            else
            {
                posed[n] = posed[parent] + Vector3.Transform(restPos[n] - restPos[parent], rot[parent]);
                rot[n] = rot[parent];
            }
            if (aligned.TryGetValue(n, out var a))
            {
                var current = Vector3.Transform(restPos[a.childNode] - restPos[n], rot[n]);
                if (current.LengthSquared() > 1e-10f)
                    rot[n] = Quaternion.Normalize(ShortestArc(Vector3.Normalize(current), a.target) * rot[n]);
            }
            foreach (var c in vrm.Nodes[n].Children) Walk(c, n);
        }
        foreach (var root in vrm.Nodes.Where(n => n.Parent < 0)) Walk(root.Index, -1);

        // ---------- 3. vertices: skin into the matched pose ----------
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();
        var influences = new List<(int node, float w)[]>();
        var tris = new List<(int, int, int, int)>();
        foreach (var prim in vrm.Primitives)
        {
            var baseIndex = positions.Count;
            var mat = vrm.Materials[prim.Material];
            for (var v = 0; v < prim.Positions.Length; v++)
            {
                var p = ToMason(prim.Positions[v]);
                var nrm = ToMason(prim.Normals[v]);
                var acc = Vector3.Zero;
                var nacc = Vector3.Zero;
                foreach (var (node, w) in prim.Influences[v])
                {
                    acc += w * (Vector3.Transform(p - restPos[node], rot[node]) + posed[node]);
                    nacc += w * Vector3.Transform(nrm, rot[node]);
                }
                positions.Add(acc);
                normals.Add(nacc.LengthSquared() > 1e-12f ? Vector3.Normalize(nacc) : mason.Up);
                uvs.Add(mat.TransformUv(prim.Uvs.Length > v ? prim.Uvs[v] : Vector2.Zero));
                influences.Add(prim.Influences[v]);
            }
            for (var t = 0; t + 2 < prim.Indices.Length; t += 3)
                tris.Add((baseIndex + prim.Indices[t], baseIndex + prim.Indices[t + 1], baseIndex + prim.Indices[t + 2], prim.Material));
        }

        // ---------- 4. scale to Mason's height and stand on his ground ----------
        var upVals = positions.Select(p => Vector3.Dot(p, mason.Up)).ToList();
        var minUp = upVals.Min();
        var avatarHeight = upVals.Max() - minUp;
        var scale = mason.Height * heightScale / avatarHeight;
        var hipsPosed = posed[H["hips"]];
        var masonHips = masonPos[map.HumanoidToRig["hips"]];
        Vector3 Horizontal(Vector3 v) => v - Vector3.Dot(v, mason.Up) * mason.Up;
        var anchorA = Horizontal(hipsPosed) + minUp * mason.Up;
        var anchorM = Horizontal(masonHips) + mason.Ground * mason.Up;
        Vector3 Place(Vector3 p) => (p - anchorA) * scale + anchorM;
        report.Add($"Avatar height {avatarHeight:0.###}, Mason height {mason.Height:0.###} -> scale x{scale:0.###}.");

        // ---------- 5. new skeleton ----------
        var newBind = (Vector3[])masonPos.Clone();
        var tagScale = Enumerable.Repeat(1f, rig.Bones.Count).ToArray();
        if (mode == ProportionMode.KeepAvatarProportions)
        {
            var mapped = new bool[rig.Bones.Count];
            foreach (var (rigBone, humanoid) in map.RigToHumanoid)
            {
                if (!Has(humanoid)) continue;
                newBind[rigBone] = Place(posed[H[humanoid]]);
                mapped[rigBone] = true;
            }
            // Segment stretch per mapped bone: new length / Mason length towards its aligned child.
            var stretch = Enumerable.Repeat(heightScale, rig.Bones.Count).ToArray();
            foreach (var (bone, child) in BoneMap.AlignedSegments())
            {
                if (!map.HumanoidToRig.TryGetValue(bone, out var rb) || !map.HumanoidToRig.TryGetValue(child, out var rc) || rb == rc) continue;
                if (!mapped[rb] || !mapped[rc]) continue;
                var ml = Vector3.Distance(masonPos[rb], masonPos[rc]);
                if (ml > 1e-5f) stretch[rb] = Vector3.Distance(newBind[rb], newBind[rc]) / ml;
            }
            // Bones lying along a limb segment (twist bones, spine bends) keep their relative place on that
            // segment, whatever their parent is.
            var segments = new List<(int a, int b)>();
            foreach (var (bone, child) in BoneMap.AlignedSegments())
                if (map.HumanoidToRig.TryGetValue(bone, out var sa) && map.HumanoidToRig.TryGetValue(child, out var sb) && sa != sb && mapped[sa] && mapped[sb])
                    segments.Add((sa, sb));
            if (mapped[map.HumanoidToRig["hips"]] && Has("spine") && map.HumanoidToRig.TryGetValue("spine", out var sp) && mapped[sp] && sp != map.HumanoidToRig["hips"])
                segments.Add((map.HumanoidToRig["hips"], sp));
            var done = (bool[])mapped.Clone();
            for (var i = 0; i < rig.Bones.Count; i++)
            {
                if (done[i]) continue;
                var best = double.MaxValue;
                foreach (var (a, b) in segments)
                {
                    var seg = masonPos[b] - masonPos[a];
                    var len = seg.Length();
                    if (len < 1e-5f) continue;
                    var t = Vector3.Dot(masonPos[i] - masonPos[a], seg) / (len * len);
                    if (t < -0.02f || t > 1.02f) continue;
                    var perp = masonPos[i] - (masonPos[a] + t * seg);
                    if (perp.Length() > 0.25f * len || perp.Length() >= best) continue;
                    best = perp.Length();
                    newBind[i] = Vector3.Lerp(newBind[a], newBind[b], t) + perp * stretch[a];
                    done[i] = true;
                }
            }
            // Every other bone (helper, attachment, virtual) keeps its offset from its nearest mapped
            // ancestor, stretched like that ancestor's segment.
            for (var i = 0; i < rig.Bones.Count; i++) Resolve(i);
            void Resolve(int i)
            {
                if (done[i]) return;
                done[i] = true;
                var anc = rig.Bones[i].Parent;
                while (anc >= 0 && !mapped[anc]) anc = rig.Bones[anc].Parent;
                if (anc < 0) return; // above the pelvis (root): stays where Mason has it
                newBind[i] = newBind[anc] + (masonPos[i] - masonPos[anc]) * stretch[anc];
            }
            for (var i = 0; i < rig.Bones.Count; i++)
            {
                var anc = i;
                while (anc >= 0 && !mapped[anc]) anc = rig.Bones[anc].Parent;
                tagScale[i] = anc >= 0 ? stretch[anc] : 1f;
            }
            report.Add("Mason's skeleton was re-proportioned to the avatar's joints.");
        }

        // ---------- 6. weights: avatar nodes -> rig bones ----------
        var nodeToRig = new int[vrm.Nodes.Count];
        var humanoidByNode = H.GroupBy(kv => kv.Value).ToDictionary(g => g.Key, g => g.First().Key);
        for (var n = 0; n < vrm.Nodes.Count; n++)
        {
            var cur = n;
            nodeToRig[n] = map.HumanoidToRig["hips"];
            while (cur >= 0)
            {
                if (humanoidByNode.TryGetValue(cur, out var hb) && map.HumanoidToRig.TryGetValue(hb, out var rb)) { nodeToRig[n] = rb; break; }
                cur = vrm.Nodes[cur].Parent;
            }
        }
        var hipsRig = map.HumanoidToRig["hips"];
        var hipsNode = H["hips"];
        var weights = new (int bone, float weight)[positions.Count][];
        var skirtFix = 0;
        for (var v = 0; v < positions.Count; v++)
        {
            var acc = new Dictionary<int, float>();
            var skirtWeight = 0f;
            foreach (var (node, w) in influences[v])
            {
                var rb = nodeToRig[node];
                acc[rb] = acc.GetValueOrDefault(rb) + w;
                // Skirt/coat-tail bones hang from the hips. Let the legs carry part of them so they follow strides.
                if (rb == hipsRig && node != hipsNode && !humanoidByNode.ContainsKey(node)) skirtWeight += w;
            }
            if (skirtWeight > 0.01f && Has("leftUpperLeg") && Has("leftLowerLeg"))
            {
                var p = positions[v];
                var hipUp = Vector3.Dot(posed[H["hips"]], mason.Up);
                var kneeUp = Vector3.Dot(posed[H["leftLowerLeg"]], mason.Up);
                var t = Math.Clamp((hipUp - Vector3.Dot(p, mason.Up)) / MathF.Max(1e-4f, hipUp - kneeUp), 0, 1) * 0.6f;
                var side = Vector3.Dot(p - posed[H["hips"]], mason.Left) >= 0 ? "leftUpperLeg" : "rightUpperLeg";
                if (t > 0 && map.HumanoidToRig.TryGetValue(side, out var legRig))
                {
                    var moved = skirtWeight * t;
                    acc[hipsRig] -= moved;
                    acc[legRig] = acc.GetValueOrDefault(legRig) + moved;
                    skirtFix++;
                }
            }
            var top = acc.Where(kv => kv.Value > 1e-4f).OrderByDescending(kv => kv.Value).Take(4).ToList();
            if (top.Count == 0) top.Add(new KeyValuePair<int, float>(hipsRig, 1));
            var sum = top.Sum(kv => kv.Value);
            weights[v] = top.Select(kv => (kv.Key, kv.Value / sum)).ToArray();
        }
        if (skirtFix > 0) report.Add($"Skirt/coat vertices following the legs: {skirtFix}.");

        // ---------- 7. final vertex positions ----------
        var finalPos = new Vector3[positions.Count];
        for (var v = 0; v < positions.Count; v++)
        {
            var p = Place(positions[v]);
            if (mode == ProportionMode.MatchMasonSkeleton)
            {
                // Follow each bone from where the avatar has it to where Mason has it.
                var offset = Vector3.Zero;
                foreach (var (bone, w) in weights[v])
                {
                    var humanoid = map.RigToHumanoid.GetValueOrDefault(bone);
                    var from = humanoid != null && Has(humanoid) ? Place(posed[H[humanoid]]) : masonPos[bone];
                    offset += w * (masonPos[bone] - from);
                }
                p += offset;
            }
            finalPos[v] = p;
        }
        if (mode == ProportionMode.MatchMasonSkeleton) report.Add("The avatar was fitted onto Mason's unchanged skeleton.");

        return new RetargetedMesh
        {
            Positions = finalPos,
            Normals = normals.ToArray(),
            Uvs = uvs.ToArray(),
            Weights = weights,
            Triangles = tris,
            BindPositions = newBind,
            TagScale = tagScale,
            Report = report,
        };
    }

    private static bool IsDescendant(VrmModel vrm, int ancestor, int node)
    {
        var p = vrm.Nodes[node].Parent;
        while (p >= 0) { if (p == ancestor) return true; p = vrm.Nodes[p].Parent; }
        return false;
    }

    public static Quaternion ShortestArc(Vector3 from, Vector3 to)
    {
        var d = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);
        if (d > 0.999999f) return Quaternion.Identity;
        if (d < -0.999999f)
        {
            var axis = Vector3.Cross(Vector3.UnitX, from);
            if (axis.LengthSquared() < 1e-6f) axis = Vector3.Cross(Vector3.UnitY, from);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.PI);
        }
        var c = Vector3.Cross(from, to);
        var q = new Quaternion(c, 1 + d);
        return Quaternion.Normalize(q);
    }
}

/// <summary>
/// What the 4 bone index bytes of a vertex refer to: directly to rig bones, or to slots of the mesh's own
/// bone list (a palette). Detected from Mason's original vertices: the right interpretation puts each vertex
/// close to the bone that carries most of its weight.
/// </summary>
public sealed class BoneSpace
{
    private readonly int[]? _palette; // slot -> rig bone
    private readonly Dictionary<int, int> _inverse = new();
    private readonly RigFile _rig;
    public bool UsesPalette => _palette != null;

    private BoneSpace(RigFile rig, int[]? palette)
    {
        _rig = rig;
        _palette = palette;
        if (palette != null)
            for (var i = 0; i < palette.Length; i++) _inverse.TryAdd(palette[i], i);
    }

    public int ToRig(byte value) => _palette == null ? value : value < _palette.Length ? _palette[value] : 0;

    /// <summary>Byte to store for a rig bone; bones missing from the palette fall back to their nearest listed ancestor.</summary>
    public byte FromRig(int rigBone)
    {
        if (_palette == null) return (byte)Math.Clamp(rigBone, 0, 255);
        var b = rigBone;
        while (b >= 0)
        {
            if (_inverse.TryGetValue(b, out var slot)) return (byte)slot;
            b = _rig.Bones[b].Parent;
        }
        return 0;
    }

    public static BoneSpace Detect(CharacterMesh mesh, RigFile rig)
    {
        var direct = new BoneSpace(rig, null);
        var palette = mesh.BoneIndices.Count > 0 && mesh.BoneIndices.All(i => i < rig.Bones.Count)
            ? new BoneSpace(rig, mesh.BoneIndices.Select(i => (int)i).ToArray())
            : null;
        if (palette == null) return direct;
        if (mesh.BoneIndices.Select((v, i) => v == i).All(x => x)) return direct; // identity palette: same thing

        double Score(BoneSpace s)
        {
            double total = 0; var n = 0;
            for (var i = 0; i < mesh.Vertices.Length; i += Math.Max(1, mesh.Vertices.Length / 4000))
            {
                var v = mesh.Vertices[i];
                var bone = s.ToRig(v.B0);
                if (bone < 0 || bone >= rig.Bones.Count) { total += 100; n++; continue; }
                total += Vector3.Distance(v.Position, rig.Bones[bone].BindPosition);
                n++;
            }
            return n == 0 ? double.MaxValue : total / n;
        }
        var maxByte = mesh.Vertices.Max(v => Math.Max(Math.Max(v.B0, v.B1), Math.Max(v.B2, v.B3)));
        if (maxByte >= rig.Bones.Count) return palette;
        if (maxByte >= mesh.BoneIndices.Count) return direct;
        return Score(palette) < Score(direct) ? palette : direct;
    }
}
