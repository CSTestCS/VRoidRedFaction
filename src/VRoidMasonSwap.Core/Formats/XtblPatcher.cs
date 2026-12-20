using System.Text;
using System.Text.RegularExpressions;

namespace VRoidMasonSwap.Core.Formats;

/// <summary>
/// Text-level edits to character.xtbl. The game is picky about xtbl formatting, so the file is edited as
/// text: only the exact spans that need to change are touched, line endings and indentation are kept.
///
/// For every character that uses Mason's body mesh:
///  - the separate head (&lt;Heads&gt; block) is removed. Story characters such as Eddie, Slade and Muir have no
///    &lt;Heads&gt; block because their head is part of the body mesh; the avatar works the same way.
///  - Mason's coat and armour props get a spawn chance of 0, so they are not drawn over the avatar. The prop
///    entries stay in place (removing them is known to crash the game).
/// </summary>
public static class XtblPatcher
{
    public sealed record Result(string Text, List<string> Changes);

    private static readonly string[] HiddenPropItems = { "Mason_Coat", "Mason_Armor_L1", "Mason_Armor_L2", "Mason_Hair" };

    public static Result PatchCharacterTable(string xml, string bodyMeshFilename)
    {
        var changes = new List<string>();
        var sb = new StringBuilder();
        var pos = 0;
        foreach (Match m in Regex.Matches(xml, @"<Character>.*?</Character>", RegexOptions.Singleline))
        {
            var block = m.Value;
            var model = Regex.Match(block, @"<Model>\s*<Filename>\s*([^<]*?)\s*</Filename>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            if (!model.Success || !model.Groups[1].Value.Equals(bodyMeshFilename, StringComparison.OrdinalIgnoreCase))
                continue;
            var name = Regex.Match(block, @"<Name>([^<]*)</Name>").Groups[1].Value;
            var patched = block;

            // Remove <Heads>...</Heads> together with the indentation in front of it and its line break.
            var headsPattern = new Regex(@"(\r?\n)?[ \t]*<Heads>.*?</Heads>[ \t]*", RegexOptions.Singleline);
            if (headsPattern.IsMatch(patched))
            {
                patched = headsPattern.Replace(patched, "", 1);
                changes.Add($"{name}: removed separate head");
            }

            // Zero the chance of Mason-only props (coat, armour) - both the prop and the item inside it.
            patched = Regex.Replace(patched, @"<Prop>.*?</Prop>", pm =>
            {
                var prop = pm.Value;
                var hit = HiddenPropItems.FirstOrDefault(item => Regex.IsMatch(prop, $@"<Name>\s*{Regex.Escape(item)}\s*</Name>", RegexOptions.IgnoreCase));
                if (hit == null) return prop;
                var updated = Regex.Replace(prop, @"<Chance>\s*\d+(\.\d+)?\s*</Chance>", "<Chance>0</Chance>");
                if (updated != prop) changes.Add($"{name}: hid prop {hit}");
                return updated;
            }, RegexOptions.Singleline);

            sb.Append(xml, pos, m.Index - pos);
            sb.Append(patched);
            pos = m.Index + m.Length;
        }
        sb.Append(xml, pos, xml.Length - pos);
        return new Result(sb.ToString(), changes);
    }

    /// <summary>Read the body mesh, rig and head names for the player character (rfg_PC).</summary>
    public static (string? mesh, string? rig, List<string> heads) PlayerFiles(string xml, string characterName = "rfg_PC")
    {
        foreach (Match m in Regex.Matches(xml, @"<Character>.*?</Character>", RegexOptions.Singleline))
        {
            var block = m.Value;
            var name = Regex.Match(block, @"<Name>([^<]*)</Name>").Groups[1].Value.Trim();
            if (!name.Equals(characterName, StringComparison.OrdinalIgnoreCase)) continue;
            var mesh = Regex.Match(block, @"<Model>\s*<Filename>\s*([^<]*?)\s*</Filename>", RegexOptions.Singleline).Groups[1].Value;
            var rig = Regex.Match(block, @"<Rig>\s*<Filename>\s*([^<]*?)\s*</Filename>", RegexOptions.Singleline).Groups[1].Value;
            var heads = Regex.Matches(block, @"<Base_Head>\s*([^<]*?)\s*</Base_Head>").Select(x => x.Groups[1].Value).ToList();
            return (mesh, rig, heads);
        }
        return (null, null, new List<string>());
    }
}
