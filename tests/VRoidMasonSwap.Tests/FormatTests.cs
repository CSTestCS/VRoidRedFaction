using System.Text;
using VRoidMasonSwap.Core.Formats;
using Xunit.Abstractions;

namespace VRoidMasonSwap.Tests;

/// <summary>
/// Tests against genuine game files. Game data is not stored in this repository: point the
/// RFG_SAMPLES environment variable at a folder with the sample files (the RFGM.Formats test
/// suite ships them). Tests are skipped when the files are missing.
/// </summary>
public class FormatTests(ITestOutputHelper output)
{
    internal static string? Sample(string name)
    {
        var dir = Environment.GetEnvironmentVariable("RFG_SAMPLES");
        if (string.IsNullOrEmpty(dir)) return null;
        var p = Path.Combine(dir, name);
        return File.Exists(p) ? p : null;
    }

    [Theory]
    [InlineData("cloth_sim.vpp_pc")]
    [InlineData("dlcp01_activities.vpp_pc")]
    public void NormalPackfileRoundTripsByteForByte(string file)
    {
        var path = Sample(file);
        if (path == null) return;
        var original = File.ReadAllBytes(path);
        var vpp = Packfile.Read(file, original);
        Assert.False(vpp.Compressed);
        Assert.Equal(2048, vpp.Alignment);
        foreach (var e in vpp.Entries) _ = e.Data;
        var rewritten = vpp.Write();
        Assert.Equal(original, rewritten);
    }

    [Theory]
    [InlineData("table.vpp_pc", 64)]
    [InlineData("xray_effect.str2_pc", 1)]
    public void CompactedPackfileRoundTripsContent(string file, int alignment)
    {
        var path = Sample(file);
        if (path == null) return;
        var original = Packfile.ReadFile(path);
        Assert.True(original.Compressed && original.Condensed);
        Assert.Equal(alignment, original.Alignment);
        var data = original.Entries.Select(e => e.Data).ToList();

        var bytes = original.Write();
        var again = Packfile.Read(file, bytes);
        Assert.Equal(original.Entries.Count, again.Entries.Count);
        for (var i = 0; i < data.Count; i++)
        {
            Assert.Equal(original.Entries[i].Name, again.Entries[i].Name);
            Assert.Equal(data[i], again.Entries[i].Data);
        }
        Assert.Equal(original.DataBlockOffset, again.DataBlockOffset);
        // header compressed size equals the data block length, like the vanilla files
        Assert.Equal(bytes.Length - again.DataBlockOffset, again.HeaderCompressedDataSize);
        // vanilla layout: the stream ends with a sync flush marker, no final block
        Assert.Equal(new byte[] { 0, 0, 0xFF, 0xFF }, bytes[^4..]);
        // Per-entry compressed sizes add up to the header's total (the first entry includes the zlib header),
        // and an unmodified archive comes out byte for byte identical to the game's file.
        Assert.Equal(again.HeaderCompressedDataSize, (uint)Enumerable.Range(0, again.Entries.Count).Sum(i => (long)BitConverter.ToUInt32(bytes, 2048 + i * 28 + 20)));
        Assert.Equal(File.ReadAllBytes(path), bytes);
        output.WriteLine($"{file}: original {new FileInfo(path).Length} bytes, rewritten {bytes.Length} bytes");
    }

