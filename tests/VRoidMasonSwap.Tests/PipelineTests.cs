using System.Numerics;
using System.Text;
using VRoidMasonSwap.Core.Formats;
using VRoidMasonSwap.Core.Install;
using VRoidMasonSwap.Core.Mesh;
using VRoidMasonSwap.Core.Retarget;
using VRoidMasonSwap.Core.Textures;
using VRoidMasonSwap.Core.Vrm;
using System.Text.RegularExpressions;
using Xunit;
using Xunit.Abstractions;

namespace VRoidMasonSwap.Tests;

public class PipelineTests
{
    private readonly ITestOutputHelper _out;
    public PipelineTests(ITestOutputHelper output) => _out = output;

    private static string? Sample(string name)
    {
        var dir = Environment.GetEnvironmentVariable("RFG_SAMPLES");
        if (dir == null) return null;
        var p = Path.Combine(dir, name);
        return File.Exists(p) ? p : null;
    }

    private static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "vms_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    [Fact]
    public void SyntheticMasonParsesAndRoundTrips()
    {
        var bones = SyntheticGame.Skeleton();
        var (cpu, gpu) = SyntheticGame.Mesh(bones, "d.tga", "n.tga");
        var mesh = CharacterMesh.Read("mason.ccmesh_pc", cpu, gpu);
        Assert.True(mesh.IsStrip);
        Assert.Equal(2, mesh.Submeshes.Count);
        Assert.Equal(2, mesh.Materials[0].Textures.Count);
        Assert.Equal("n.tga", mesh.Materials[0].Textures[1].name);
        Assert.Null(mesh.RoundTripCheck());
        Assert.Equal(1, mesh.FrontWinding());

        var rig = RigFile.Read("mason.rig_pc", SyntheticGame.Rig(bones));
        Assert.Equal(bones.Count, rig.Bones.Count);
        Assert.True(rig.BindPoseConsistencyError() < 1e-5f);
        var space = BoneSpace.Detect(mesh, rig);
        Assert.True(space.UsesPalette);
        Assert.Equal(rig.Find("head")!.Index, space.ToRig(space.FromRig(rig.Find("head")!.Index)));
    }

