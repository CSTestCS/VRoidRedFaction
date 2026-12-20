using System.IO.Compression;
using VRoidMasonSwap.Core.IO;

namespace VRoidMasonSwap.Core.Formats;

/// <summary>
/// Red Faction Guerrilla packfile (.vpp_pc and .str2_pc), version 3.
/// Layout reference: RfgToolsPlusPlus/Documentation/Packfile.md and RFGM.Formats (rfg_vpp.ksy), MIT licensed.
///
/// The writer keeps everything it does not need to change byte-for-byte: the 2048 byte header block,
/// the entry table (only offsets/sizes are patched), the name block, the entry order and the alignment
/// rules of the original file. That is the safest way to produce files the game accepts.
/// </summary>
public sealed class Packfile
{
    public const uint Signature = 0x51890ACE;
    private const int HeaderSize = 2048;
    private const int EntrySize = 28;

    public sealed class Entry
    {
        public required string Name { get; init; }
        public required int Index { get; init; }
        internal uint NameOffset;
        internal uint NameHash;
        internal long OriginalOffset;
        internal uint OriginalCompressedSize;
        internal byte[]? OriginalCompressedBytes; // compressed-only archives: reused when the entry is unchanged
        private byte[]? _data;
        private Func<byte[]>? _loader;
        public bool Modified { get; private set; }

        internal void SetLoader(Func<byte[]> loader) => _loader = loader;

        public byte[] Data
        {
            get
            {
                if (_data == null)
                {
                    _data = _loader!();
                    _loader = null;
                }
                return _data;
            }
        }

        public void Replace(byte[] newData)
        {
            _data = newData;
            _loader = null;
            Modified = true;
        }

        public override string ToString() => Name;
    }

    public string Name { get; }
    public bool Compressed { get; private set; }
    public bool Condensed { get; private set; }
    public List<Entry> Entries { get; } = new();

    /// <summary>Offset of the data block inside this file (header + entries + names, each padded to 2048).</summary>
    public long DataBlockOffset { get; private set; }

    /// <summary>Header field: size of the compressed data block (0xFFFFFFFF when the archive is not compressed).</summary>
    public uint HeaderCompressedDataSize { get; private set; }

    /// <summary>Alignment between entries in the (uncompressed) data stream, detected from the original file.</summary>
    public int Alignment { get; private set; }

    /// <summary>What a compressed (not condensed) archive stores in each entry's data offset.</summary>
    private enum OffsetRule { UncompressedAligned, CompressedPosition }
    /// <summary>What a compressed (not condensed) archive stores in the header's data length.</summary>
    private enum LengthRule { UncompressedAligned, SumOfSizes, CompressedTotal, SumOfSizesPadded2048, FileDataLength }
    private OffsetRule _offsetRule = OffsetRule.UncompressedAligned;
    private bool _trailingPad;            // compressed archives: file padded to 2048 after the last entry
    private bool _compressedTotalPadded;  // ...and the header's compressed size includes that padding
    private LengthRule _lengthRule = LengthRule.UncompressedAligned;
    private byte[] _original = Array.Empty<byte>();

    /// <summary>How a compressed archive's offset and length fields were interpreted (for diagnostics).</summary>
    public string LayoutDescription => Compressed && !Condensed ? $"offsets={_offsetRule}, length={_lengthRule}, alignment={Alignment}, trailing pad={_trailingPad}/{_compressedTotalPadded}" : $"alignment={Alignment}";

    private byte[] _headerBlock = Array.Empty<byte>();
    private byte[] _entryBlock = Array.Empty<byte>();
    private byte[] _nameBlock = Array.Empty<byte>();
    private byte[] _zlibHeader = { 0x78, 0xDA };
    private int _compressionLevelHint = 9;

    private Packfile(string name) => Name = name;

    public Entry? Find(string name) => Entries.FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public static Packfile Read(string name, byte[] file)
    {
        var p = new Packfile(name);
        p.Parse(file);
        return p;
    }

    public static Packfile ReadFile(string path) => Read(Path.GetFileName(path), File.ReadAllBytes(path));

