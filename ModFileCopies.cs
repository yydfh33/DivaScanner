using System.IO;

namespace DivaScanner.WinForms;

/// <summary>
/// The copies of one kind of file in a mod that the game could read under some setting. This is
/// the one place that answers 「写哪几份」 from docs\diva-file-formats.md, 「一个 mod 的同一类文件放了
/// 好几份时，读哪一份、写哪几份」; renames and rewrites ask it rather than searching the folder
/// themselves.
///
/// A copy counts when it sits at its own place inside a folder named rom: <c>…\rom\2d\</c> for
/// sprite databases and picture archives, <c>…\rom\objset\</c> for object databases,
/// <c>…\rom\lang2\</c> for string tables, <c>…\rom\</c> for the item, Module and Customize tables
/// and the PV database. Whatever is
/// above that rom folder may be anything: the mod's own folder, a language folder
/// (<c>rom_steam_tw\rom\</c>) the game reads after a language switch, a folder an <c>include</c>
/// line can name (<c>Archive\rom\</c>). A copy anywhere else -- at the mod's root, one level too
/// deep -- is read under no setting and is left alone; it is most likely one the user put there.
/// Before this, every file of the right name anywhere in the mod was changed, including
/// <c>My\!rob\mod_obj_db.bin</c> and two <c>mod_pv_db.txt</c> lying at a mod's root.
/// </summary>
public static class ModFileCopies
{
    private static readonly char[] Separators = { '\\', '/' };

    /// <param name="folderInRom">The file's place inside rom: "" for rom itself, "2d", "objset", "lang2".</param>
    /// <param name="searchPattern">The file name, or a pattern such as <c>*spr_db*.bin</c>.</param>
    public static List<string> Find(string modDir, string folderInRom, string searchPattern)
    {
        if (!Directory.Exists(modDir)) return new List<string>();
        var want = new List<string> { "rom" };
        if (folderInRom.Length > 0) want.AddRange(folderInRom.Split(Separators));
        return Directory.EnumerateFiles(modDir, searchPattern, SearchOption.AllDirectories)
            .Where(file => SitsAt(modDir, file, want))
            .OrderBy(file => file, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool SitsAt(string modDir, string file, List<string> want)
    {
        var parts = Path.GetRelativePath(modDir, Path.GetDirectoryName(file)!).Split(Separators);
        if (parts.Length < want.Count) return false;
        for (int i = 0; i < want.Count; i++)
            if (!parts[parts.Length - want.Count + i].Equals(want[i], StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }

    /// <summary>
    /// Like <see cref="Find"/>, but also includes files nested in subfolders under
    /// <c>…\rom\&lt;folderInRom&gt;\</c> (for example <c>photo_print\stamp\module\</c>, or every
    /// file inside any <c>rom</c> folder when <paramref name="folderInRom"/> is empty).
    /// </summary>
    public static List<string> FindUnder(string modDir, string folderInRom, string searchPattern)
    {
        if (!Directory.Exists(modDir)) return new List<string>();
        var want = new List<string> { "rom" };
        if (folderInRom.Length > 0) want.AddRange(folderInRom.Split(Separators));
        return Directory.EnumerateFiles(modDir, searchPattern, SearchOption.AllDirectories)
            .Where(file => SitsUnder(modDir, file, want))
            .OrderBy(file => file, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool SitsUnder(string modDir, string file, List<string> want)
    {
        var parts = Path.GetRelativePath(modDir, Path.GetDirectoryName(file)!).Split(Separators);
        if (parts.Length < want.Count) return false;
        for (int start = 0; start <= parts.Length - want.Count; start++)
        {
            var matched = true;
            for (int i = 0; i < want.Count; i++)
            {
                if (!parts[start + i].Equals(want[i], StringComparison.OrdinalIgnoreCase))
                {
                    matched = false;
                    break;
                }
            }
            if (matched) return true;
        }
        return false;
    }
}
