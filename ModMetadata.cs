using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DivaScanner.WinForms;

/// <summary>Where a mod's release date came from. The three sources mean different
/// things, so the UI spells out which one was used.</summary>
public enum DateSource { None, ModJson, ConfigToml, FolderMtime }

/// <summary>What a mod mostly contains, for filtering. The order is the filter menu's order.</summary>
public enum ModCategory { Module, Song, SongWithModules, UserInterface, Other, Unknown }

/// <summary>Where a mod's category came from: its GameBanana label, or a look at its files.</summary>
public enum CategorySource { None, GameBanana, Files }

public sealed record ModMeta(bool Enabled, DateTime? ReleaseDate, DateSource Source,
    ModCategory Category = ModCategory.Unknown, CategorySource CategorySource = CategorySource.None,
    string? GameBananaCategory = null, string? Homepage = null);

public static class ModMetadata
{
    /// <summary>
    /// Resolve a mod's enabled flag, release date, category and home page. mod.json is
    /// written by the mod manager from the mod's GameBanana page; config.toml carries
    /// neither a category nor a link, so a mod without mod.json has only its files to go on.
    /// </summary>
    public static ModMeta Resolve(string modsRoot, string modName, Action<string>? log = null) =>
        Resolve(modsRoot, modName, LoadedPaths.Read(modsRoot), log);

    public static ModMeta Resolve(string modsRoot, string modName, LoadedPaths loaded, Action<string>? log = null)
    {
        var modDir = Path.Combine(modsRoot, modName);
        var config = ConfigReader.TryRead(modDir);
        var enabled = loaded.IsActive(modName);
        var json = TryReadModJson(modDir);

        var (date, dateSource) = ResolveDate(modDir, modName, json?.LastUpdate, config?.Date, log);
        var (category, categorySource) = ResolveCategory(modDir, json?.Category);
        return new ModMeta(enabled, date, dateSource, category, categorySource, json?.Category, json?.Homepage);
    }

    /// <summary>
    /// mod.json's `lastupdate` wins because the mod manager writes it as ISO 8601;
    /// config.toml's `date` is free text an author typed by hand, and the folder's write
    /// time is only when it landed locally.
    /// </summary>
    private static (DateTime?, DateSource) ResolveDate(string modDir, string modName,
        DateTime? fromJson, string? configDate, Action<string>? log)
    {
        if (fromJson != null) return (fromJson, DateSource.ModJson);

        if (!string.IsNullOrWhiteSpace(configDate))
        {
            var parsed = TryParseLooseDate(configDate);
            if (parsed != null) return (parsed, DateSource.ConfigToml);
            log?.Invoke($"[DATE] 无法解析 '{configDate}' ({modName})");
        }

        try
        {
            if (Directory.Exists(modDir))
                return (Directory.GetLastWriteTimeUtc(modDir), DateSource.FolderMtime);
        }
        catch
        {
            // An unreadable folder is not worth failing a scan over; the mod just sorts last.
        }

        return (null, DateSource.None);
    }

    /// <summary>
    /// GameBanana labels come in two kinds. Some say what a mod contains ("Modules
    /// Customization", "Custom Song"); those are taken as given. Others say what it is for
    /// ("Patch", "Restorations &amp; Fix", "Other/Misc") and could hold anything, so for those,
    /// and for mods without a mod.json, the files decide. Checked against the 310 mods that
    /// have both: they agree on 293 of the content labels, and where they differ it is mostly
    /// a song pack that also ships modules, which the files see and the label does not.
    /// </summary>
    private static (ModCategory, CategorySource) ResolveCategory(string modDir, string? label)
    {
        var fromLabel = FromGameBananaLabel(label);
        if (fromLabel != null) return (fromLabel.Value, CategorySource.GameBanana);

        var fromFiles = FromFiles(modDir);
        if (fromFiles != ModCategory.Unknown) return (fromFiles, CategorySource.Files);

        // A label like "Patch" still says what the mod is for when its files are no help.
        return label != null
            ? (ModCategory.Other, CategorySource.GameBanana)
            : (ModCategory.Unknown, CategorySource.None);
    }

