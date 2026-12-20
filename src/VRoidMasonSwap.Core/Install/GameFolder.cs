using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using VRoidMasonSwap.Core.IO;

namespace VRoidMasonSwap.Core.Install;

/// <summary>The game installation: finding it, reading archives cheaply, and keeping backups of originals.</summary>
public sealed class GameFolder
{
    public string Root { get; }
    public string DataDir => Path.Combine(Root, "data");
    public string BackupDir => Path.Combine(DataDir, "VRoidMasonSwap_Backup");
    private string ManifestPath => Path.Combine(BackupDir, "manifest.json");

    public GameFolder(string root)
    {
        Root = root;
        if (!IsGameFolder(root))
            throw new DirectoryNotFoundException($"\"{root}\" does not look like the Red Faction Guerrilla Re-Mars-tered folder (rfg.exe and data\\ not found).");
    }

    public static bool IsGameFolder(string? dir) =>
        !string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir, "rfg.exe")) && Directory.Exists(Path.Combine(dir, "data"));

    /// <summary>Find the Steam copy of the game (registry, default paths, every Steam library).</summary>
    public static string? AutoDetect()
    {
        var steamRoots = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var (hive, key, value) in new[]
                     {
                         ("HKEY_CURRENT_USER", @"Software\Valve\Steam", "SteamPath"),
                         ("HKEY_LOCAL_MACHINE", @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
                         ("HKEY_LOCAL_MACHINE", @"SOFTWARE\Valve\Steam", "InstallPath"),
                     })
            {
                try
                {
                    if (Microsoft.Win32.Registry.GetValue($@"{hive}\{key}", value, null) is string s && Directory.Exists(s)) steamRoots.Add(s);
                }
                catch { /* not available */ }
            }
            // App-specific uninstall entry written by Steam (app id 667720).
            try
            {
                if (Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 667720", "InstallLocation", null) is string loc && IsGameFolder(loc))
                    return loc;
            }
            catch { }
            steamRoots.Add(@"C:\Program Files (x86)\Steam");
            steamRoots.Add(@"C:\Program Files\Steam");
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            steamRoots.Add(Path.Combine(home, ".steam", "steam"));
            steamRoots.Add(Path.Combine(home, ".local", "share", "Steam"));
        }

        var libraries = new List<string>();
        foreach (var root in steamRoots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            libraries.Add(root);
            var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf)) continue;
            try
            {
                foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s*\"([^\"]+)\""))
                    libraries.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
            }
            catch { }
        }
        foreach (var lib in libraries.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var common = Path.Combine(lib, "steamapps", "common");
            if (!Directory.Exists(common)) continue;
            try
            {
                foreach (var dir in Directory.GetDirectories(common, "Red Faction Guerrilla*"))
                    if (IsGameFolder(dir)) return dir;
            }
            catch { }
        }
        return null;
    }

    public IEnumerable<string> Archives() => Directory.GetFiles(DataDir, "*.vpp_pc").OrderBy(p => p, StringComparer.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ backups

    private sealed class Manifest
    {
        /// <summary>file name (relative to data) -> (sha256 of the original, sha256 of what we installed)</summary>
        public Dictionary<string, string[]> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string Avatar { get; set; } = "";
        public DateTime InstalledUtc { get; set; }
    }

    private Manifest LoadManifest()
    {
        try
        {
            if (File.Exists(ManifestPath)) return JsonSerializer.Deserialize<Manifest>(File.ReadAllText(ManifestPath)) ?? new Manifest();
        }
        catch { }
        return new Manifest();
    }

    private void SaveManifest(Manifest m)
    {
        Directory.CreateDirectory(BackupDir);
        File.WriteAllText(ManifestPath, JsonSerializer.Serialize(m, new JsonSerializerOptions { WriteIndented = true }));
    }

    public bool IsInstalled => LoadManifest().Files.Count > 0;
    public string InstalledAvatar => LoadManifest().Avatar;

    private static string Hash(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(s));
    }

    /// <summary>
    /// Path to read the unmodified version of an archive from. When the mod is installed, that is the backup,
    /// unless the live file is byte for byte the original again (restored, or repaired by Steam). A file that
    /// matches neither is never trusted as an original, so a backup is never overwritten by modded data.
    /// </summary>
    public string OriginalPath(string archivePath)
    {
        var name = Path.GetFileName(archivePath);
        var m = LoadManifest();
        var backup = Path.Combine(BackupDir, name);
        if (m.Files.TryGetValue(name, out var hashes) && File.Exists(backup))
        {
            var live = Hash(archivePath);
            if (live == hashes[0]) return archivePath; // back to the original (restored, or Steam repaired it)
            // Our modded file, or something we do not recognise: the backup is the only copy known to be original.
            return backup;
        }
        return archivePath;
    }

    /// <summary>Write modified archives, backing up originals first. All or nothing as far as possible.</summary>
    public void Install(IReadOnlyDictionary<string, byte[]> newFiles, string avatarName, Action<string> log)
    {
        Directory.CreateDirectory(BackupDir);
        var m = LoadManifest();
        // 1. backups
        foreach (var path in newFiles.Keys)
        {
            var name = Path.GetFileName(path);
            var original = OriginalPath(path);
            var backup = Path.Combine(BackupDir, name);
            if (!string.Equals(original, backup, StringComparison.OrdinalIgnoreCase))
            {
                log($"Backing up {name}");
                File.Copy(original, backup + ".tmp", true);
                File.Move(backup + ".tmp", backup, true);
            }
        }
        // 2. temp files next to the targets (same volume), then swap them in
        var temps = new List<(string temp, string target)>();
        try
        {
            foreach (var (path, bytes) in newFiles)
            {
                var temp = path + ".vroidtmp";
                File.WriteAllBytes(temp, bytes);
                temps.Add((temp, path));
            }
            foreach (var (temp, target) in temps)
            {
                log($"Writing {Path.GetFileName(target)}");
                File.Move(temp, target, true);
            }
        }
        finally
        {
            foreach (var (temp, _) in temps) if (File.Exists(temp)) File.Delete(temp);
        }
        foreach (var path in newFiles.Keys)
        {
            var name = Path.GetFileName(path);
            m.Files[name] = new[] { Hash(Path.Combine(BackupDir, name)), Hash(path) };
        }
        m.Avatar = avatarName;
        m.InstalledUtc = DateTime.UtcNow;
        SaveManifest(m);
    }

    /// <summary>Put every original file back and remove the backup folder.</summary>
    public void Restore(Action<string> log)
    {
        var m = LoadManifest();
        if (m.Files.Count == 0) { log("Nothing to restore: the original Mason is already in place."); return; }
        foreach (var name in m.Files.Keys.ToList())
        {
            var backup = Path.Combine(BackupDir, name);
            var target = Path.Combine(DataDir, name);
            if (!File.Exists(backup)) { log($"Backup of {name} is missing; use Steam's \"Verify integrity of game files\" to repair it."); continue; }
            var live = File.Exists(target) ? Hash(target) : "";
            if (live == m.Files[name][0]) log($"{name} is already the original.");
            else
            {
                if (live != m.Files[name][1] && live != "") log($"{name} was changed by something else since the install; putting the original back anyway.");
                log($"Restoring {name}");
                File.Copy(backup, target + ".vroidtmp", true);
                File.Move(target + ".vroidtmp", target, true);
            }
            File.Delete(backup);
            m.Files.Remove(name);
        }
        SaveManifest(m);
        try { File.Delete(ManifestPath); Directory.Delete(BackupDir); } catch { }
        log("Original Mason restored.");
    }
}

