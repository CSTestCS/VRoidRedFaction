using System.Numerics;

namespace VRoidMasonSwap.Core.Mesh;

/// <summary>
/// Quadric error edge-collapse simplifier (Garland and Heckbert), collapsing onto existing vertices so that every
/// remaining vertex keeps its original attributes (uv, normal, weights).
///
/// Vertices that share a position but differ in attributes ("wedges", e.g. along a UV seam or a material
/// border) are collapsed together. A collapse is only allowed when every wedge of the removed vertex has a
/// matching wedge on the target, so seams and material borders are preserved and textures do not smear.
/// Mesh borders get extra plane constraints so silhouettes (hair cards, sleeves) keep their shape.
/// </summary>
public static class Simplifier
{
    public sealed record Result(List<(int a, int b, int c)> Triangles, int Vertices);

    private struct Quadric
    {
        public double A00, A01, A02, A11, A12, A22, B0, B1, B2, C;

        public static Quadric FromPlane(Vector3 n, float d, double w)
        {
            return new Quadric
            {
                A00 = w * n.X * n.X, A01 = w * n.X * n.Y, A02 = w * n.X * n.Z,
                A11 = w * n.Y * n.Y, A12 = w * n.Y * n.Z, A22 = w * n.Z * n.Z,
                B0 = w * n.X * d, B1 = w * n.Y * d, B2 = w * n.Z * d, C = w * d * d,
            };
        }

        public void Add(in Quadric q)
        {
            A00 += q.A00; A01 += q.A01; A02 += q.A02; A11 += q.A11; A12 += q.A12; A22 += q.A22;
            B0 += q.B0; B1 += q.B1; B2 += q.B2; C += q.C;
        }

        public double Eval(Vector3 v)
        {
            double x = v.X, y = v.Y, z = v.Z;
            return A00 * x * x + 2 * A01 * x * y + 2 * A02 * x * z + A11 * y * y + 2 * A12 * y * z + A22 * z * z
                   + 2 * (B0 * x + B1 * y + B2 * z) + C;
        }
    }