    private static ModCategory? FromGameBananaLabel(string? label)
    {
        if (label == null) return null;
        var c = label.ToLowerInvariant();
        if (c.Contains("song") || c.Contains("cover")) return ModCategory.Song;
        if (c.Contains("interface")) return ModCategory.UserInterface;
        if (c.Contains("modul") || c.Contains("reskin") || c.Contains("accessor")
            || c.Contains("costume") || c.Contains("skin") || c.Contains("customization"))
            return ModCategory.Module;
        return null; // Patch, Restorations & Fix, Other/Misc, Translation: nothing about content
    }

    // Matched against the path relative to the mod folder, lower-cased, '/'-separated and
    // led by '/'. "objset/mikitm530.farc" is three letters of character then "itm": a
    // module's own model.
    private static readonly Regex SongFile =
        new(@"pv_db|/sound/song/|\.ogg$|pv_script|/script/pv_", RegexOptions.Compiled);
    private static readonly Regex ModuleFile =
        new(@"chritm_prop|module_tbl|customize_item|/objset/[a-z]{3}itm", RegexOptions.Compiled);

    private static ModCategory FromFiles(string modDir)
    {
        bool song = false, module = false, ui = false;
        try
        {
            foreach (var file in Directory.EnumerateFiles(modDir, "*", SearchOption.AllDirectories))
            {
                var p = "/" + Path.GetRelativePath(modDir, file).Replace('\\', '/').ToLowerInvariant();
                if (!song && SongFile.IsMatch(p)) song = true;
                if (!module && ModuleFile.IsMatch(p)) module = true;
                if (!ui && (p.Contains("/2d/") || Path.GetFileName(p).Contains("spr_"))) ui = true;
                if (song && module) break;
            }
        }
        catch
        {
            // An unreadable folder says nothing; better Unknown than a guess.
        }

        if (song && module) return ModCategory.SongWithModules;
        if (song) return ModCategory.Song;
        if (module) return ModCategory.Module;
        if (ui) return ModCategory.UserInterface;
        return ModCategory.Unknown;
    }

    private sealed record ModJson(DateTime? LastUpdate, string? Category, string? Homepage);

    private static ModJson? TryReadModJson(string modDir)
    {
        var path = Path.Combine(modDir, "mod.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            DateTime? date = null;
            var s = StringProp(root, "lastupdate");
            if (!string.IsNullOrWhiteSpace(s) && DateTime.TryParse(s, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt))
                date = dt;

            return new ModJson(date, NullIfBlank(StringProp(root, "cat")), NullIfBlank(StringProp(root, "homepage")));
        }
        catch
        {
            return null;
        }
    }

    private static string? StringProp(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    // Day-first is tried before year-first because the corpus is overwhelmingly DD.MM.YYYY
    // (185 values have a first component above 12; only 5 have a second one). The two shapes
    // cannot both match a given string, so the order only settles genuinely ambiguous ones
    // like "9/6/2024", which day-first resolves the way the majority of authors meant it.
    private static readonly string[] DateFormats =
    {
        "d.M.yyyy", "d/M/yyyy", "d-M-yyyy", "d M yyyy",
        "yyyy.M.d", "yyyy/M/d", "yyyy-M-d",
        // Two-digit years last: a four-digit pattern can never match a two-digit string,
        // but trying yy first would let "15/12/24" win over a genuine yyyy reading.
        // InvariantCulture maps them against TwoDigitYearMax 2049, so "24" is 2024.
        "d.M.yy", "d/M/yy", "d-M-yy", "d M yy",
    };

    public static DateTime? TryParseLooseDate(string raw)
    {
        var s = raw.Trim().Trim('"').Trim();

        // A TOML inline comment ("24.12.2022 #1") is never part of the date.
        var hash = s.IndexOf('#');
        if (hash >= 0) s = s[..hash].Trim();
        if (s.Length == 0) return null;

        var whole = TryFormats(s);
        if (whole != null) return whole;

        // Only now fall back to the first whitespace-delimited token. Cutting up front
        // would destroy space-separated dates such as "10 06 2025", which parse whole.
        var cut = s.IndexOfAny(new[] { ' ', '\t' });
        return cut > 0 ? TryFormats(s[..cut].TrimEnd('.', '/', '-')) : null;
    }

    private static DateTime? TryFormats(string s)
    {
        if (s.Length == 0) return null;
        foreach (var f in DateFormats)
        {
            if (DateTime.TryParseExact(s, f, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt))
                return dt;
        }
        return DateTime.TryParse(s, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var loose)
            ? loose : null;
    }
}