    [Theory]
    [InlineData(false, 0, false)]
    [InlineData(true, 0, false)]
    [InlineData(true, 1, false)]
    [InlineData(false, 1, true)]
    [InlineData(true, 2, true)]
    [InlineData(false, 2, false)]
    public void CompressedArchiveFollowsItsOwnConventions(bool compressedOffsets, int lengthRule, bool trailingPad)
    {
        var rnd = new Random(1);
        var entries = Enumerable.Range(0, 6).Select(i =>
        {
            var d = new byte[1000 + i * 3000];
            for (var k = 0; k < d.Length; k++) d[k] = (byte)(k % 7 == 0 ? rnd.Next(256) : i);
            return new SyntheticGame.PackEntry($"file{i}.xtbl", d);
        }).ToList();
        var bytes = CompressedArchive.Build(entries, compressedOffsets, lengthRule, trailingPad);
        var vpp = Packfile.Read("misc.vpp_pc", bytes);
        Assert.True(vpp.Compressed && !vpp.Condensed);
        Assert.Null(vpp.SelfCheck());

        // Change two entries (one grows past a 2048 boundary) and rewrite.
        vpp.Entries[1].Replace(new byte[20000]);
        vpp.Entries[4].Replace("<root/>"u8.ToArray());
        var rewritten = vpp.Write();
        var again = Packfile.Read("misc.vpp_pc", rewritten);
        Assert.Equal(new byte[20000], again.Entries[1].Data);
        Assert.Equal(entries[5].Data, again.Entries[5].Data);
        Assert.Null(again.SelfCheck());
        // Same conventions as the original, rebuilt from scratch with the new contents.
        var expected = CompressedArchive.Build(again.Entries.Select(e => new SyntheticGame.PackEntry(e.Name, e.Data)).ToList(), compressedOffsets, lengthRule, trailingPad);
        for (var i = 0; i < entries.Count; i++)
            if (i != 1 && i != 4) Assert.Equal(BitConverter.ToUInt32(expected, 2048 + i * 28 + 8), BitConverter.ToUInt32(rewritten, 2048 + i * 28 + 8));
        Assert.Equal(BitConverter.ToUInt32(expected, 356), BitConverter.ToUInt32(rewritten, 356));
        Assert.Equal(rewritten.Length % 2048 == 0, trailingPad || rewritten.Length % 2048 == 0);
    }

    [Fact]
    public void CompactedArchiveFromAnotherZlibPassesTheSelfCheck()
    {
        // The game's zlib and the one on the user's PC compress the same data to slightly different sizes.
        var rnd = new Random(3);
        var entries = Enumerable.Range(0, 5).Select(i =>
        {
            var d = new byte[30000 + i * 7000];
            for (var k = 0; k < d.Length; k++) d[k] = (byte)(k % 5 == 0 ? rnd.Next(256) : (k / 100) % 256);
            return new SyntheticGame.PackEntry($"f{i}.gpeg_pc", d);
        }).ToList();
        var original = SyntheticGame.Pack("x.str2_pc", entries, compacted: true, alignment: 1, level: System.IO.Compression.CompressionLevel.Fastest);
        var vpp = Packfile.Read("x.str2_pc", original);
        Assert.NotEqual(original, vpp.Write()); // really a different compressor output
        Assert.Null(vpp.SelfCheck());

        // A real structural difference is still caught: break one entry's offset field.
        var broken = (byte[])original.Clone();
        broken[2048 + 2 * 28 + 8] ^= 1;
        var bad = Packfile.Read("x.str2_pc", broken);
        Assert.NotNull(bad.SelfCheck());
    }

