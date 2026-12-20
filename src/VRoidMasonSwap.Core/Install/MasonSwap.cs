using System.Numerics;
using System.Text;
using VRoidMasonSwap.Core.Formats;
using VRoidMasonSwap.Core.Mesh;
using VRoidMasonSwap.Core.Retarget;
using VRoidMasonSwap.Core.Vrm;

namespace VRoidMasonSwap.Core.Install;

public sealed class SwapOptions
{
    public ProportionMode Proportions { get; set; } = ProportionMode.KeepAvatarProportions;
    /// <summary>1.0 = exactly Mason's height.</summary>
    public float HeightScale { get; set; } = 1.0f;
    public int MaxVertices { get; set; } = 9000;
}

public sealed class BuildResult
{
    public required Dictionary<string, byte[]> Files { get; init; }
    public required List<string> Report { get; init; }
    public required PreviewData Preview { get; init; }
    public required string AvatarName { get; init; }
}

/// <summary>
/// Finds Mason in the game's archives, checks that every file involved is understood, and builds the
/// replacement archives for a VRM avatar.
/// </summary>
public sealed class MasonSwap
{
    private readonly GameFolder _game;
    private readonly Action<string> _log;

    private sealed record Location(string ArchivePath, string? Str2Name, string EntryName);

    private string _meshBase = "mason";
    private string _rigBase = "mason";
    private string _bodyMeshXtblName = "Mason.cmeshx";
    private readonly List<string> _headBases = new();
    private readonly List<Location> _meshLocations = new();
    private readonly List<Location> _rigLocations = new();
    private readonly List<string> _tableArchives = new();
    private Location? _headLocation;

    // analysis of the first copy
    private RigFile? _rig;
    private CharacterMesh? _mesh;
    private Vector3[]? _headVertices;
    private readonly Dictionary<string, Packfile> _archiveCache = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Findings { get; } = new();

    /// <summary>Archives this tool cannot rewrite byte-exactly; they are never written.</summary>
    private readonly HashSet<string> _unwritable = new(StringComparer.OrdinalIgnoreCase);

    public MasonSwap(GameFolder game, Action<string> log)
    {
        _game = game;
        _log = log;
    }

    // ------------------------------------------------------------------ locate