    private void Parse(byte[] b)
    {
        Bin.Require(b.Length >= HeaderSize, $"{Name}: file is too small to be a packfile");
        Bin.Require(Bin.U32(b, 0) == Signature, $"{Name}: not a packfile (bad signature)");
        Bin.Require(Bin.U32(b, 4) == 3, $"{Name}: unsupported packfile version {Bin.U32(b, 4)}");
        var flags = b[332];
        Compressed = (flags & 1) != 0;
        Condensed = (flags & 2) != 0;
        var numEntries = (int)Bin.U32(b, 340);
        var lenEntries = (int)Bin.U32(b, 348);
        var lenNames = (int)Bin.U32(b, 352);
        var lenData = Bin.U32(b, 356);
        HeaderCompressedDataSize = Bin.U32(b, 360);
        Bin.Require(lenEntries == numEntries * EntrySize, $"{Name}: unexpected entry table size");

        _original = b;
        _headerBlock = b[..HeaderSize];
        var entriesOffset = HeaderSize;
        var namesOffset = (int)Bin.Align(entriesOffset + lenEntries, 2048);
        DataBlockOffset = numEntries > 0 ? Bin.Align(namesOffset + lenNames, 2048) : namesOffset;
        _entryBlock = b[entriesOffset..(entriesOffset + lenEntries)];
        _nameBlock = b[namesOffset..(namesOffset + lenNames)];

        long prev = 0;
        for (var i = 0; i < numEntries; i++)
        {
            var eo = entriesOffset + i * EntrySize;
            var nameOffset = Bin.U32(b, eo);
            long offset = Bin.U32(b, eo + 8);
            if (!Compressed && offset < prev) offset += 1L << 32; // archives over 4GB wrap their offsets
            prev = offset;
            var e = new Entry
            {
                Name = Bin.CStr(b, namesOffset + (int)nameOffset),
                Index = i,
                NameOffset = nameOffset,
                NameHash = Bin.U32(b, eo + 12),
                OriginalOffset = offset,
                OriginalCompressedSize = Bin.U32(b, eo + 20),
            };
            Entries.Add(e);
        }

        var sizes = Enumerable.Range(0, numEntries).Select(i => (long)Bin.U32(b, entriesOffset + i * EntrySize + 16)).ToArray();
        Alignment = DetectAlignment(Entries.Select(e => e.OriginalOffset).ToArray(), sizes);

        if (numEntries == 0) return;

        if (Compressed && Condensed)
        {
            // One zlib stream for the whole data block, sync-flushed after every entry.
            var start = (int)DataBlockOffset;
            _zlibHeader = b[start..(start + 2)];
            _compressionLevelHint = ZlibLevelFromHeader(_zlibHeader[1]);
            var inflated = Inflate(b, start, b.Length - start, (int)lenData);
            for (var i = 0; i < numEntries; i++)
            {
                var off = (int)Entries[i].OriginalOffset;
                var len = (int)sizes[i];
                Entries[i].SetLoader(() => inflated.AsSpan(off, len).ToArray());
            }
        }
        else if (Compressed)
        {
            // Every entry is its own zlib stream, entries padded to the alignment in the file.
            long pos = DataBlockOffset;
            var positions = new long[numEntries];
            for (var i = 0; i < numEntries; i++)
            {
                var e = Entries[i];
                positions[i] = pos - DataBlockOffset;
                var compLen = (int)e.OriginalCompressedSize;
                var compBytes = b.AsSpan((int)pos, compLen).ToArray();
                if (i == 0 && compLen >= 2) _compressionLevelHint = ZlibLevelFromHeader(compBytes[1]);
                var len = (int)sizes[i];
                e.OriginalCompressedBytes = compBytes;
                e.SetLoader(() => Inflate(compBytes, 0, compBytes.Length, len));
                pos = Bin.Align(pos + compLen, 2048);
            }
            // Learn how this archive fills its offset and length fields, so a rewrite follows the same rules.
            if (Entries.Select((e, i) => e.OriginalOffset == positions[i]).All(x => x)) _offsetRule = OffsetRule.CompressedPosition;
            var lastEnd = positions[^1] + Entries[^1].OriginalCompressedSize;
            var candidates = new (LengthRule rule, long value)[]
            {
                (LengthRule.UncompressedAligned, UncompressedLayout(sizes, Alignment)),
                (LengthRule.SumOfSizes, sizes.Sum()),
                (LengthRule.CompressedTotal, lastEnd),
                (LengthRule.SumOfSizesPadded2048, UncompressedLayout(sizes, 2048)),
                (LengthRule.FileDataLength, b.Length - DataBlockOffset),
            };
            foreach (var (rule, value) in candidates)
                if ((uint)value == lenData) { _lengthRule = rule; break; }
            var unpaddedEnd = DataBlockOffset + lastEnd;
            _trailingPad = b.Length > unpaddedEnd && b.Length == Bin.Align(unpaddedEnd, 2048);
            _compressedTotalPadded = _trailingPad && HeaderCompressedDataSize == (uint)(b.Length - DataBlockOffset);
        }
        else
        {
            for (var i = 0; i < numEntries; i++)
            {
                var start = DataBlockOffset + Entries[i].OriginalOffset;
                var len = (int)sizes[i];
                Bin.Require(start + len <= b.Length, $"{Name}: entry {Entries[i].Name} points past the end of the file");
                var s = start;
                Entries[i].SetLoader(() => b.AsSpan((int)s, len).ToArray());
            }
        }
    }

