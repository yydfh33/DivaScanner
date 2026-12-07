namespace DivaScanner.WinForms;

/// <summary>One file a mod puts on a path the game reads, and the path the game reads it as.</summary>
public sealed record LoadedFile(string FullPath, string RomRelative);

/// <summary>
/// The one place that answers "will the game load this file". Every judgement about a mod file's
/// presence goes through here; four separate answers to this question used to disagree, and the
/// two that only compared bare file names counted fourteen archives as provided that sit outside
/// any path the game reads.
///
/// The rule is DivaModLoader's, read out of its own source (Source/DivaModLoader/ModLoader.cpp and
/// Config.cpp, github.com/blueskythlikesclouds/DivaModLoader). The loader is the dinput8.dll,
/// config.toml and mods folder in the game directory. Three conditions, all required:
///
/// 1. The loader config.toml's `priority` names the mod's folder. ModLoader::init walks that
///    array and nothing else, so a folder it leaves out is never handed to initMod and none of
///    that mod's files are mounted, however its own config.toml reads. `priority` therefore
///    settles both whether a mod loads and, by its order, which mod wins a contested path: the
///    first entry wins, because InitRomDirectoryPaths puts the mounts at the front of the game's
///    path list in that order. Only when `priority` is absent or empty does the loader walk the
///    mods directory itself, in directory_iterator order, which its own log calls alphanumeric
///    folder name order.
/// 2. The mod's own config.toml does not say `enabled = false`. A missing key counts as enabled,
///    the same as initMod's config["enabled"].value_or(true).
/// 3. The file sits under one of the mod's `include` directories, then under a rom directory.
///    initMod turns every `include` entry into a mount root; InitRomDirectoryPaths appends each
///    of the game's own rom directory names to each root and puts the results at the front of the
///    game's path list. A mod with no `include` key replaces no files at all -- the loader's
///    README tells authors of DLL-only mods to remove the key.
///
/// Premise, unverified: the game's rom directory names are taken to be `rom` and `rom_*/rom`
/// rather than a fixed list, because the list lives in the running game and cannot be read from
/// disk. Every rom folder in this library has one of those two shapes (`rom`, `rom_steam/rom`,
/// `rom_steam_cn/rom` through `rom_steam_tw/rom`, `rom_ps4/rom`), and the base game's own content
/// uses the same shape under 22 prefixes. If the game ever names a rom directory that does not
/// match, files under it would be read as not loaded -- the safe direction, since the tool would
/// report a file as missing rather than quietly skip a clash.
/// </summary>
public sealed class LoadedPaths
{
    private readonly Dictionary<string, int> _rank = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _roots = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _enabled = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _order = new();

    public string ModsRoot { get; private init; } = string.Empty;

    /// <summary>
    /// The suffix of the one language rom directory the game reads, such as "tw", or null when
    /// it could not be worked out. Steam records the language the game is set to: the game
    /// folder's steam_appid.txt holds the app id, and appmanifest_&lt;id&gt;.acf two folders up
    /// holds `"language"`. For example, when that file reads `"tchinese"`, the loader mounts
    /// rom_steam_tw/rom and skips the other seven language directories.
    ///
    /// Premise, unverified: only `tchinese` has been seen in place, so the other eight names in
    /// SteamLanguageSuffix are read off the base game's own directory names rather than observed.
    /// Premise, unverified: that nothing inside the game overrides the Steam setting. When this
    /// is null every language directory counts, which is the safe direction -- the tool reports a
    /// file as provided rather than quietly dropping a clash.
    /// </summary>
    public string? LanguageSuffix { get; private init; }

    /// <summary>The mods the loader mounts, in load order. The first one wins a contested path.</summary>
    public IReadOnlyList<string> LoadOrder => _order;

    /// <summary>Folders under the mods directory that `priority` leaves out. The loader never
    /// reads them: ModLoader::init walks the `priority` array and nothing else.</summary>
    public IReadOnlyList<string> NotInPriority { get; private init; } = Array.Empty<string>();

    /// <summary>Mods named more than once in `priority`. The loader mounts them once, at the
    /// first position; a later entry is dead, and switching the mod off removes only one.</summary>
    public IReadOnlyList<string> ListedTwice { get; private init; } = Array.Empty<string>();

    /// <summary>Mods whose config.toml states no `include`. They replace no files.</summary>
    public IReadOnlyList<string> NoIncludeKey { get; private set; } = Array.Empty<string>();