    /// <summary>Find Mason's files and verify they can be handled. Call once before <see cref="Build"/>.</summary>
    public void Analyze()
    {
        _log("Reading character table...");
        ReadCharacterTable();
        _log($"Mason uses mesh \"{_meshBase}\", skeleton \"{_rigBase}\".");
        FindFiles();

        var first = _meshLocations[0];
        var (cpu, gpu) = ReadMeshPair(first);
        _mesh = CharacterMesh.Read(first.EntryName, cpu, gpu);
        Findings.Add($"Mason's mesh: {_mesh.NumVertices:N0} vertices, {_mesh.Submeshes.Count} submesh(es), {_mesh.RenderBlocks.Count} render block(s), " +
                     $"{_mesh.Materials.Count} material(s), {(_mesh.IsStrip ? "triangle strips" : "triangle list")}, {_mesh.IndexSize * 8}-bit indices.");
        var problem = _mesh.RoundTripCheck();
        if (problem != null) throw new InvalidOperationException($"Self-check failed on Mason's mesh ({problem}). Nothing was changed.");
        Findings.Add("Self-check passed: Mason's mesh re-encodes identically.");

        var rigLoc = _rigLocations[0];
        _rig = RigFile.Read(rigLoc.EntryName, ReadEntry(rigLoc));
        Findings.Add($"Mason's skeleton: {_rig.Bones.Count} bones, {_rig.Tags.Count} attachment points.");
        var err = _rig.BindPoseConsistencyError();
        Findings.Add($"Skeleton bind pose consistency: {err:0.######}.");

        if (_headLocation != null)
        {
            try
            {
                var (hc, hg) = ReadMeshPair(_headLocation);
                var head = CharacterMesh.Read(_headLocation.EntryName, hc, hg);
                _headVertices = head.Vertices.Select(v => v.Position).ToArray();
            }
            catch (Exception e) { Findings.Add($"(Head mesh not used for height: {e.Message})"); }
        }

        // The asm entries must agree with the vanilla containers, otherwise we do not understand them well enough.
        foreach (var loc in _meshLocations.Concat(_rigLocations).Where(l => l.Str2Name != null).DistinctBy(l => (l.ArchivePath, l.Str2Name)))
        {
            var str2 = LoadStr2(loc);
            var asms = FindAsmContainers(loc).ToList();
            if (asms.Count == 0) Findings.Add($"Note: no streaming table entry found for {loc.Str2Name}.");
            foreach (var (_, asm, container) in asms)
            {
                var issues = AsmFile.Verify(container, str2);
                if (issues.Count > 0)
                    throw new InvalidOperationException($"The streaming table {asm.Name} does not match {loc.Str2Name}: {string.Join("; ", issues)}. Nothing was changed.");
            }
        }
        // Every compressed archive (and str2 container) we may rewrite must re-encode to exactly the game's bytes.
        // Uncompressed archives are plain copies and are covered by the format tests.
        foreach (var archive in _meshLocations.Concat(_rigLocations).Select(l => l.ArchivePath).Concat(_tableArchives).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!ListArchive(archive).Compressed) continue;
            var archiveProblem = LoadArchive(archive).SelfCheck();
            if (archiveProblem == null) { Findings.Add($"Self-check passed: {Path.GetFileName(archive)} re-encodes identically ({LoadArchive(archive).LayoutDescription})."); continue; }
            _unwritable.Add(archive);
            Findings.Add("Self-check FAILED, this archive will not be changed: " + archiveProblem);
        }
        foreach (var loc in _meshLocations.Concat(_rigLocations).Where(l => l.Str2Name != null).DistinctBy(l => (l.ArchivePath, l.Str2Name)))
        {
            var str2Problem = LoadStr2(loc).SelfCheck();
            if (str2Problem != null) throw new InvalidOperationException("Self-check failed: " + str2Problem + ". Nothing was changed.");
        }
        if (_meshLocations.Any(l => _unwritable.Contains(l.ArchivePath)))
            throw new InvalidOperationException("The archive holding Mason's mesh cannot be rewritten safely (see the self-check above). Nothing was changed.");
        if (_tableArchives.All(_unwritable.Contains))
            throw new InvalidOperationException("No archive holding character.xtbl can be rewritten safely (see the self-check above). Nothing was changed.");
        foreach (var f in Findings) _log(f);
    }

    public IReadOnlyList<string> RigBoneNames => _rig?.Bones.Select(b => b.Name).ToList() ?? new List<string>();

    private void ReadCharacterTable()
    {
        foreach (var archive in _game.Archives())
        {
            var listing = ListArchive(archive);
            if (listing.Items.Any(i => i.Name.Equals("character.xtbl", StringComparison.OrdinalIgnoreCase)))
                _tableArchives.Add(archive);
        }
        if (_tableArchives.Count == 0) throw new InvalidOperationException("character.xtbl was not found in the game's archives.");
        var preferred = _tableArchives.OrderBy(a => Path.GetFileName(a).Equals("table.vpp_pc", StringComparison.OrdinalIgnoreCase) ? 0 : 1).First();
        var xml = Encoding.Latin1.GetString(LoadArchive(preferred).Find("character.xtbl")!.Data);
        var (mesh, rig, heads) = XtblPatcher.PlayerFiles(xml);
        if (!string.IsNullOrWhiteSpace(mesh)) { _bodyMeshXtblName = mesh; _meshBase = Path.GetFileNameWithoutExtension(mesh); }
        if (!string.IsNullOrWhiteSpace(rig)) _rigBase = Path.GetFileNameWithoutExtension(rig);
        _headBases.AddRange(heads.Where(h => !string.IsNullOrWhiteSpace(h)));
    }

    private void FindFiles()
    {
        var meshName = _meshBase + ".ccmesh_pc";
        var rigName = _rigBase + ".rig_pc";
        var headNames = _headBases.Select(h => h + ".ccmesh_pc").ToList();
        var archives = _game.Archives().OrderBy(a => Path.GetFileName(a).Contains("human", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToList();

        void Visit(string archive, bool deep)
        {
            var path = _game.OriginalPath(archive);
            PackfileIndex.Listing listing;
            try { listing = ListArchive(archive); } catch { return; }
            foreach (var item in listing.Items)
            {
                if (item.Name.Equals(meshName, StringComparison.OrdinalIgnoreCase)) _meshLocations.Add(new Location(archive, null, item.Name));
                if (item.Name.Equals(rigName, StringComparison.OrdinalIgnoreCase)) _rigLocations.Add(new Location(archive, null, item.Name));
                if (!item.Name.EndsWith(".str2_pc", StringComparison.OrdinalIgnoreCase)) continue;
                List<string> inner;
                if (!listing.Compressed)
                {
                    using var fs = File.OpenRead(path);
                    try { inner = PackfileIndex.Read(fs, listing.DataBlockOffset + item.Offset).Items.Select(i => i.Name).ToList(); }
                    catch { continue; }
                }
                else if (deep)
                {
                    try { inner = Packfile.Read(item.Name, LoadArchive(archive).Find(item.Name)!.Data).Entries.Select(e => e.Name).ToList(); }
                    catch { continue; }
                }
                else continue;
                foreach (var n in inner)
                {
                    if (n.Equals(meshName, StringComparison.OrdinalIgnoreCase)) _meshLocations.Add(new Location(archive, item.Name, n));
                    if (n.Equals(rigName, StringComparison.OrdinalIgnoreCase)) _rigLocations.Add(new Location(archive, item.Name, n));
                    if (_headLocation == null && headNames.Contains(n, StringComparer.OrdinalIgnoreCase)) _headLocation = new Location(archive, item.Name, n);
                }
            }
        }

        _log("Searching the game archives for Mason...");
        foreach (var a in archives) Visit(a, deep: false);
        if (_meshLocations.Count == 0 || _rigLocations.Count == 0)
        {
            _log("Searching compressed archives too (this can take a minute)...");
            foreach (var a in archives.Where(a => ListArchive(a).Compressed && new FileInfo(a).Length < 1_500_000_000)) Visit(a, deep: true);
        }
        if (_meshLocations.Count == 0) throw new InvalidOperationException($"Mason's mesh ({meshName}) was not found in the game's archives.");
        if (_rigLocations.Count == 0) throw new InvalidOperationException($"Mason's skeleton ({rigName}) was not found in the game's archives.");
        foreach (var l in _meshLocations) Findings.Add($"Found {l.EntryName} in {Path.GetFileName(l.ArchivePath)}{(l.Str2Name != null ? " / " + l.Str2Name : "")}");
        foreach (var l in _rigLocations) Findings.Add($"Found {l.EntryName} in {Path.GetFileName(l.ArchivePath)}{(l.Str2Name != null ? " / " + l.Str2Name : "")}");
    }

    private readonly Dictionary<string, PackfileIndex.Listing> _listings = new(StringComparer.OrdinalIgnoreCase);

    private PackfileIndex.Listing ListArchive(string archive)
    {
        if (_listings.TryGetValue(archive, out var l)) return l;
        using var fs = File.OpenRead(_game.OriginalPath(archive));
        l = PackfileIndex.Read(fs, 0);
        _listings[archive] = l;
        return l;
    }

    /// <summary>Loads the original (unmodified) archive; every build starts again from the originals.</summary>
    private Packfile LoadArchive(string archive)
    {
        if (_archiveCache.TryGetValue(archive, out var p)) return p;
        p = Packfile.Read(Path.GetFileName(archive), File.ReadAllBytes(_game.OriginalPath(archive)));
        _archiveCache[archive] = p;
        return p;
    }

    private Packfile LoadStr2(Location loc) => Packfile.Read(loc.Str2Name!, LoadArchive(loc.ArchivePath).Find(loc.Str2Name!)!.Data);

    private byte[] ReadEntry(Location loc) =>
        loc.Str2Name == null ? LoadArchive(loc.ArchivePath).Find(loc.EntryName)!.Data : LoadStr2(loc).Find(loc.EntryName)!.Data;

    private (byte[] cpu, byte[] gpu) ReadMeshPair(Location loc)
    {
        var gpuName = PairedFiles.GpuNameFor(loc.EntryName)!;
        if (loc.Str2Name == null)
        {
            var a = LoadArchive(loc.ArchivePath);
            return (a.Find(loc.EntryName)!.Data, a.Find(gpuName)?.Data ?? throw new InvalidOperationException($"{gpuName} missing"));
        }
        var s = LoadStr2(loc);
        return (s.Find(loc.EntryName)!.Data, s.Find(gpuName)?.Data ?? throw new InvalidOperationException($"{gpuName} missing"));
    }

    /// <summary>asm_pc containers describing a str2: same archive first, then other uncompressed archives.</summary>
    private IEnumerable<(string archive, AsmFile asm, AsmFile.Container container)> FindAsmContainers(Location loc)
    {
        var candidates = new List<string> { loc.ArchivePath };
        candidates.AddRange(_game.Archives().Where(a => !a.Equals(loc.ArchivePath, StringComparison.OrdinalIgnoreCase) && !ListArchive(a).Compressed));
        foreach (var archive in candidates)
        {
            var listing = ListArchive(archive);
            foreach (var item in listing.Items.Where(i => i.Name.EndsWith(".asm_pc", StringComparison.OrdinalIgnoreCase)))
            {
                AsmFile asm;
                try { asm = AsmFile.Read(item.Name, LoadArchive(archive).Find(item.Name)!.Data); } catch { continue; }
                var c = asm.FindContainer(loc.Str2Name!);
                if (c != null) yield return (archive, asm, c);
            }
        }
    }

    // ------------------------------------------------------------------ build

    public BuildResult Build(VrmModel vrm, SwapOptions options)
    {
        if (_rig == null || _mesh == null) throw new InvalidOperationException("Call Analyze() first.");
        var report = new List<string>();
        void Log(string s) { report.Add(s); _log(s); }
        _archiveCache.Clear(); // start from pristine originals

        var map = BoneMap.Build(_rig, vrm.Humanoid.Keys.ToList());
        foreach (var s in map.Report) Log(s);

        var mode = options.Proportions;
        if (mode == ProportionMode.KeepAvatarProportions && _rigLocations.Any(l => _unwritable.Contains(l.ArchivePath)))
        {
            Log("Mason's skeleton is in an archive that cannot be rewritten safely; using \"fit to Mason's skeleton\" instead.");
            mode = ProportionMode.MatchMasonSkeleton;
        }
        var height = _mesh.Vertices.Max(v => v.Position.Length());
        if (mode == ProportionMode.KeepAvatarProportions && _rig.BindPoseConsistencyError() > MathF.Max(1e-3f, height * 1e-3f))
        {
            Log("Mason's skeleton stores more than plain bone offsets; using \"fit to Mason's skeleton\" for safety.");
            mode = ProportionMode.MatchMasonSkeleton;
        }

        var reference = Retargeter.DescribeMason(_rig, map, _mesh, _headVertices);
        Log($"Mason stands {reference.Height:0.###} units tall.");
        var retargeted = Retargeter.Run(vrm, _rig, map, reference, mode, options.HeightScale);
        foreach (var s in retargeted.Report) Log(s);

        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var dirtyArchives = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newStr2 = new Dictionary<(string archive, string str2), Packfile>();
        var touchedStr2 = new HashSet<(string, string)>();
        var str2Locations = new Dictionary<(string, string), Location>();
        Packfile Str2For(Location loc)
        {
            var key = (loc.ArchivePath.ToLowerInvariant(), loc.Str2Name!.ToLowerInvariant());
            if (!newStr2.TryGetValue(key, out var s)) { s = LoadStr2(loc); newStr2[key] = s; str2Locations[key] = loc; }
            return s;
        }

        // ---- meshes and textures, for every copy of Mason ----
        PreviewData? preview = null;
        foreach (var loc in _meshLocations)
        {
            var (cpu, gpu) = ReadMeshPair(loc);
            var mesh = CharacterMesh.Read(loc.EntryName, cpu, gpu);
            var space = BoneSpace.Detect(mesh, _rig);
            if (preview == null) Log(space.UsesPalette ? "Vertex bone indices use the mesh's bone list." : "Vertex bone indices refer to skeleton bones directly.");

            Packfile container = loc.Str2Name != null ? Str2For(loc) : LoadArchive(loc.ArchivePath);
            var textures = CollectTextures(container, (loc.ArchivePath, loc.Str2Name));
            var wanted = mesh.Materials.SelectMany(m => m.Textures.Select(t => t.name)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (wanted.Any(n => !textures.ContainsKey(n)))
            {
                // Some of Mason's textures live in another container of the same archive.
                foreach (var other in LoadArchive(loc.ArchivePath).Entries.Where(e => e.Name.EndsWith(".str2_pc", StringComparison.OrdinalIgnoreCase) && !e.Name.Equals(loc.Str2Name, StringComparison.OrdinalIgnoreCase)))
                {
                    if (!wanted.Any(n => !textures.ContainsKey(n))) break;
                    var otherLoc = new Location(loc.ArchivePath, other.Name, "");
                    Packfile str;
                    try { str = Str2For(otherLoc); } catch { continue; }
                    if (!str.Entries.Any(e => e.Name.EndsWith("peg_pc", StringComparison.OrdinalIgnoreCase) || e.Name.EndsWith("vbm_pc", StringComparison.OrdinalIgnoreCase))) continue;
                    foreach (var (k, v) in CollectTextures(str, (loc.ArchivePath, other.Name)))
                        if (wanted.Contains(v.Name, StringComparer.OrdinalIgnoreCase) || wanted.Contains(k, StringComparer.OrdinalIgnoreCase)) textures.TryAdd(k, v);
                }
            }
            if (wanted.Any(n => !textures.ContainsKey(n)))
            {
                // Still missing: texture packages elsewhere in the game whose names mention Mason or the texture.
                var bases = wanted.Where(n => !textures.ContainsKey(n)).Select(n => Path.GetFileNameWithoutExtension(n).ToLowerInvariant()).ToList();
                bool Relevant(string pegName)
                {
                    var b = Path.GetFileNameWithoutExtension(pegName).ToLowerInvariant();
                    return b.Contains("mason") || bases.Any(x => x.StartsWith(b) || b.StartsWith(x));
                }
                bool IsPeg(string n) => n.EndsWith(".cpeg_pc", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".cvbm_pc", StringComparison.OrdinalIgnoreCase);
                foreach (var archive in _game.Archives())
                {
                    if (!wanted.Any(n => !textures.ContainsKey(n))) break;
                    PackfileIndex.Listing listing;
                    try { listing = ListArchive(archive); } catch { continue; }
                    if (listing.Items.Any(i => IsPeg(i.Name) && Relevant(i.Name)))
                        foreach (var (k, v) in CollectTextures(LoadArchive(archive), (archive, null)))
                            if (wanted.Contains(k, StringComparer.OrdinalIgnoreCase) || wanted.Contains(v.Name, StringComparer.OrdinalIgnoreCase)) textures.TryAdd(k, v);
                    if (listing.Compressed) continue; // str2 listings of compressed archives would need a full decompress
                    foreach (var item in listing.Items.Where(i => i.Name.EndsWith(".str2_pc", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (archive.Equals(loc.ArchivePath, StringComparison.OrdinalIgnoreCase)) continue; // done above
                        List<string> inner;
                        try
                        {
                            using var fs = File.OpenRead(_game.OriginalPath(archive));
                            inner = PackfileIndex.Read(fs, listing.DataBlockOffset + item.Offset).Items.Select(i => i.Name).ToList();
                        }
                        catch { continue; }
                        if (!inner.Any(n => IsPeg(n) && Relevant(n))) continue;
                        Packfile str;
                        try { str = Str2For(new Location(archive, item.Name, "")); } catch { continue; }
                        foreach (var (k, v) in CollectTextures(str, (archive, item.Name)))
                            if (wanted.Contains(k, StringComparer.OrdinalIgnoreCase) || wanted.Contains(v.Name, StringComparer.OrdinalIgnoreCase)) textures.TryAdd(k, v);
                    }
                }
            }
            if (preview == null)
                Log("Mason's textures: " + string.Join(", ", wanted.Select(n => textures.TryGetValue(n, out var t)
                    ? $"{n} ({t.Texture.Width}x{t.Texture.Height} {t.Texture.Format}, in {Path.GetFileName(t.Owner.archive)}{(t.Owner.str2 != null ? " / " + t.Owner.str2 : "")})"
                    : $"{n} (not found)")));
            var assembled = MeshAssembler.Assemble(retargeted, vrm, mesh, space, _rig, textures, reference, options.MaxVertices, _log);
            if (preview == null) foreach (var s in assembled.Report) Log(s);
            preview ??= assembled.Preview;

            // Verify the new mesh parses back before using it.
            var check = CharacterMesh.Read(loc.EntryName, assembled.Cpu, assembled.Gpu);
            if (check.NumVertices != assembled.VertexCount) throw new InvalidOperationException("Internal check failed: the new mesh does not read back correctly.");

            container.Find(loc.EntryName)!.Replace(assembled.Cpu);
            container.Find(PairedFiles.GpuNameFor(loc.EntryName)!)!.Replace(assembled.Gpu);
            foreach (var (texName, frame) in assembled.TextureFrames)
            {
                var slot = textures[texName];
                var gpuEntry = slot.Container!.Find(slot.GpuEntryName)!;
                var data = (byte[])gpuEntry.Data.Clone();
                Array.Copy(frame, 0, data, slot.Texture.DataOffset, frame.Length);
                gpuEntry.Replace(data);
                if (slot.Owner.str2 == null) dirtyArchives.Add(slot.Owner.archive);
                else touchedStr2.Add((slot.Owner.archive.ToLowerInvariant(), slot.Owner.str2.ToLowerInvariant()));
            }
            if (loc.Str2Name != null) touchedStr2.Add((loc.ArchivePath.ToLowerInvariant(), loc.Str2Name.ToLowerInvariant()));
            if (loc.Str2Name == null) dirtyArchives.Add(loc.ArchivePath);
            Log($"Built avatar mesh for {Path.GetFileName(loc.ArchivePath)}{(loc.Str2Name != null ? " / " + loc.Str2Name : "")}: {assembled.VertexCount:N0} vertices, {assembled.TriangleCount:N0} triangles.");
        }

        // ---- skeleton ----
        if (mode == ProportionMode.KeepAvatarProportions)
        {
            foreach (var loc in _rigLocations)
            {
                var original = ReadEntry(loc);
                var rig = RigFile.Read(loc.EntryName, original);
                var newRig = rig.WithBindPositions(retargeted.BindPositions, retargeted.TagScale);
                if (loc.Str2Name != null) { Str2For(loc).Find(loc.EntryName)!.Replace(newRig); touchedStr2.Add((loc.ArchivePath.ToLowerInvariant(), loc.Str2Name.ToLowerInvariant())); }
                else { LoadArchive(loc.ArchivePath).Find(loc.EntryName)!.Replace(newRig); dirtyArchives.Add(loc.ArchivePath); }
            }
            Log("Skeleton updated to the avatar's proportions.");
        }

        // ---- str2 containers back into their archives, with matching streaming tables ----
        foreach (var (key, str2) in newStr2)
        {
            if (!touchedStr2.Contains(key)) continue; // only searched for textures, unchanged
            var loc = str2Locations[key];
            var bytes = str2.Write();
            var reread = Packfile.Read(str2.Name, bytes);
            foreach (var e in str2.Entries)
                if (!reread.Find(e.Name)!.Data.AsSpan().SequenceEqual(e.Data))
                    throw new InvalidOperationException($"Internal check failed: {e.Name} did not survive repacking.");
            var oldStr2Size = LoadArchive(loc.ArchivePath).Find(loc.Str2Name!)!.Data.Length;
            LoadArchive(loc.ArchivePath).Find(loc.Str2Name!)!.Replace(bytes);
            dirtyArchives.Add(loc.ArchivePath);

            var asmCount = 0;
            foreach (var (asmArchive, asm, container) in FindAsmContainers(loc).ToList())
            {
                asm.UpdateContainer(container, str2, bytes);
                if (AsmFile.Verify(container, reread) is { Count: > 0 } issues)
                    throw new InvalidOperationException("Internal check failed updating the streaming table: " + string.Join("; ", issues));
                LoadArchive(asmArchive).Find(asm.Name)!.Replace(asm.ToBytes());
                dirtyArchives.Add(asmArchive);
                asmCount++;
            }
            Log($"Repacked {loc.Str2Name} ({oldStr2Size:N0} -> {bytes.Length:N0} bytes) and updated {asmCount} streaming table(s).");
        }

        // ---- character table: no separate head, no coat ----
        foreach (var archive in _tableArchives)
        {
            if (_unwritable.Contains(archive)) { Log($"{Path.GetFileName(archive)}: left unchanged (failed the self-check)."); continue; }
            var entry = LoadArchive(archive).Find("character.xtbl")!;
            var xml = Encoding.Latin1.GetString(entry.Data);
            var patched = XtblPatcher.PatchCharacterTable(xml, _bodyMeshXtblName);
            if (patched.Changes.Count == 0) continue;
            entry.Replace(Encoding.Latin1.GetBytes(patched.Text));
            dirtyArchives.Add(archive);
            Log($"{Path.GetFileName(archive)}: " + string.Join("; ", patched.Changes.Distinct()));
        }

        if (dirtyArchives.FirstOrDefault(_unwritable.Contains) is { } bad)
            throw new InvalidOperationException($"Internal check failed: {Path.GetFileName(bad)} would have been rewritten although it failed the self-check. Nothing was changed.");
        foreach (var archive in dirtyArchives)
        {
            var pack = LoadArchive(archive);
            var bytes = pack.Write();
            Log($"Packed {Path.GetFileName(archive)} ({(pack.Compressed ? pack.Condensed ? "compacted" : "compressed" : "uncompressed")}, " +
                $"{new FileInfo(_game.OriginalPath(archive)).Length:N0} -> {bytes.Length:N0} bytes, changed: {string.Join(", ", pack.Entries.Where(e => e.Modified).Select(e => e.Name))}).");
            var check = Packfile.Read(Path.GetFileName(archive), bytes);
            if (check.Entries.Count != LoadArchive(archive).Entries.Count) throw new InvalidOperationException($"Internal check failed repacking {archive}.");
            files[archive] = bytes;
        }
        _archiveCache.Clear();

        return new BuildResult
        {
            Files = files,
            Report = report,
            Preview = preview!,
            AvatarName = string.IsNullOrWhiteSpace(vrm.Title) ? "VRoid avatar" : vrm.Title,
        };
    }

    private static Dictionary<string, TextureSlot> CollectTextures(Packfile container, (string archive, string? str2) owner)
    {
        var result = new Dictionary<string, TextureSlot>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in container.Entries)
        {
            var ext = Path.GetExtension(e.Name).ToLowerInvariant();
            if (ext != ".cpeg_pc" && ext != ".cvbm_pc") continue;
            var gpuName = PairedFiles.GpuNameFor(e.Name)!;
            var gpu = container.Find(gpuName);
            if (gpu == null) continue;
            PegFile peg;
            try { peg = PegFile.Read(e.Data); } catch { continue; }
            foreach (var t in peg.Textures)
            {
                if (t.DataOffset + t.FrameSize > gpu.Data.Length) continue;
                var slot = new TextureSlot { Name = t.Name, Texture = t, GpuEntryName = gpuName, Container = container, Owner = owner };
                result.TryAdd(t.Name, slot);
                result.TryAdd(Path.GetFileNameWithoutExtension(t.Name), slot);
            }
        }
        return new Dictionary<string, TextureSlot>(result, StringComparer.OrdinalIgnoreCase);
    }

    public void Install(BuildResult result) => _game.Install(result.Files, result.AvatarName, _log);
}