    private static long UncompressedLayout(long[] sizes, int alignment)
    {
        long offset = 0;
        for (var i = 0; i < sizes.Length; i++)
        {
            var end = offset + sizes[i];
            offset = i < sizes.Length - 1 ? Bin.Align(end, alignment) : end;
        }
        return offset;
    }

    private static int DetectAlignment(long[] offsets, long[] sizes)
    {
        foreach (var candidate in new[] { 1, 2, 4, 8, 16, 32, 64, 128, 256, 512, 1024, 2048 })
        {
            var ok = true;
            for (var i = 1; i < offsets.Length && ok; i++)
                ok = offsets[i] == Bin.Align(offsets[i - 1] + sizes[i - 1], candidate);
            if (ok) return candidate;
        }
        return 2048;
    }

    private static int ZlibLevelFromHeader(byte flg) => ((flg >> 6) & 3) switch { 0 => 1, 1 => 3, 2 => 6, _ => 9 };

    private static byte[] Inflate(byte[] src, int offset, int count, int expectedLength)
    {
        using var input = new MemoryStream(src, offset, count, false);
        using var z = new ZLibStream(input, CompressionMode.Decompress);
        var result = new byte[expectedLength];
        var read = 0;
        while (read < expectedLength)
        {
            var n = z.Read(result, read, expectedLength - read);
            if (n == 0) break;
            read += n;
        }
        Bin.Require(read == expectedLength, $"Decompressed {read} bytes, expected {expectedLength}");
        return result;
    }

    private CompressionLevel Level => _compressionLevelHint <= 1 ? CompressionLevel.Fastest
        : _compressionLevelHint >= 9 ? CompressionLevel.SmallestSize : CompressionLevel.Optimal;