/// <summary>Reads only a packfile's header and names (cheap, works on multi-GB archives).</summary>
public static class PackfileIndex
{
    public sealed record Item(string Name, long Offset, uint Size, uint CompressedSize);
    public sealed record Listing(bool Compressed, bool Condensed, long DataBlockOffset, List<Item> Items);

    public static Listing Read(Stream s, long baseOffset)
    {
        var header = ReadAt(s, baseOffset, 2048);
        Bin.Require(Bin.U32(header, 0) == Formats.Packfile.Signature, "not a packfile");
        var flags = header[332];
        var n = (int)Bin.U32(header, 340);
        var lenEntries = (int)Bin.U32(header, 348);
        var lenNames = (int)Bin.U32(header, 352);
        var entries = ReadAt(s, baseOffset + 2048, lenEntries);
        var namesOffset = Bin.Align(2048 + lenEntries, 2048);
        var names = ReadAt(s, baseOffset + namesOffset, lenNames);
        var dataBlock = n > 0 ? Bin.Align(namesOffset + lenNames, 2048) : namesOffset;
        var items = new List<Item>(n);
        long prev = 0;
        for (var i = 0; i < n; i++)
        {
            var eo = i * 28;
            long off = Bin.U32(entries, eo + 8);
            if ((flags & 1) == 0 && off < prev) off += 1L << 32;
            prev = off;
            items.Add(new Item(Bin.CStr(names, (int)Bin.U32(entries, eo)), off, Bin.U32(entries, eo + 16), Bin.U32(entries, eo + 20)));
        }
        return new Listing((flags & 1) != 0, (flags & 2) != 0, dataBlock, items);
    }

    private static byte[] ReadAt(Stream s, long offset, int count)
    {
        var b = new byte[count];
        s.Position = offset;
        s.ReadExactly(b);
        return b;
    }
}