    [Fact]
    public void BoneMapFindsBipedBones()
    {
        var rig = RigFile.Read("mason.rig_pc", SyntheticGame.Rig(SyntheticGame.Skeleton()));
        var humanoid = new[] { "hips", "spine", "chest", "upperChest", "neck", "head", "leftUpperArm", "leftLowerArm", "leftHand", "rightUpperArm", "rightLowerArm", "rightHand",
            "leftUpperLeg", "leftLowerLeg", "leftFoot", "leftToes", "rightUpperLeg", "rightLowerLeg", "rightFoot", "rightToes", "leftShoulder", "rightShoulder", "leftIndexProximal" };
        var map = BoneMap.Build(rig, humanoid);
        string R(string h) => rig.Bones[map.HumanoidToRig[h]].Name;
        Assert.Equal("pelvis", R("hips"));
        Assert.Equal("l-thigh", R("leftUpperLeg"));
        Assert.Equal("r-calf", R("rightLowerLeg"));
        Assert.Equal("l-forearm", R("leftLowerArm"));
        Assert.Equal("r-hand", R("rightHand"));
        Assert.Equal("l-toe0", R("leftToes"));
        Assert.Equal("l-clavicle", R("leftShoulder"));
        Assert.Equal("head", R("head"));
        Assert.Equal("spine", R("spine"));
        Assert.Equal("spine2", R("upperChest"));
        Assert.Equal("l-finger1", R("leftIndexProximal"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BoneMapHandlesMasonsTwistOnlyArms(bool chained)
    {
        var rig = RigFile.Read("mason.rig_pc", SyntheticGame.Rig(SyntheticGame.MasonSkeleton(chained)));
        // The rig file must list the bones exactly as the game's mason.rig_pc does.
        Assert.Equal("root, pelvis, l-thigh, r-thigh, spine, l-calf, r-calf, spine1, l-foot, r-foot, spine2, l-toe0, r-toe0, neck, head, l-clavicle, r-clavicle, " +
                     "l-upperarmtwist1, r-upperarmtwist1, l-upperarmtwist2, r-upperarmtwist2, l-foretwist, r-foretwist, l-foretwist1, r-foretwist1, l-hand, r-hand, " +
                     "l-finger1, l-finger2, l-finger3, l-finger4, l-handprop, l-thumb1, r-finger1, r-finger2, r-finger3, r-finger4, r-handprop, r-thumb1, " +
                     "l-finger11, l-finger21, l-finger31, l-finger41, l-thumb11, r-finger11, r-finger21, r-finger31, r-finger41, r-thumb11, spinebend, l-eye, r-eye, camera",
            string.Join(", ", rig.Bones.Select(b => b.Name)));
        var humanoid = new[] { "hips", "spine", "chest", "upperChest", "neck", "head", "leftShoulder", "rightShoulder", "leftUpperArm", "leftLowerArm", "leftHand",
            "rightUpperArm", "rightLowerArm", "rightHand", "leftUpperLeg", "leftLowerLeg", "leftFoot", "leftToes", "rightUpperLeg", "rightLowerLeg", "rightFoot", "rightToes",
            "leftThumbMetacarpal", "leftThumbProximal", "leftThumbDistal", "leftIndexProximal", "leftIndexIntermediate", "leftLittleProximal", "rightMiddleIntermediate" };
        var map = BoneMap.Build(rig, humanoid);
        string R(string h) => rig.Bones[map.HumanoidToRig[h]].Name;
        Assert.Equal("l-upperarmtwist1", R("leftUpperArm"));
        Assert.Equal("r-upperarmtwist1", R("rightUpperArm"));
        Assert.Equal("l-foretwist", R("leftLowerArm"));
        Assert.Equal("r-foretwist", R("rightLowerArm"));
        Assert.Equal("l-hand", R("leftHand"));
        Assert.Equal("l-clavicle", R("leftShoulder"));
        Assert.Equal("l-thumb1", R("leftThumbMetacarpal"));
        Assert.Equal("l-thumb11", R("leftThumbProximal"));
        Assert.Equal("l-finger1", R("leftIndexProximal"));
        Assert.Equal("l-finger11", R("leftIndexIntermediate"));
        Assert.Equal("l-finger4", R("leftLittleProximal"));
        Assert.Equal("r-finger21", R("rightMiddleIntermediate"));
        Assert.Equal("spine", R("spine"));
        Assert.Equal("spine2", R("upperChest"));
    }

    [Fact]
    public void SimplifierReducesAGrid()
    {
        var pos = new List<Vector3>();
        var tris = new List<(int, int, int)>();
        const int n = 60;
        for (var y = 0; y <= n; y++) for (var x = 0; x <= n; x++) pos.Add(new Vector3(x, MathF.Sin(x * 0.2f) * 2, y));
        for (var y = 0; y < n; y++) for (var x = 0; x < n; x++)
        {
            int a = y * (n + 1) + x, b = a + 1, c = a + n + 1, d = c + 1;
            tris.Add((a, c, b)); tris.Add((b, c, d));
        }
        var r = Simplifier.Simplify(pos, tris, 800);
        Assert.True(r.Vertices <= 800, $"{r.Vertices} vertices left");
        Assert.True(r.Triangles.Count > 100);
        // Every remaining triangle keeps its orientation (normals pointing up-ish like the input).
        foreach (var (a, b, c) in r.Triangles)
            Assert.True(Vector3.Cross(pos[b] - pos[a], pos[c] - pos[a]).Y > 0);
    }

    [Fact]
    public void EncoderProducesExactFrameSizes()
    {
        var img = new RgbaImage(64, 64);
        for (var y = 0; y < 64; y++) for (var x = 0; x < 64; x++)
        {
            var o = (y * 64 + x) * 4;
            img.Pixels[o] = (byte)(x * 4); img.Pixels[o + 1] = (byte)(y * 4); img.Pixels[o + 2] = 128; img.Pixels[o + 3] = (byte)(x < 32 ? 255 : 0);
        }
        foreach (var (fmt, size) in new[] { (400, 128), (401, 64), (402, 256), (407, 32) })
        {
            var (pc, _) = SyntheticGame.Peg(("t.tga", size, (ushort)fmt));
            var t = PegFile.Read(pc).Textures[0];
            var frame = TextureEncoder.EncodeFrame(img, t);
            Assert.Equal((int)t.FrameSize, frame.Length);
        }
        // DXT1 of a flat colour decodes back to (nearly) that colour.
        var flat = new RgbaImage(4, 4);
        for (var i = 0; i < 16; i++) { flat.Pixels[i * 4] = 200; flat.Pixels[i * 4 + 1] = 100; flat.Pixels[i * 4 + 2] = 50; flat.Pixels[i * 4 + 3] = 255; }
        var (fc, _) = SyntheticGame.Peg(("f.tga", 4, 400));
        var block = TextureEncoder.EncodeFrame(flat, PegFile.Read(fc).Textures[0]);
        var c0 = BitConverter.ToUInt16(block, 0);
        Assert.InRange((c0 >> 11) * 255 / 31, 190, 210);
        Assert.InRange(((c0 >> 5) & 63) * 255 / 63, 92, 108);
    }

    [Theory]
    [InlineData("Seed-san.vrm", 1)]
    [InlineData("AliciaSolid_vrm-0.51.vrm", 0)]
    public void VrmSamplesLoad(string file, int version)
    {
        var path = Sample(file);
        if (path == null) return;
        var vrm = VrmModel.Load(path);
        Assert.Equal(version, vrm.SpecVersion);
        Assert.True(vrm.VertexCount > 1000);
        foreach (var h in new[] { "hips", "head", "leftUpperArm", "rightFoot", "leftLowerLeg" }) Assert.True(vrm.Humanoid.ContainsKey(h), h);
        var head = vrm.Nodes[vrm.Humanoid["head"]].WorldPosition;
        var hips = vrm.Nodes[vrm.Humanoid["hips"]].WorldPosition;
        Assert.True(head.Y > hips.Y + 0.3f);
        Assert.NotNull(vrm.Image(0));
        _out.WriteLine($"{vrm.Title} by {vrm.Author}: {vrm.VertexCount} verts, {vrm.Materials.Count} materials, {string.Join("; ", vrm.LicenseNotes)}");
    }

    [Theory]
    [InlineData("Seed-san.vrm", ProportionMode.KeepAvatarProportions, true, false)]
    [InlineData("AliciaSolid_vrm-0.51.vrm", ProportionMode.KeepAvatarProportions, true, false)]
    [InlineData("AliciaSolid_vrm-0.51.vrm", ProportionMode.KeepAvatarProportions, false, true)]
    [InlineData("AliciaSolid_vrm-0.51.vrm", ProportionMode.MatchMasonSkeleton, true, false)]
    public void EndToEndOnSyntheticGame(string file, ProportionMode mode, bool chainedTwists, bool texturesElsewhere)
    {
        var path = Sample(file);
        if (path == null) return;
        var root = TempDir();
        try
        {
            SyntheticGame.Create(root, chainedTwists, texturesElsewhere);
            var originals = Directory.GetFiles(Path.Combine(root, "data")).ToDictionary(f => f, File.ReadAllBytes);
            var game = new GameFolder(root);
            var swap = new MasonSwap(game, s => _out.WriteLine(s));
            swap.Analyze();
            var vrm = VrmModel.Load(path);
            var result = swap.Build(vrm, new SwapOptions { Proportions = mode, MaxVertices = 8000 });
            Assert.Contains(result.Files.Keys, k => k.EndsWith("humans.vpp_pc"));
            Assert.Contains(result.Files.Keys, k => k.EndsWith("table.vpp_pc"));
            Assert.DoesNotContain(result.Files.Keys, k => k.EndsWith("unrelated.vpp_pc"));

            swap.Install(result);
            var previewImage = PreviewRenderer.Render(result.Preview, 640, 480);
            Assert.Contains(Enumerable.Range(0, previewImage.Width * previewImage.Height), i => previewImage.Pixels[i * 4] > 120);
            var previewDir = Environment.GetEnvironmentVariable("PREVIEW_OUT");
            if (previewDir != null) Png.Save(previewImage, Path.Combine(previewDir, $"{Path.GetFileNameWithoutExtension(file)}_{mode}.png"));

            // ---- read the installed files back exactly like the game would ----
            var humans = Packfile.ReadFile(Path.Combine(root, "data", "humans.vpp_pc"));
            var str2 = Packfile.Read("rfg_PC.str2_pc", humans.Find("rfg_PC.str2_pc")!.Data);
            Assert.True(str2.Compressed && str2.Condensed);
            var asm = AsmFile.Read("humans.asm_pc", humans.Find("humans.asm_pc")!.Data);
            Assert.Empty(AsmFile.Verify(asm.FindContainer("rfg_PC.str2_pc")!, str2));

            var mesh = CharacterMesh.Read("mason.ccmesh_pc", str2.Find("mason.ccmesh_pc")!.Data, str2.Find("mason.gcmesh_pc")!.Data);
            Assert.InRange((int)mesh.NumVertices, 500, 8000);
            Assert.True(mesh.IsStrip);
            var misc = Packfile.ReadFile(Path.Combine(root, "data", "misc.vpp_pc"));
            Assert.Null(misc.SelfCheck());
            var rig = RigFile.Read("mason.rig_pc", misc.Find("mason.rig_pc")!.Data);
            Assert.True(rig.BindPoseConsistencyError() < 1e-4f);
            var space = BoneSpace.Detect(mesh, rig);

            // Height: the avatar stands on the ground and is as tall as Mason (1.8).
            var ys = mesh.Vertices.Select(v => v.Position.Y).ToList();
            _out.WriteLine($"Avatar spans Y {ys.Min():0.000} .. {ys.Max():0.000}");
            Assert.InRange(ys.Min(), -0.05f, 0.08f);
            // Keep-proportions mode scales the avatar to Mason's height; fit-to-skeleton mode follows his joints instead.
            if (mode == ProportionMode.KeepAvatarProportions) Assert.InRange(ys.Max() - ys.Min(), 1.7f, 1.9f);
            else Assert.InRange(ys.Max() - ys.Min(), 1.6f, 2.1f);
            // Faces +Z like Mason: the nose/toes side is in front. Feet extend forward.
            var feet = mesh.Vertices.Where(v => v.Position.Y < 0.1f).ToList();
            Assert.True(feet.Average(v => v.Position.Z) > -0.05f);

            // Weights sum to 255 and point at sensible bones: head vertices on the head, feet on legs.
            foreach (var v in mesh.Vertices) Assert.Equal(255, v.W0 + v.W1 + v.W2 + v.W3);
            var headBone = rig.Find("head")!.Index;
            var top = mesh.Vertices.OrderByDescending(v => v.Position.Y).Take(50).ToList();
            // (Seed-san's chest-mounted robot arm is not head geometry, so this sample is only used in keep-proportions mode.)
            Assert.True(top.Count(v => space.ToRig(v.B0) == headBone || rig.Bones[space.ToRig(v.B0)].Name.Contains("head")) > 40);
            var low = mesh.Vertices.Where(v => v.Position.Y < 0.2f).ToList();
            Assert.All(low, v => Assert.Matches("foot|calf|toe|thigh", rig.Bones[space.ToRig(v.B0)].Name));
            // Vertices around the left hand bone are skinned to the left arm (accessories may sit elsewhere).
            var lh = rig.Find("l-hand")!.BindPosition;
            Assert.True(lh.X > 0.3f);
            var nearHand = mesh.Vertices.Where(v => Vector3.Distance(v.Position, lh) < 0.06f).ToList();
            _out.WriteLine("near l-hand: " + string.Join(", ", nearHand.GroupBy(v => rig.Bones[space.ToRig(v.B0)].Name).Select(g => $"{g.Key}={g.Count()}")));
            Assert.NotEmpty(nearHand);
            Assert.True(nearHand.Count(v => Regex.IsMatch(rig.Bones[space.ToRig(v.B0)].Name, "^l-(hand|finger|thumb|fore)")) > nearHand.Count * 0.8);

            if (mode == ProportionMode.MatchMasonSkeleton)
                Assert.Equal(SyntheticGame.Rig(SyntheticGame.MasonSkeleton(chainedTwists)), misc.Find("mason.rig_pc")!.Data);
            else
            {
                // Twist bones that carry no avatar weight still sit on the avatar's arm, between shoulder and elbow / elbow and wrist.
                foreach (var side in new[] { "l", "r" })
                {
                    Vector3 B(string n) => rig.Find($"{side}-{n}")!.BindPosition;
                    var mid = (B("upperarmtwist1") + B("foretwist")) / 2;
                    Assert.True(Vector3.Distance(B("upperarmtwist2"), mid) < Vector3.Distance(B("upperarmtwist1"), B("foretwist")) * 0.25f);
                    var mid2 = (B("foretwist") + B("hand")) / 2;
                    Assert.True(Vector3.Distance(B("foretwist1"), mid2) < Vector3.Distance(B("foretwist"), B("hand")) * 0.25f);
                }
                // Bones moved to the avatar: still a valid T-pose layout with left on +X and the head above the hips.
                Assert.True(rig.Find("l-hand")!.BindPosition.X > 0.3f);
                Assert.True(rig.Find("head")!.BindPosition.Y > rig.Find("pelvis")!.BindPosition.Y + 0.3f);
            }

            // Textures were written into the original frames, wherever they are stored.
            Packfile texHolder = str2;
            if (texturesElsewhere)
            {
                var skins = Packfile.ReadFile(Path.Combine(root, "data", "skins.vpp_pc"));
                texHolder = Packfile.Read("mason_textures.str2_pc", skins.Find("mason_textures.str2_pc")!.Data);
                Assert.Empty(AsmFile.Verify(AsmFile.Read("skins.asm_pc", skins.Find("skins.asm_pc")!.Data).FindContainer("mason_textures")!, texHolder));
            }
            var pegName = texturesElsewhere ? "mason_body" : "mason";
            var peg = PegFile.Read(texHolder.Find(pegName + ".cpeg_pc")!.Data);
            var gpeg = texHolder.Find(pegName + ".gpeg_pc")!.Data;
            Assert.Equal(peg.Textures.Sum(t => (long)t.FrameSize), gpeg.Length);
            Assert.Contains(gpeg, b => b != 0x5A);

            Assert.DoesNotContain("mason_head", Encoding.Latin1.GetString(misc.Find("character.xtbl")!.Data));
            var table = Packfile.ReadFile(Path.Combine(root, "data", "table.vpp_pc"));
            Assert.Null(table.SelfCheck());
            var xml = Encoding.Latin1.GetString(table.Find("character.xtbl")!.Data);
            Assert.DoesNotContain("mason_head", xml);
            Assert.Contains("base_hires_head", xml);
            Assert.Contains("<Chance>0</Chance>", xml);

            // ---- restore puts back the exact original bytes ----
            game.Restore(s => _out.WriteLine(s));
            foreach (var (f, bytes) in originals) Assert.Equal(bytes, File.ReadAllBytes(f));

            // Installing twice works from the originals (backup is reused, not overwritten by our files).
            var log2 = new List<string>();
            var swap2 = new MasonSwap(game, log2.Add);
            swap2.Analyze();
            swap2.Install(swap2.Build(vrm, new SwapOptions { Proportions = mode, MaxVertices = 4000 }));
            var log3 = new List<string>();
            var swap2b = new MasonSwap(game, log3.Add);
            swap2b.Analyze();
            swap2b.Install(swap2b.Build(vrm, new SwapOptions { Proportions = mode, MaxVertices = 5000 }));
            // Re-installing over our own install must keep the original backups.
            Assert.DoesNotContain(log3, l => l.StartsWith("Backing up"));
            var swap3 = new MasonSwap(game, _ => { });
            swap3.Analyze(); // analyses the backed-up originals, not the installed avatar
            swap3.Install(swap3.Build(vrm, new SwapOptions { Proportions = mode, MaxVertices = 6000 }));
            game.Restore(_ => { });
            foreach (var (f, bytes) in originals) Assert.Equal(bytes, File.ReadAllBytes(f));
        }
        finally { Directory.Delete(root, true); }
    }
}