    /// <summary>
    /// Folders under the mods directory with no config.toml at all. initMod fails to parse one
    /// and returns before anything is mounted, so the loader reads nothing from them -- not even
    /// a rom folder sitting right there. All 671 folders in this library have one.
    /// </summary>
    public IReadOnlyList<string> NoConfigToml { get; private set; } = Array.Empty<string>();

    /// <summary>True when the loader config.toml had no usable `priority`, so every folder
    /// counts and the load order is folder-name order.</summary>
    public bool PriorityMissing { get; private init; }

    /// <summary>
    /// Read the loader's config.toml -- the one beside DivaMegaMix.exe, the parent of the mods
    /// folder -- and every mod's own, and work out what is mounted where.
    /// </summary>
    public static LoadedPaths Read(string modsRoot)
    {
        var folders = new List<string>();
        try
        {
            if (Directory.Exists(modsRoot))
                folders = Directory.EnumerateDirectories(modsRoot)
                                   .Select(Path.GetFileName)
                                   .Where(n => !string.IsNullOrEmpty(n))
                                   .Select(n => n!)
                                   .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                                   .ToList();
        }
        catch
        {
            // An unreadable mods folder leaves everything empty rather than half-read.
        }

        var priority = ReadPriorityBeside(modsRoot);
        var listedTwice = priority.GroupBy(p => p, StringComparer.OrdinalIgnoreCase)
                                  .Where(g => g.Count() > 1)
                                  .Select(g => g.Key)
                                  .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                                  .ToList();

        var order = priority.Count > 0 ? priority : folders;
        var onDisk = new HashSet<string>(folders, StringComparer.OrdinalIgnoreCase);

        var paths = new LoadedPaths
        {
            ModsRoot = modsRoot,
            LanguageSuffix = ReadLanguageSuffix(modsRoot),
            PriorityMissing = priority.Count == 0,
            ListedTwice = listedTwice,
            NotInPriority = priority.Count == 0
                ? Array.Empty<string>()
                : folders.Where(f => !priority.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList(),
        };

        // Walk every folder on disk, including the ones `priority` leaves out, so the tool can
        // name them. "Switched off" and "not named in priority" stay two separate answers and
        // the tool shows them differently -- the switch that includes disabled mods turns on the
        // first, never the second. Under DivaModManager the two sets coincide: `priority`
        // names enabled mod folders and leaves out disabled ones.
        var noInclude = new List<string>();
        var noConfig = new List<string>();
        foreach (var mod in folders)
        {
            var dir = Path.Combine(modsRoot, mod);
            var config = ConfigReader.TryRead(dir);
            if (config?.Enabled ?? true) paths._enabled.Add(mod);

            // No config.toml at all is not the same as one without `include`: the loader cannot
            // read such a folder as a mod, and initMod returns before reaching the key.
            if (config == null) noConfig.Add(mod);
            else if (!config.HasInclude) noInclude.Add(mod);

            var roots = new List<string>();
            foreach (var entry in config?.Include ?? new List<string>())
            {
                if (string.IsNullOrWhiteSpace(entry)) continue;
                var root = Path.GetFullPath(Path.Combine(dir, entry));
                if (Directory.Exists(root) && !roots.Contains(root, StringComparer.OrdinalIgnoreCase))
                    roots.Add(root);
            }
            paths._roots[mod] = roots;
        }
        paths.NoIncludeKey = noInclude;
        paths.NoConfigToml = noConfig;

        // The load order is priority's order, skipping names with no folder behind them and the
        // second mention of a name listed twice: the loader mounts such a mod at its first
        // position, so that is the position that decides who wins a contested path.
        foreach (var mod in order)
        {
            if (!onDisk.Contains(mod) || paths._rank.ContainsKey(mod)) continue;
            paths._rank[mod] = paths._order.Count;
            paths._order.Add(mod);
        }

        return paths;
    }

    private static List<string> ReadPriorityBeside(string modsRoot)
    {
        try
        {
            var gameDir = Path.GetDirectoryName(
                modsRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (gameDir == null) return new List<string>();
            var config = Path.Combine(gameDir, "config.toml");
            return File.Exists(config)
                ? LoaderConfig.ReadPriority(File.ReadAllText(config))
                : new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    /// <summary>
    /// Steam's language names against the suffix the game's rom directories use. The eight
    /// suffixes are the base game's own: rom_steam_cn, _en, _fr, _ge, _it, _kr, _sp, _tw.
    /// Japanese has no suffixed directory of its own; the game reads `rom` and `rom_steam`.
    /// </summary>
    private static readonly Dictionary<string, string> SteamLanguageSuffix =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["tchinese"] = "tw",
            ["schinese"] = "cn",
            ["english"] = "en",
            ["french"] = "fr",
            ["german"] = "ge",
            ["italian"] = "it",
            ["koreana"] = "kr",
            ["spanish"] = "sp",
        };

    /// <summary>The eight language suffixes, for telling a language rom directory from a platform
    /// one: `rom_steam_tw` is one, while `rom_steam`, `rom_ps4` and `rom_steam_region` are
    /// not.</summary>
    private static readonly HashSet<string> LanguageSuffixes =
        new(SteamLanguageSuffix.Values, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Read the language Steam has the game set to, as a rom directory suffix. Null when the game
    /// folder holds no steam_appid.txt, the manifest is missing, or the name is one this table
    /// does not carry -- Japanese among them, which needs no suffixed directory.
    /// </summary>
    private static string? ReadLanguageSuffix(string modsRoot)
    {
        try
        {
            var gameDir = Path.GetDirectoryName(
                modsRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (gameDir == null) return null;

            var appIdFile = Path.Combine(gameDir, "steam_appid.txt");
            if (!File.Exists(appIdFile)) return null;
            var appId = File.ReadAllText(appIdFile).Trim();
            if (appId.Length == 0 || !appId.All(char.IsDigit)) return null;

            // <library>\steamapps\common\<game>\mods -- the manifest sits beside `common`.
            var common = Path.GetDirectoryName(gameDir);
            var steamApps = common == null ? null : Path.GetDirectoryName(common);
            if (steamApps == null) return null;

            var manifest = Path.Combine(steamApps, "appmanifest_" + appId + ".acf");
            if (!File.Exists(manifest)) return null;

            var match = System.Text.RegularExpressions.Regex.Match(
                File.ReadAllText(manifest), "\"language\"\\s*\"([^\"]*)\"");
            if (!match.Success) return null;

            return SteamLanguageSuffix.TryGetValue(match.Groups[1].Value.Trim(), out var suffix)
                ? suffix
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// True when the game reads this rom directory. `rom` and the platform directories always
    /// count; a language directory counts only when it is the language the game is set to. With
    /// <see cref="LanguageSuffix"/> unknown, every one counts.
    /// </summary>
    public bool IsRomDirectoryRead(string romDirectory)
    {
        if (romDirectory.Equals("rom", StringComparison.OrdinalIgnoreCase)) return true;
        if (LanguageSuffix == null) return true;

        var last = romDirectory.Split('_').LastOrDefault() ?? string.Empty;
        return !LanguageSuffixes.Contains(last)
               || last.Equals(LanguageSuffix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when the loader reads this folder at all: `priority` names it, or `priority`
    /// is absent and the loader walks the mods directory itself.</summary>
    public bool IsListed(string mod) => _rank.ContainsKey(mod);

    /// <summary>True when the mod's own config.toml does not say `enabled = false`.</summary>
    public bool IsEnabled(string mod) => _enabled.Contains(mod);

    /// <summary>
    /// True when the loader mounts this mod's files: named in `priority` (or `priority` absent),
    /// switched on, and with at least one `include` directory that exists.
    /// </summary>
    public bool IsLoaded(string mod) =>
        IsListed(mod) && IsEnabled(mod) && _roots.TryGetValue(mod, out var r) && r.Count > 0;

    /// <summary>
    /// True when DivaModLoader runs this mod at all: named in `priority` (or `priority` absent)
    /// and its own config.toml does not say `enabled = false`. Unlike <see cref="IsLoaded"/>,
    /// this does not require an `include` directory, so DLL-only mods such as OPDPlayGen count.
    /// </summary>
    public bool IsActive(string mod) => IsListed(mod) && IsEnabled(mod);

    /// <summary>Position in the load order, or -1 when the loader does not read this folder.
    /// A lower number wins a contested path.</summary>
    public int OrderOf(string mod) => _rank.TryGetValue(mod, out var at) ? at : -1;

    /// <summary>The directories the loader mounts for this mod, as full paths.</summary>
    public IReadOnlyList<string> MountRoots(string mod) =>
        _roots.TryGetValue(mod, out var r) ? r : Array.Empty<string>();

    /// <summary>
    /// The path the game would read this file as -- what follows the rom directory, with forward
    /// slashes, such as "objset/mikitm001.farc". False when the file is not on a mounted path at
    /// all, which is the case for a mod's `Archive`, `base`, `logs` or loose top-level files.
    /// </summary>
    public bool TryRomRelative(string mod, string fullPath, out string romRelative)
    {
        romRelative = string.Empty;
        string full;
        try { full = Path.GetFullPath(fullPath); }
        catch { return false; }

        foreach (var root in MountRoots(mod))
        {
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = full[root.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (rest.Length == 0) continue;
            if (TryStripRomDirectory(rest, out romRelative, out var romDirectory)
                && IsRomDirectoryRead(romDirectory)) return true;
            romRelative = string.Empty;
        }
        return false;
    }

    /// <summary>
    /// Take "rom\objset\x.farc" or "rom_steam_cn\rom\objset\x.farc" down to "objset/x.farc".
    /// Anything whose first segment is neither `rom` nor `rom_*` is not on a rom path -- a folder
    /// called `roms` or `Archive` is not one, and neither is a file loose in the mod folder.
    /// </summary>
    public static bool TryStripRomDirectory(string relativePath, out string romRelative) =>
        TryStripRomDirectory(relativePath, out romRelative, out _);

    /// <summary>
    /// The same, also handing back the rom directory itself -- "rom", "rom_steam_tw", "rom_ps4" --
    /// so a caller can ask <see cref="IsRomDirectoryRead"/> whether the game reads it.
    /// </summary>
    public static bool TryStripRomDirectory(string relativePath, out string romRelative,
                                            out string romDirectory)
    {
        romRelative = string.Empty;
        romDirectory = string.Empty;
        var parts = relativePath.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return false;

        int at;
        if (parts[0].Equals("rom", StringComparison.OrdinalIgnoreCase))
            at = 1;
        else if (parts[0].StartsWith("rom_", StringComparison.OrdinalIgnoreCase)
                 && parts[1].Equals("rom", StringComparison.OrdinalIgnoreCase))
            at = 2;
        else
            return false;

        if (at >= parts.Length) return false;
        romDirectory = parts[0];
        romRelative = string.Join('/', parts.Skip(at));
        return true;
    }

    /// <summary>
    /// True when a path is one of a mod's per-language copies rather than its base one. A mod
    /// ships the same database once per language, and counting every copy turns one clash into
    /// eight. `rom_steam` and `rom_ps4` are platform directories, not language ones, so only the
    /// suffixed forms -- rom_steam_cn, rom_switch_tw -- and lang2 count.
    /// </summary>
    public static bool IsLocalisationCopy(string anyPath)
    {
        if (anyPath.Contains("lang2", StringComparison.OrdinalIgnoreCase)) return true;

        foreach (var part in anyPath.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries))
            if (part.StartsWith("rom_steam_", StringComparison.OrdinalIgnoreCase) ||
                part.StartsWith("rom_switch_", StringComparison.OrdinalIgnoreCase))
                return true;

        return false;
    }

    /// <summary>
    /// Every file the game reads from this mod, with the path it reads it as. Empty when the
    /// loader does not mount the mod at all -- left out of `priority`, switched off, or with no
    /// `include` directory that exists. Use <see cref="RomFiles"/> for the view that counts a
    /// mod's files whether or not the loader mounts them.
    /// </summary>
    public IEnumerable<LoadedFile> LoadedFiles(string mod) =>
        IsLoaded(mod) ? RomFiles(mod) : Enumerable.Empty<LoadedFile>();

    /// <summary>
    /// Every file this mod places on a rom path, whether or not the loader mounts the mod today.
    /// This is the view behind the switch that includes disabled mods: those files are real and
    /// would be read the moment the mod is switched back on. Files outside the mounted rom
    /// directories are still left out, because the game would never look there either.
    /// </summary>
    public IEnumerable<LoadedFile> RomFiles(string mod)
    {
        foreach (var root in MountRoots(mod))
        {
            IEnumerable<string> found;
            try
            {
                found = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories);
            }
            catch
            {
                continue;
            }

            foreach (var file in found)
            {
                var rest = file[root.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (TryStripRomDirectory(rest, out var rel, out var romDirectory)
                    && IsRomDirectoryRead(romDirectory))
                    yield return new LoadedFile(file, rel);
            }
        }
    }
}