    public byte[] Write()
    {
        var numEntries = Entries.Count;
        var entries = (byte[])_entryBlock.Clone();
        var header = (byte[])_headerBlock.Clone();
        using var output = new MemoryStream();
        var namesOffset = Bin.Align(HeaderSize + _entryBlock.Length, 2048);
        var dataOffset = numEntries > 0 ? Bin.Align(namesOffset + _nameBlock.Length, 2048) : namesOffset;
        output.SetLength(dataOffset);
        output.Position = dataOffset;

        long uncompressedTotal = 0;
        uint compressedTotal = 0xFFFFFFFF;

        if (numEntries > 0 && Compressed && Condensed)
        {
            // Mirror the game's own layout: zlib header, then each entry (plus the padding that follows it)
            // deflated and sync-flushed. The per-entry compressed size covers exactly the bytes emitted for it.
            var block = new MemoryStream();
            block.Write(_zlibHeader);
            using (var deflate = new DeflateStream(block, Level, leaveOpen: true))
            {
                long offset = 0;
                for (var i = 0; i < numEntries; i++)
                {
                    var e = Entries[i];
                    // The game counts the 2-byte zlib header as part of the first entry's compressed size.
                    var before = i == 0 ? 0 : block.Length;
                    var data = e.Data;
                    deflate.Write(data);
                    var end = offset + data.Length;
                    var next = i < numEntries - 1 ? Bin.Align(end, Alignment) : end;
                    if (next > end) deflate.Write(new byte[next - end]);
                    deflate.Flush(); // Z_SYNC_FLUSH, exactly what the vanilla files contain
                    var produced = block.Length - before;
                    PatchEntry(entries, i, offset, data.Length, (uint)produced);
                    offset = next;
                }
                uncompressedTotal = offset;
                // Take the bytes before disposing the stream: the vanilla files have no final block/adler.
                var bytes = block.ToArray();
                output.Write(bytes);
                compressedTotal = (uint)bytes.Length;
            }
        }
        else if (numEntries > 0 && Compressed)
        {
            long offset = 0;
            long sizeSum = 0;
            var sizes = new long[numEntries];
            for (var i = 0; i < numEntries; i++)
            {
                var e = Entries[i];
                byte[] comp;
                if (!e.Modified && e.OriginalCompressedBytes != null) comp = e.OriginalCompressedBytes;
                else
                {
                    var ms = new MemoryStream();
                    using (var z = new ZLibStream(ms, Level, leaveOpen: true)) z.Write(e.Data);
                    comp = ms.ToArray();
                }
                var compPos = output.Position - dataOffset;
                output.Write(comp);
                var pad = Bin.Align(output.Position, 2048) - output.Position;
                if (i < numEntries - 1) output.Write(new byte[pad]);
                PatchEntry(entries, i, _offsetRule == OffsetRule.CompressedPosition ? compPos : offset, e.Data.Length, (uint)comp.Length);
                sizes[i] = e.Data.Length;
                sizeSum += e.Data.Length;
                var end = offset + e.Data.Length;
                offset = i < numEntries - 1 ? Bin.Align(end, Alignment) : end;
            }
            var compTotal = output.Position - dataOffset;
            var unpaddedTotal = compTotal;
            if (_trailingPad)
            {
                output.Write(new byte[Bin.Align(output.Position, 2048) - output.Position]);
                if (_compressedTotalPadded) compTotal = output.Position - dataOffset;
            }
            var fileDataLength = output.Position - dataOffset;
            uncompressedTotal = _lengthRule switch
            {
                LengthRule.SumOfSizes => sizeSum,
                LengthRule.CompressedTotal => unpaddedTotal,
                LengthRule.FileDataLength => fileDataLength,
                LengthRule.SumOfSizesPadded2048 => UncompressedLayout(sizes, 2048),
                _ => offset,
            };
            compressedTotal = (uint)compTotal;
        }
        else if (numEntries > 0)
        {
            long offset = 0;
            for (var i = 0; i < numEntries; i++)
            {
                var e = Entries[i];
                output.Position = dataOffset + offset;
                output.Write(e.Data);
                PatchEntry(entries, i, offset, e.Data.Length, 0xFFFFFFFF);
                var end = offset + e.Data.Length;
                offset = i < numEntries - 1 ? Bin.Align(end, Alignment) : end;
            }
            uncompressedTotal = offset;
            compressedTotal = HeaderCompressedDataSize; // 0xFFFFFFFF in every uncompressed vanilla archive
        }

        var total = output.Length;
        Bin.W32(header, 344, total > uint.MaxValue ? 0xFFFFFFFF : (uint)total);
        Bin.W32(header, 356, (uint)uncompressedTotal);
        Bin.W32(header, 360, compressedTotal);
        output.Position = 0;
        output.Write(header);
        output.Write(entries);
        output.Position = namesOffset;
        output.Write(_nameBlock);
        return output.ToArray();
    }