    [Fact]
    public void ReplacedEntryChangesSizeAndAsmFollows()
    {
        var path = Sample("dlcp01_activities.vpp_pc");
        if (path == null) return;
        var vpp = Packfile.ReadFile(path);
        var asmEntry = vpp.Entries.Single(e => e.Name.EndsWith(".asm_pc"));
        var asm = AsmFile.Read(asmEntry.Name, asmEntry.Data);
        Assert.Equal(8, asm.Containers.Count);

        // The game's own asm agrees with every str2 in the archive.
        foreach (var c in asm.Containers)
        {
            var str2 = Packfile.Read(c.Name + ".str2_pc", vpp.Find(c.Name + ".str2_pc")!.Data);
            Assert.Empty(AsmFile.Verify(c, str2));
        }

        // Grow a file inside one str2, then update the asm and check it agrees again.
        var container = asm.Containers[0];
        var strEntry = vpp.Find(container.Name + ".str2_pc")!;
        var str = Packfile.Read(strEntry.Name, strEntry.Data);
        var inner = str.Entries[0];
        var bigger = inner.Data.Concat(Enumerable.Range(0, 5000).Select(i => (byte)(i * 7))).ToArray();
        inner.Replace(bigger);
        var newStrBytes = str.Write();
        asm.UpdateContainer(container, str, newStrBytes);
        var reparsedStr = Packfile.Read(strEntry.Name, newStrBytes);
        Assert.Empty(AsmFile.Verify(container, reparsedStr));
        Assert.Equal(bigger, reparsedStr.Entries[0].Data);

        // asm bytes re-read the same way
        var asm2 = AsmFile.Read(asmEntry.Name, asm.ToBytes());
        Assert.Empty(AsmFile.Verify(asm2.Containers[0], reparsedStr));

        // Rewrite the outer archive with both replacements and read it back.
        strEntry.Replace(newStrBytes);
        asmEntry.Replace(asm.ToBytes());
        var outer = Packfile.Read("x.vpp_pc", vpp.Write());
        Assert.Equal(newStrBytes, outer.Find(strEntry.Name)!.Data);
        Assert.Equal(asm.ToBytes(), outer.Find(asmEntry.Name)!.Data);
    }

    [Fact]
    public void PegTableMatchesGpuFile()
    {
        var cpu = Sample("xray_effect.cpeg_pc");
        var gpu = Sample("xray_effect.gpeg_pc");
        if (cpu == null || gpu == null) return;
        var peg = PegFile.Read(File.ReadAllBytes(cpu));
        var gpuLength = new FileInfo(gpu).Length;
        Assert.NotEmpty(peg.Textures);
        foreach (var t in peg.Textures)
        {
            output.WriteLine(t.ToString() + $" offset={t.DataOffset} frame={t.FrameSize} srgb={t.IsSrgb}");
            Assert.True(t.DataOffset + t.FrameSize <= gpuLength);
            if (PegFile.CanEncode(t.Format))
                Assert.True(PegFile.FrameMatchesChain(t));
        }
    }

    [Fact]
    public void CharacterTablePatchRemovesHeadAndHidesCoat()
    {
        var path = Sample("table.vpp_pc");
        if (path == null) return;
        var vpp = Packfile.ReadFile(path);
        var table = vpp.Find("character.xtbl")!;
        var xml = Encoding.Latin1.GetString(table.Data);
        var (mesh, rig, heads) = XtblPatcher.PlayerFiles(xml);
        Assert.Equal("Mason.cmeshx", mesh);
        Assert.Equal("Mason.rigx", rig);
        Assert.Contains("base_hires_head", heads);

        var result = XtblPatcher.PatchCharacterTable(xml, mesh!);
        foreach (var c in result.Changes) output.WriteLine(c);
        var after = XtblPatcher.PlayerFiles(result.Text);
        Assert.Empty(after.heads);
        Assert.Contains(result.Changes, c => c.Contains("rfg_PC") && c.Contains("Mason_Coat"));
        Assert.Contains(result.Changes, c => c.Contains("mp_guerilla_engineer_mason"));
        // nothing outside Mason's entries changed: same text once Mason entries are removed
        Assert.True(xml.Length > result.Text.Length);
        Assert.Contains("\r\n", result.Text);
        var otherBefore = System.Text.RegularExpressions.Regex.Replace(xml, "<Character>((?!</Character>).)*Mason\\.cmeshx.*?</Character>", "", System.Text.RegularExpressions.RegexOptions.Singleline);
        var otherAfter = System.Text.RegularExpressions.Regex.Replace(result.Text, "<Character>((?!</Character>).)*Mason\\.cmeshx.*?</Character>", "", System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert.Equal(otherBefore, otherAfter);
    }
}
