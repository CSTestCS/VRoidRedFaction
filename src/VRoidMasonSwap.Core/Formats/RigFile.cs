using System.Numerics;
using VRoidMasonSwap.Core.IO;

namespace VRoidMasonSwap.Core.Formats;

/// <summary>
/// .rig_pc skeleton. Layout reference: RFGM.Formats RigFile.cs / AnimBone.cs / AnimTag.cs (MIT).
///   header (64): name[32], flags, numBones, numCommonBones, numVirtualBones, numTags, 3 x offset (0)
///   u32 boneNameChecksums[numBones]
///   bone[numBones] (36): nameOffset, invTranslation(v3), relBoneTranslation(v3), parentIndex, vid
///   tag[numTags]   (60): nameOffset, rotation(3x3), translation(v3), parentIndex, vid
///   names
/// The bind pose is translation-only: a bone's bind position is -InvTranslation and
/// RelBoneTranslation is that position relative to the parent's. Animations rotate bones about those
/// points, which is what lets us move the bones to the avatar's proportions.
/// </summary>
public sealed class RigFile
{
    public sealed class Bone
    {
        public required string Name { get; init; }
        public int Index;
        public Vector3 InvTranslation;
        public Vector3 RelTranslation;
        public int Parent;
        public int Vid;
        internal int Pos;
        public Vector3 BindPosition => -InvTranslation;
        public override string ToString() => $"{Index}:{Name}";
    }

    public sealed class Tag
    {
        public required string Name { get; init; }
        public Vector3 Translation;
        public int Parent;
        internal int Pos;
    }

    public string Name { get; }
    public byte[] Bytes { get; }
    public string InternalName { get; private set; } = "";
    public int NumCommonBones { get; private set; }
    public int NumVirtualBones { get; private set; }
    public List<Bone> Bones { get; } = new();
    public List<Tag> Tags { get; } = new();

    private RigFile(string name, byte[] bytes) { Name = name; Bytes = bytes; }

    public static RigFile Read(string name, byte[] b)
    {
        var r = new RigFile(name, b);
        r.InternalName = Bin.CStr(b, 0);
        if (r.InternalName.Length > 32) r.InternalName = r.InternalName[..32];
        var numBones = Bin.I32(b, 36);
        r.NumCommonBones = Bin.I32(b, 40);
        r.NumVirtualBones = Bin.I32(b, 44);
        var numTags = Bin.I32(b, 48);
        Bin.Require(numBones > 0 && numBones < 1024 && numTags >= 0 && numTags < 4096, $"{name}: not a rig file");
        Bin.Require(Bin.I32(b, 52) == 0 && Bin.I32(b, 56) == 0 && Bin.I32(b, 60) == 0, $"{name}: unexpected rig layout (non-zero offsets)");
        var p = 64 + numBones * 4;
        var bonesStart = p;
        var tagsStart = bonesStart + numBones * 36;
        var namesStart = tagsStart + numTags * 60;
        Bin.Require(namesStart <= b.Length, $"{name}: rig file is truncated");
        for (var i = 0; i < numBones; i++)
        {
            var o = bonesStart + i * 36;
            r.Bones.Add(new Bone
            {
                Name = Bin.CStr(b, namesStart + Bin.I32(b, o)),
                Index = i,
                Pos = o,
                InvTranslation = Bin.V3(b, o + 4),
                RelTranslation = Bin.V3(b, o + 16),
                Parent = Bin.I32(b, o + 28),
                Vid = Bin.I32(b, o + 32),
            });
        }
        for (var i = 0; i < numTags; i++)
        {
            var o = tagsStart + i * 60;
            r.Tags.Add(new Tag
            {
                Name = Bin.CStr(b, namesStart + Bin.I32(b, o)),
                Pos = o,
                Translation = Bin.V3(b, o + 40),
                Parent = Bin.I32(b, o + 52),
            });
        }
        return r;
    }

    public Bone? Find(string name) => Bones.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// How well the translation-only bind pose model fits this rig: the largest gap between
    /// -InvTranslation(child) and -InvTranslation(parent) + RelTranslation(child). Near zero means the
    /// rig can be re-proportioned safely by editing these two fields.
    /// </summary>
    public float BindPoseConsistencyError()
    {
        float worst = 0;
        foreach (var bone in Bones)
        {
            if (bone.Parent < 0 || bone.Parent >= Bones.Count) continue;
            var expected = Bones[bone.Parent].BindPosition + bone.RelTranslation;
            worst = MathF.Max(worst, Vector3.Distance(expected, bone.BindPosition));
        }
        return worst;
    }

    /// <summary>True when root bones store their absolute position in RelTranslation.</summary>
    private bool RootRelIsAbsolute => Bones.Where(x => x.Parent < 0).All(x => Vector3.Distance(x.RelTranslation, x.BindPosition) < 1e-3f);

    /// <summary>Write new bind positions (one per bone) and rescale tag offsets per parent bone.</summary>
    public byte[] WithBindPositions(IReadOnlyList<Vector3> positions, IReadOnlyList<float>? tagScalePerBone = null)
    {
        Bin.Require(positions.Count == Bones.Count, "bone count mismatch");
        var b = (byte[])Bytes.Clone();
        var rootAbsolute = RootRelIsAbsolute;
        foreach (var bone in Bones)
        {
            var pos = positions[bone.Index];
            Bin.WV3(b, bone.Pos + 4, -pos);
            Vector3 rel;
            if (bone.Parent >= 0 && bone.Parent < Bones.Count) rel = pos - positions[bone.Parent];
            else rel = rootAbsolute ? pos : bone.RelTranslation;
            Bin.WV3(b, bone.Pos + 16, rel);
        }
        if (tagScalePerBone != null)
        {
            foreach (var tag in Tags)
            {
                if (tag.Parent < 0 || tag.Parent >= Bones.Count) continue;
                Bin.WV3(b, tag.Pos + 40, tag.Translation * tagScalePerBone[tag.Parent]);
            }
        }
        return b;
    }
}