    /// <param name="positions">Per wedge position.</param>
    /// <param name="triangles">Triangles as wedge indices.</param>
    /// <param name="targetVertices">Stop once this many wedges remain in use.</param>
    public static Result Simplify(IReadOnlyList<Vector3> positions, IReadOnlyList<(int a, int b, int c)> triangles, int targetVertices)
    {
        // ---- group wedges by position ----
        var posId = new int[positions.Count];
        var unique = new Dictionary<Vector3, int>();
        var posList = new List<Vector3>();
        for (var i = 0; i < positions.Count; i++)
        {
            if (!unique.TryGetValue(positions[i], out var id)) { id = posList.Count; unique[positions[i]] = id; posList.Add(positions[i]); }
            posId[i] = id;
        }
        var np = posList.Count;

        var tri = new int[triangles.Count * 3];
        var alive = new bool[triangles.Count];
        var posTris = new List<int>[np];
        for (var i = 0; i < np; i++) posTris[i] = new List<int>(8);
        var liveTriangles = 0;
        for (var t = 0; t < triangles.Count; t++)
        {
            var (a, b, c) = triangles[t];
            tri[t * 3] = a; tri[t * 3 + 1] = b; tri[t * 3 + 2] = c;
            if (posId[a] == posId[b] || posId[b] == posId[c] || posId[a] == posId[c]) continue; // degenerate
            alive[t] = true;
            liveTriangles++;
            posTris[posId[a]].Add(t); posTris[posId[b]].Add(t); posTris[posId[c]].Add(t);
        }

        int CountWedgesInUse()
        {
            var used = new HashSet<int>();
            for (var t = 0; t < alive.Length; t++)
                if (alive[t]) { used.Add(tri[t * 3]); used.Add(tri[t * 3 + 1]); used.Add(tri[t * 3 + 2]); }
            return used.Count;
        }
        var wedgesInUse = CountWedgesInUse();
        if (wedgesInUse <= targetVertices) return Collect();

        // ---- quadrics ----
        var q = new Quadric[np];
        var edgeUse = new Dictionary<(int, int), int>();
        for (var t = 0; t < alive.Length; t++)
        {
            if (!alive[t]) continue;
            int pa = posId[tri[t * 3]], pb = posId[tri[t * 3 + 1]], pc = posId[tri[t * 3 + 2]];
            var n = Vector3.Cross(posList[pb] - posList[pa], posList[pc] - posList[pa]);
            var area = n.Length();
            if (area < 1e-20f) continue;
            n /= area;
            var plane = Quadric.FromPlane(n, -Vector3.Dot(n, posList[pa]), area);
            q[pa].Add(plane); q[pb].Add(plane); q[pc].Add(plane);
            foreach (var e in new[] { Key(pa, pb), Key(pb, pc), Key(pc, pa) }) edgeUse[e] = edgeUse.GetValueOrDefault(e) + 1;
        }
        // Border edges: constrain movement perpendicular to the border.
        for (var t = 0; t < alive.Length; t++)
        {
            if (!alive[t]) continue;
            int[] p = { posId[tri[t * 3]], posId[tri[t * 3 + 1]], posId[tri[t * 3 + 2]] };
            var n = Vector3.Cross(posList[p[1]] - posList[p[0]], posList[p[2]] - posList[p[0]]);
            if (n.LengthSquared() < 1e-30f) continue;
            n = Vector3.Normalize(n);
            for (var k = 0; k < 3; k++)
            {
                int u = p[k], v = p[(k + 1) % 3];
                if (edgeUse.GetValueOrDefault(Key(u, v)) != 1) continue;
                var edge = posList[v] - posList[u];
                var len2 = edge.LengthSquared();
                if (len2 < 1e-20f) continue;
                var bn = Vector3.Normalize(Vector3.Cross(edge, n));
                var plane = Quadric.FromPlane(bn, -Vector3.Dot(bn, posList[u]), len2 * 10);
                q[u].Add(plane); q[v].Add(plane);
            }
        }

        // ---- priority queue of edge collapses ----
        var version = new int[np];
        var dead = new bool[np];
        var heap = new PriorityQueue<(int from, int to, int vf, int vt), double>();
        void Push(int a, int b)
        {
            var qa = q[a]; qa.Add(q[b]);
            var costAB = qa.Eval(posList[b]); // a -> b
            var costBA = qa.Eval(posList[a]); // b -> a
            if (costAB <= costBA) heap.Enqueue((a, b, version[a], version[b]), costAB);
            else heap.Enqueue((b, a, version[b], version[a]), costBA);
        }
        var seen = new HashSet<(int, int)>();
        for (var t = 0; t < alive.Length; t++)
        {
            if (!alive[t]) continue;
            int pa = posId[tri[t * 3]], pb = posId[tri[t * 3 + 1]], pc = posId[tri[t * 3 + 2]];
            foreach (var (u, v) in new[] { (pa, pb), (pb, pc), (pc, pa) })
                if (seen.Add(Key(u, v))) Push(u, v);
        }

        var wedgeMap = new Dictionary<int, int>();
        var collapses = 0;
        while (heap.Count > 0 && wedgesInUse > targetVertices)
        {
            var (from, to, vf, vt) = heap.Dequeue();
            if (dead[from] || dead[to] || version[from] != vf || version[to] != vt) continue;
            if (!TryCollapse(from, to)) continue;
            // The running count only approximates wedges that silently lose their last triangle; resync now and then.
            if (++collapses % 2000 == 0) wedgesInUse = CountWedgesInUse();
        }
        return Collect();

        bool TryCollapse(int p, int target)
        {
            var trisP = posTris[p].Where(t => alive[t]).Distinct().ToList();
            var shared = trisP.Where(t => HasPos(t, target)).ToList();
            if (shared.Count == 0) return false;

            // Link condition: positions adjacent to both ends must be exactly the shared triangles' third vertices.
            var nbP = Neighbors(p);
            var nbT = Neighbors(target);
            var common = nbP.Intersect(nbT).Count();
            if (common > shared.Count) return false;

            // Wedge mapping: every wedge of p must have a counterpart on target across the collapsing edge.
            wedgeMap.Clear();
            foreach (var t in trisP)
                for (var k = 0; k < 3; k++)
                {
                    var w = tri[t * 3 + k];
                    if (posId[w] != p || wedgeMap.ContainsKey(w)) continue;
                    var match = -1;
                    foreach (var s in trisP)
                    {
                        if (!HasPos(s, target) || !HasWedge(s, w)) continue;
                        for (var j = 0; j < 3; j++) if (posId[tri[s * 3 + j]] == target) { match = tri[s * 3 + j]; break; }
                        if (match >= 0) break;
                    }
                    if (match < 0) return false; // crosses a seam
                    wedgeMap[w] = match;
                }

            // No flipped or collapsed triangles.
            var newPos = posList[target];
            foreach (var t in trisP)
            {
                if (shared.Contains(t)) continue;
                var a = PosOf(t, 0); var b = PosOf(t, 1); var c = PosOf(t, 2);
                var before = Vector3.Cross(b - a, c - a);
                var a2 = posId[tri[t * 3]] == p ? newPos : a;
                var b2 = posId[tri[t * 3 + 1]] == p ? newPos : b;
                var c2 = posId[tri[t * 3 + 2]] == p ? newPos : c;
                var after = Vector3.Cross(b2 - a2, c2 - a2);
                var la = after.Length(); var lb = before.Length();
                if (la < 1e-12f) return false;
                if (lb > 1e-12f && Vector3.Dot(before, after) / (la * lb) < 0.25f) return false;
            }

            // Apply.
            var removedWedges = wedgeMap.Count;
            foreach (var t in shared) alive[t] = false;
            foreach (var t in trisP)
            {
                if (!alive[t]) continue;
                for (var k = 0; k < 3; k++)
                    if (wedgeMap.TryGetValue(tri[t * 3 + k], out var nw)) tri[t * 3 + k] = nw;
                posTris[target].Add(t);
            }
            // Wedges of the target that lost all their triangles are no longer in use.
            var targetWedgesBefore = new HashSet<int>();
            foreach (var t in shared) for (var k = 0; k < 3; k++) { var w = tri[t * 3 + k]; if (posId[w] != p) targetWedgesBefore.Add(w); }
            var stillUsed = new HashSet<int>();
            foreach (var w in targetWedgesBefore)
                foreach (var t in posTris[posId[w]])
                    if (alive[t] && HasWedge(t, w)) { stillUsed.Add(w); break; }
            removedWedges += targetWedgesBefore.Count - stillUsed.Count;

            wedgesInUse -= removedWedges;
            dead[p] = true;
            q[target].Add(q[p]);
            version[target]++;
            posTris[target] = posTris[target].Where(t => alive[t]).Distinct().ToList();
            foreach (var n in Neighbors(target)) { version[n]++; }
            foreach (var n in Neighbors(target)) foreach (var m in Neighbors(n)) Push(n, m);
            return true;
        }

        Vector3 PosOf(int t, int k) => posList[posId[tri[t * 3 + k]]];
        bool HasPos(int t, int p) => posId[tri[t * 3]] == p || posId[tri[t * 3 + 1]] == p || posId[tri[t * 3 + 2]] == p;
        bool HasWedge(int t, int w) => tri[t * 3] == w || tri[t * 3 + 1] == w || tri[t * 3 + 2] == w;

        HashSet<int> Neighbors(int p)
        {
            var set = new HashSet<int>();
            foreach (var t in posTris[p])
            {
                if (!alive[t]) continue;
                for (var k = 0; k < 3; k++) { var x = posId[tri[t * 3 + k]]; if (x != p) set.Add(x); }
            }
            return set;
        }

        Result Collect()
        {
            var list = new List<(int, int, int)>();
            var used = new HashSet<int>();
            for (var t = 0; t < alive.Length; t++)
            {
                if (!alive[t]) continue;
                list.Add((tri[t * 3], tri[t * 3 + 1], tri[t * 3 + 2]));
                used.Add(tri[t * 3]); used.Add(tri[t * 3 + 1]); used.Add(tri[t * 3 + 2]);
            }
            return new Result(list, used.Count);
        }
    }

    private static (int, int) Key(int a, int b) => a < b ? (a, b) : (b, a);
}