    /// <summary>
    /// Re-encode the archive exactly as read (no changes) and compare with the original file. Returns null when
    /// they are byte for byte identical, which proves the writer follows this archive's layout; otherwise a
    /// description of the first differences.
    /// </summary>
    public string? SelfCheck()
    {
        var fresh = Read(Name, _original);
        var bytes = fresh.Write();
        if (bytes.AsSpan().SequenceEqual(_original)) return null;
        if (Compressed && Condensed && CompactedStructureMatches(fresh, bytes) is var issue && issue == null) return null;
        var notes = new List<string> { $"{Name}: re-encoding the unmodified archive differs ({(Compressed ? Condensed ? "compacted" : "compressed" : "uncompressed")}, {fresh.LayoutDescription}, {_original.Length} -> {bytes.Length} bytes)" };
        foreach (var o in new[] { 336, 340, 344, 348, 352, 356, 360 })
            if (bytes.Length >= 2048 && Bin.U32(_original, o) != Bin.U32(bytes, o)) notes.Add($"header@{o}: {Bin.U32(_original, o)} vs {Bin.U32(bytes, o)}");
        var shown = 0;
        for (var i = 0; i < Entries.Count && shown < 8; i++)
            for (var f = 0; f < EntrySize; f += 4)
            {
                var a = Bin.U32(_original, HeaderSize + i * EntrySize + f);
                var c = Bin.U32(bytes, HeaderSize + i * EntrySize + f);
                if (a != c) { notes.Add($"entry {i} ({Entries[i].Name}) field@{f}: {a} vs {c}"); shown++; }
            }
        if (shown == 0)
        {
            var len = Math.Min(bytes.Length, _original.Length);
            var at = 0;
            while (at < len && bytes[at] == _original[at]) at++;
            notes.Add($"first differing byte at {at}");
        }
        for (var i = 0; i < Math.Min(3, Entries.Count); i++)
            notes.Add($"entry {i}: offset {Bin.U32(_original, HeaderSize + i * EntrySize + 8)}, size {Bin.U32(_original, HeaderSize + i * EntrySize + 16)}, compressed {Bin.U32(_original, HeaderSize + i * EntrySize + 20)}");
        return string.Join("; ", notes);
    }

    /// <summary>
    /// Compacted archives are one zlib stream; different zlib builds compress the same data to slightly different
    /// sizes, so a byte-exact match is not always possible. Instead require identical header and entry fields
    /// apart from the compressed sizes, consistent compressed sizes, and identical contents.
    /// </summary>
    private string? CompactedStructureMatches(Packfile fresh, byte[] bytes)
    {
        if (bytes.Length < HeaderSize || bytes.Length > _original.Length + _original.Length / 4 + 65536) return "size out of range";
        for (var o = 0; o < HeaderSize; o += 4)
            if (o != 344 && o != 360 && Bin.U32(_original, o) != Bin.U32(bytes, o)) return $"header@{o}";
        var dataLength = bytes.Length - fresh.DataBlockOffset;
        if (Bin.U32(bytes, 344) != (uint)bytes.Length) return "file size field";
        if (Bin.U32(bytes, 360) != (uint)dataLength) return "compressed size field";
        if (Bin.U32(_original, 360) != (uint)(_original.Length - DataBlockOffset)) return "original compressed size field has another meaning";
        long sum = 0, origSum = 0;
        for (var i = 0; i < Entries.Count; i++)
        {
            for (var f = 0; f < EntrySize; f += 4)
                if (f != 20 && Bin.U32(_original, HeaderSize + i * EntrySize + f) != Bin.U32(bytes, HeaderSize + i * EntrySize + f)) return $"entry {i} field@{f}";
            sum += Bin.U32(bytes, HeaderSize + i * EntrySize + 20);
            origSum += Bin.U32(_original, HeaderSize + i * EntrySize + 20);
        }
        if (origSum != Bin.U32(_original, 360) || sum != dataLength) return "per-entry compressed sizes";
        var namesStart = (int)Bin.Align(HeaderSize + Entries.Count * EntrySize, 2048);
        if (!_original.AsSpan(namesStart, (int)DataBlockOffset - namesStart).SequenceEqual(bytes.AsSpan(namesStart, (int)DataBlockOffset - namesStart))) return "name block";
        if (!_original.AsSpan((int)DataBlockOffset, 2).SequenceEqual(bytes.AsSpan((int)DataBlockOffset, 2))) return "zlib header";
        if (!_original.AsSpan(_original.Length - 4).SequenceEqual(bytes.AsSpan(bytes.Length - 4))) return "stream ending";
        var reread = Read(Name, bytes);
        for (var i = 0; i < Entries.Count; i++)
            if (!reread.Entries[i].Data.AsSpan().SequenceEqual(fresh.Entries[i].Data)) return $"contents of {Entries[i].Name}";
        return null;
    }

    private static void PatchEntry(byte[] entries, int i, long offset, int size, uint compressedSize)
    {
        var eo = i * EntrySize;
        Bin.W32(entries, eo + 8, (uint)(offset & 0xFFFFFFFF));
        Bin.W32(entries, eo + 16, (uint)size);
        Bin.W32(entries, eo + 20, compressedSize);
    }
}
