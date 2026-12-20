using System.Numerics;
using System.Text.RegularExpressions;
using VRoidMasonSwap.Core.Formats;

namespace VRoidMasonSwap.Core.Retarget;

/// <summary>
/// Finds Mason's rig bones by role and maps VRM humanoid bones onto them.
/// RFG rigs use 3ds Max Biped style names ("pelvis", "spine2", "neck", "head", "l-thigh", "l-calf",
/// "l-foot", "l-forearm", "l-hand", ...). Matching is done on normalised names with several aliases and
/// falls back to the bone hierarchy where a name is unknown, so slightly different conventions still work.
/// </summary>
public sealed class BoneMap
{
    /// <summary>VRM humanoid name (VRM 1.0 naming) -> Mason rig bone index.</summary>
    public Dictionary<string, int> HumanoidToRig { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Rig bone index -> the humanoid bone that defines its position (only one per rig bone).</summary>
    public Dictionary<int, string> RigToHumanoid { get; } = new();

    public List<string> Report { get; } = new();

    public static readonly string[] Sides = { "left", "right" };

    /// <summary>Humanoid bones that are rotated to Mason's bind directions, each with the child that defines the direction.</summary>
    public static IEnumerable<(string bone, string child)> AlignedSegments()
    {
        yield return ("spine", "chest");
        yield return ("chest", "neck");
        yield return ("upperChest", "neck");
        yield return ("neck", "head");
        foreach (var s in Sides)
        {
            yield return ($"{s}Shoulder", $"{s}UpperArm");
            yield return ($"{s}UpperArm", $"{s}LowerArm");
            yield return ($"{s}LowerArm", $"{s}Hand");
            yield return ($"{s}Hand", $"{s}MiddleProximal");
            yield return ($"{s}UpperLeg", $"{s}LowerLeg");
            yield return ($"{s}LowerLeg", $"{s}Foot");
            yield return ($"{s}Foot", $"{s}Toes");
            yield return ($"{s}ThumbMetacarpal", $"{s}ThumbProximal");
            yield return ($"{s}ThumbProximal", $"{s}ThumbDistal");
            foreach (var f in new[] { "Index", "Middle", "Ring", "Little" })
            {
                yield return ($"{s}{f}Proximal", $"{s}{f}Intermediate");
                yield return ($"{s}{f}Intermediate", $"{s}{f}Distal");
            }
        }
    }

    private static readonly string[] FingerNames = { "Thumb", "Index", "Middle", "Ring", "Little" };

    private static string[] FingerSegments(int finger) => finger == 0
        ? new[] { "Metacarpal", "Proximal", "Distal" }
        : new[] { "Proximal", "Intermediate", "Distal" };

    private enum Side { None, Left, Right }

    private sealed record Info(RigFile.Bone Bone, Side Side, string Core);

    private static readonly Regex Excluded = new(@"(^|[^a-z])(vid|attach|nub|end|tag|prop|twist|helper|cam|camera|ik|dummy|weapon|gun|holster|pack|wrap|knife|cover|ponytail|hair|cape|coat|skirt|strap)", RegexOptions.IgnoreCase);

    private static Info Describe(RigFile.Bone b)
    {
        var n = b.Name.Trim().ToLowerInvariant();
        n = Regex.Replace(n, @"^bip0?1[\s_\-]*", "");
        var side = Side.None;
        var m = Regex.Match(n, @"^(l|left)[\s_\-.]+(.*)$");
        var r = Regex.Match(n, @"^(r|right)[\s_\-.]+(.*)$");
        var ms = Regex.Match(n, @"^(.*?)[\s_\-.]+(l|left)$");
        var rs = Regex.Match(n, @"^(.*?)[\s_\-.]+(r|right)$");
        if (m.Success) { side = Side.Left; n = m.Groups[2].Value; }
        else if (r.Success) { side = Side.Right; n = r.Groups[2].Value; }
        else if (ms.Success) { side = Side.Left; n = ms.Groups[1].Value; }
        else if (rs.Success) { side = Side.Right; n = rs.Groups[1].Value; }
        else if (n.StartsWith("left")) { side = Side.Left; n = n[4..]; }
        else if (n.StartsWith("right")) { side = Side.Right; n = n[5..]; }
        var core = Regex.Replace(n, @"[\s_\-.]", "");
        return new Info(b, side, core);
    }

    public static BoneMap Build(RigFile rig, IReadOnlyCollection<string> humanoidBones)
    {
        var map = new BoneMap();
        var infos = rig.Bones.Select(Describe).ToList();
        var usable = infos.Where(i => !Excluded.IsMatch(i.Bone.Name.ToLowerInvariant())).ToList();

        int Depth(int idx) { var d = 0; while (idx >= 0 && d < 512) { idx = rig.Bones[idx].Parent; d++; } return d; }
        bool IsAncestor(int a, int b) { var p = rig.Bones[b].Parent; while (p >= 0) { if (p == a) return true; p = rig.Bones[p].Parent; } return false; }
        int Descendants(int idx) => rig.Bones.Count(x => IsAncestor(idx, x.Index));

        RigFile.Bone? Pick(Func<Info, bool> pred, Side side)
        {
            var c = usable.Where(i => i.Side == side && pred(i)).ToList();
            if (c.Count == 0) return null;
            // Prefer the most "structural" candidate: many descendants, then shallow, then short name.
            return c.OrderByDescending(i => Descendants(i.Bone.Index)).ThenBy(i => Depth(i.Bone.Index)).ThenBy(i => i.Bone.Name.Length).First().Bone;
        }

        static bool Is(Info i, params string[] names) => names.Contains(i.Core);
        static bool StartsWith(Info i, params string[] names) => names.Any(n => i.Core.StartsWith(n));

        var pelvis = Pick(i => Is(i, "pelvis", "hips", "hip"), Side.None);
        var neck = Pick(i => Is(i, "neck", "neck1", "neck0"), Side.None);
        var head = Pick(i => Is(i, "head"), Side.None);

        var found = new Dictionary<string, RigFile.Bone?>();
        foreach (var (side, prefix) in new[] { (Side.Left, "left"), (Side.Right, "right") })
        {
            found[prefix + "Shoulder"] = Pick(i => StartsWith(i, "clavicle", "collar", "shoulder"), side);
            found[prefix + "UpperArm"] = Pick(i => Is(i, "upperarm", "uparm", "arm", "bicep", "humerus"), side);
            found[prefix + "LowerArm"] = Pick(i => Is(i, "forearm", "lowerarm", "elbow", "foreArm"), side);
            found[prefix + "Hand"] = Pick(i => Is(i, "hand", "wrist", "palm"), side);
            found[prefix + "UpperLeg"] = Pick(i => Is(i, "thigh", "upperleg", "upleg", "femur"), side);
            found[prefix + "LowerLeg"] = Pick(i => Is(i, "calf", "lowerleg", "shin", "knee", "leg"), side);
            found[prefix + "Foot"] = Pick(i => Is(i, "foot", "ankle"), side);
            found[prefix + "Toes"] = Pick(i => Is(i, "toe", "toe0", "toes", "ball", "toebase"), side);

            // Fingers: Biped "finger<N><segment>" (finger0 = thumb) or named fingers.
            for (var f = 0; f < 5; f++)
            {
                var segs = FingerSegments(f);
                for (var s = 0; s < 3; s++)
                {
                    var fi = f; var si = s;
                    var bone = Pick(i =>
                    {
                        var mm = Regex.Match(i.Core, @"^finger(\d)(\d?)$");
                        if (mm.Success)
                            return int.Parse(mm.Groups[1].Value) == fi && (mm.Groups[2].Value == "" ? 0 : int.Parse(mm.Groups[2].Value)) == si;
                        var named = Regex.Match(i.Core, @"^(thumb|index|middle|ring|pinky|little)(\d{0,2})$");
                        if (!named.Success) return false;
                        var idx = named.Groups[1].Value switch { "thumb" => 0, "index" => 1, "middle" => 2, "ring" => 3, _ => 4 };
                        // "index0/1/2" is zero based, "index1/2/3" one based, a bare "index" is the first segment,
                        // "thumb1/thumb11/thumb12" (Mason) uses the second digit as the segment.
                        var digits = named.Groups[2].Value;
                        var zeroBased = rig.Bones.Any(x => Describe(x).Core == named.Groups[1].Value + "0");
                        var seg = digits == "" ? 0 : digits.Length == 2 ? digits[1] - '0' : int.Parse(digits) - (zeroBased ? 0 : 1);
                        return idx == fi && seg == si;
                    }, side);
                    found[$"{prefix}{FingerNames[f]}{segs[s]}"] = bone;
                }
            }
        }

        // Rigs without plain upper arm / forearm / thigh / calf bones (Mason's arms only have twist bones:
        // l-upperarmtwist1/2, l-foretwist/1). Use the twist bone nearest the joint as the limb bone.
        foreach (var (side, prefix) in new[] { (Side.Left, "left"), (Side.Right, "right") })
        {
            Vector3? shoulder = found[prefix + "Shoulder"]?.BindPosition;
            Vector3? hip = (found[prefix + "UpperLeg"] ?? pelvis)?.BindPosition;
            RigFile.Bone? Twist(string pattern, Vector3? nearTo)
            {
                var c = infos.Where(i => i.Side == side && Regex.IsMatch(i.Core, pattern)).Select(i => i.Bone).ToList();
                if (c.Count == 0) return null;
                return nearTo is { } p
                    ? c.OrderBy(b => Vector3.Distance(b.BindPosition, p)).First()
                    : c.OrderBy(b => Depth(b.Index)).ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase).First();
            }
            if (found[prefix + "UpperArm"] == null)
                found[prefix + "UpperArm"] = Twist(@"^(upperarm|uparm|arm)(twist|roll)\d*$", shoulder);
            if (found[prefix + "LowerArm"] == null)
                found[prefix + "LowerArm"] = Twist(@"^(forearm|fore|lowerarm|elbow)(twist|roll)\d*$", found[prefix + "UpperArm"]?.BindPosition ?? shoulder);
            if (found[prefix + "UpperLeg"] == null)
                found[prefix + "UpperLeg"] = Twist(@"^(thigh|upperleg|upleg)(twist|roll)\d*$", hip);
            if (found[prefix + "LowerLeg"] == null)
                found[prefix + "LowerLeg"] = Twist(@"^(calf|lowerleg|shin|leg)(twist|roll)\d*$", found[prefix + "UpperLeg"]?.BindPosition);
            // An upper arm found this way must sit closer to the shoulder than the elbow does.
            if (found[prefix + "UpperArm"] is { } ua && found[prefix + "LowerArm"] is { } elbow && found[prefix + "Hand"] is { } hand &&
                Vector3.Distance(ua.BindPosition, hand.BindPosition) <= Vector3.Distance(elbow.BindPosition, hand.BindPosition))
                found[prefix + "LowerArm"] = null;
        }

        // Structural fallbacks.
        if (pelvis == null && found["leftUpperLeg"] is { } lt && lt.Parent >= 0) pelvis = rig.Bones[lt.Parent];
        foreach (var prefix in Sides)
        {
            if (found[prefix + "LowerArm"] == null && found[prefix + "UpperArm"] is { } ua && found[prefix + "Hand"] is { } hd)
                found[prefix + "LowerArm"] = MiddleOfPath(rig, ua.Index, hd.Index);
            if (found[prefix + "LowerLeg"] == null && found[prefix + "UpperLeg"] is { } th && found[prefix + "Foot"] is { } ft)
                found[prefix + "LowerLeg"] = MiddleOfPath(rig, th.Index, ft.Index);
            if (found[prefix + "Shoulder"] == null && found[prefix + "UpperArm"] is { } ua2 && ua2.Parent >= 0)
            {
                var parent = rig.Bones[ua2.Parent];
                if (Describe(parent).Side != Side.None) found[prefix + "Shoulder"] = parent;
            }
        }
        if (head == null && neck != null) head = rig.Bones.Where(x => x.Parent == neck.Index).OrderByDescending(x => Descendants(x.Index)).FirstOrDefault();

        var missing = new List<string>();
        if (pelvis == null) missing.Add("pelvis");
        if (head == null) missing.Add("head");
        foreach (var req in new[] { "UpperArm", "LowerArm", "Hand", "UpperLeg", "LowerLeg", "Foot" })
            foreach (var s in Sides)
                if (found[s + req] == null) missing.Add(s + req);
        if (missing.Count > 0)
            throw new InvalidOperationException(
                "Could not identify these bones in Mason's skeleton: " + string.Join(", ", missing) +
                ".\nSkeleton bones: " + string.Join(", ", rig.Bones.Select(b => b.Name)));

        // Spine chain: bones strictly between pelvis and neck (or head), skipping excluded ones.
        var top = neck ?? head!;
        var chain = PathBetween(rig, pelvis!.Index, top.Index).Where(i => i != pelvis.Index && i != top.Index)
            .Where(i => usable.Any(u => u.Bone.Index == i)).ToList();

        void Assign(string humanoid, RigFile.Bone? bone)
        {
            if (bone == null || !humanoidBones.Contains(humanoid)) return;
            map.HumanoidToRig[humanoid] = bone.Index;
            map.RigToHumanoid.TryAdd(bone.Index, humanoid);
        }

        Assign("hips", pelvis);
        var torso = new[] { "spine", "chest", "upperChest" }.Where(humanoidBones.Contains).ToList();
        if (chain.Count > 0)
        {
            for (var t = 0; t < torso.Count; t++)
            {
                int ci;
                if (chain.Count >= torso.Count)
                    ci = torso.Count == 1 ? 0 : (int)Math.Round(t * (chain.Count - 1) / (double)(torso.Count - 1));
                else ci = Math.Min(t, chain.Count - 1);
                Assign(torso[t], rig.Bones[chain[ci]]);
            }
        }
        else foreach (var t in torso) map.HumanoidToRig[t] = pelvis.Index;
        Assign("neck", neck);
        Assign("head", head);
        if (!humanoidBones.Contains("neck") && neck != null) map.Report.Add("Avatar has no neck bone; Mason's neck follows the chest.");
        foreach (var (k, v) in found) Assign(k, v);

        // Fingers the rig does not have: share the nearest available finger, else the hand.
        foreach (var s in Sides)
        {
            for (var f = 0; f < 5; f++)
            {
                var segs = FingerSegments(f);
                for (var g = 0; g < 3; g++)
                {
                    var hb = $"{s}{FingerNames[f]}{segs[g]}";
                    if (!humanoidBones.Contains(hb) || map.HumanoidToRig.ContainsKey(hb)) continue;
                    int? target = null;
                    for (var d = 1; d < 5 && target == null; d++)
                        foreach (var alt in new[] { f - d, f + d })
                        {
                            if (alt < 1 || alt > 4 || f == 0) continue;
                            if (map.HumanoidToRig.TryGetValue($"{s}{FingerNames[alt]}{FingerSegments(alt)[g]}", out var t)) { target = t; break; }
                        }
                    map.HumanoidToRig[hb] = target ?? map.HumanoidToRig[$"{s}Hand"];
                }
            }
        }

        // Sanity: left bones must sit on one side of the body and right bones on the other.
        var la = rig.Bones[map.HumanoidToRig["leftUpperArm"]].BindPosition;
        var ra = rig.Bones[map.HumanoidToRig["rightUpperArm"]].BindPosition;
        var ll = rig.Bones[map.HumanoidToRig["leftUpperLeg"]].BindPosition;
        var rl = rig.Bones[map.HumanoidToRig["rightUpperLeg"]].BindPosition;
        if (Vector3.Dot(la - ra, ll - rl) <= 0)
            throw new InvalidOperationException("Mason's skeleton has inconsistent left/right bone names; cannot map the avatar safely.");

        map.Report.Add($"Mapped {map.HumanoidToRig.Count} avatar bones onto Mason's skeleton ({rig.Bones.Count} bones).");
        map.Report.Add("Key bones: " + string.Join(", ", new[] { "hips", "spine", "chest", "neck", "head", "leftUpperArm", "leftLowerArm", "leftHand", "leftUpperLeg", "leftLowerLeg", "leftFoot" }
            .Where(map.HumanoidToRig.ContainsKey).Select(h => $"{h}->{rig.Bones[map.HumanoidToRig[h]].Name}")));
        return map;
    }

    private static List<int> PathBetween(RigFile rig, int ancestor, int descendant)
    {
        var path = new List<int>();
        var p = descendant;
        while (p >= 0 && p != ancestor) { path.Add(p); p = rig.Bones[p].Parent; }
        if (p != ancestor) return new List<int>();
        path.Add(ancestor);
        path.Reverse();
        return path;
    }

    private static RigFile.Bone? MiddleOfPath(RigFile rig, int a, int b)
    {
        var path = PathBetween(rig, a, b);
        return path.Count >= 3 ? rig.Bones[path[path.Count / 2]] : null;
    }
}
