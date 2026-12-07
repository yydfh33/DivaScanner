using System.Text;
using System.Text.RegularExpressions;

namespace DivaScanner.WinForms;

/// <summary>
/// The loader's own config.toml: the priority list that says which mods are on and in what order.
///
/// DivaModManager keeps the two in step -- every mod named in priority has enabled = true in its
/// own config.toml, and every mod left out has enabled = false -- so switching a mod off means
/// writing both.
///
/// The order of the list is the load order, so a mod that is switched off and later switched back
/// on has to go back at its own index. Appending it at the end would put it behind everything and
/// quietly change which mod's files the game reads.
/// </summary>
public static class LoaderConfig
{
    private static readonly Regex PriorityLine = ArrayFor("priority");

    /// <summary>
    /// Match a TOML array under one key. The body is lazy and the closing bracket has to be the
    /// last thing on its line, so an array may span lines -- DivaModLoader parses config.toml with
    /// toml++, which accepts that -- while a ']' inside a value, as in the mod named
    /// "[Tag] Sample Mod", does not end it. Reading the array off a single line instead misses
    /// both cases and miscounts entries.
    /// </summary>
    private static Regex ArrayFor(string key) =>
        new(@"(?m)^(?<head>\s*" + Regex.Escape(key) + @"\s*=\s*\[)(?<body>.*?)(?<tail>\]\s*)$",
            RegexOptions.Singleline);

    /// <summary>
    /// The quoted strings of one TOML array, in order. Empty when the file has no such key --
    /// which for `include` means the mod replaces no files at all, not that it replaces everything.
    /// </summary>
    public static List<string> ReadStringArray(string text, string key)
    {
        var match = ArrayFor(key).Match(text);
        return match.Success
            ? Regex.Matches(match.Groups["body"].Value, "\"([^\"]*)\"")
                   .Select(m => m.Groups[1].Value).ToList()
            : new List<string>();
    }

    /// <summary>True when the file states this key at all, however many entries it holds.</summary>
    public static bool HasStringArray(string text, string key) => ArrayFor(key).IsMatch(text);

    /// <summary>The mods named in priority, in order. Empty when the file has no such line.</summary>
    public static List<string> ReadPriority(string text) => ReadStringArray(text, "priority");

    /// <summary>
    /// Write this list back into the priority line, leaving every other line of the file alone.
    /// </summary>
    public static string WritePriority(string text, IReadOnlyList<string> mods)
    {
        var match = PriorityLine.Match(text);
        if (!match.Success)
            throw new InvalidOperationException("游戏根目录的 config.toml 里没有 priority 这一行。");
        var body = string.Join(", ", mods.Select(m => "\"" + m.Replace("\"", "\\\"") + "\""));
        return text[..match.Groups["body"].Index] + body
             + text[(match.Groups["body"].Index + match.Groups["body"].Length)..];
    }

    /// <summary>
    /// Take a mod out of the load order and report where it first was, so it can be put back there.
    /// Returns -1 when the mod was not in the list to begin with.
    ///
    /// Every entry of the mod goes, not only the first. A priority list can name a mod more than
    /// once (for example, the same folder name listed multiple times). Taking out only the first left the mod
    /// listed, and switching it back on then found it already there and left it at its later place:
    /// its load order changed with nothing said.
    /// </summary>
    public static int Remove(List<string> mods, string mod)
    {
        var at = mods.FindIndex(m => string.Equals(m, mod, StringComparison.OrdinalIgnoreCase));
        mods.RemoveAll(m => string.Equals(m, mod, StringComparison.OrdinalIgnoreCase));
        return at;
    }

    /// <summary>
    /// Why this mod cannot be switched on or off by writing priority and its own enabled flag, or
    /// null when it can. Asked before anything is written, so a refusal leaves every file as it was.
    ///
    /// - No priority line: there is nowhere to write the load order.
    /// - An empty priority: DivaModLoader then loads every folder under mods by name; putting one
    ///   mod in it would make it the only mod loaded.
    /// - No config.toml in the mod folder: DivaModLoader does not load the mod at all.
    /// - No enabled line in it: DivaModManager writes one into every mod; a file without it was
    ///   written by something else and is left alone.
    /// </summary>
    public static string? WhyCannotSwitch(string rootConfig, string? modConfig, string mod)
    {
        const string nothingChanged = "没有启用或禁用，所有文件都没有改动。";
        if (!HasStringArray(rootConfig, "priority"))
            return $"游戏根目录的 config.toml 里没有 priority 这一行。'{mod}' {nothingChanged}";
        if (ReadPriority(rootConfig).Count == 0)
            return $"游戏根目录的 config.toml 里 priority 是空的，DivaModLoader 这时加载 mods 里的全部 mod。'{mod}' {nothingChanged}";
        if (modConfig == null)
            return $"'{mod}' 的文件夹里没有 config.toml，DivaModLoader 不加载这个 mod。'{mod}' {nothingChanged}";
        if (!EnabledLine.IsMatch(modConfig))
            return $"'{mod}' 的 config.toml 里没有 enabled 这一行。'{mod}' {nothingChanged}";
        return null;
    }

    /// <summary>
    /// Put a mod back at the index it was taken from. An index past the end of a list that has
    /// since shrunk goes to the end; a mod already in the list is left where it is.
    /// </summary>
    public static int Insert(List<string> mods, string mod, int at)
    {
        if (mods.Any(m => string.Equals(m, mod, StringComparison.OrdinalIgnoreCase)))
            return mods.FindIndex(m => string.Equals(m, mod, StringComparison.OrdinalIgnoreCase));

        var where = at < 0 ? mods.Count : Math.Min(at, mods.Count);
        mods.Insert(where, mod);
        return where;
    }

    /// <summary>Set a mod's own enabled flag, changing the word and nothing else on the line.</summary>
    public static string SetEnabled(string modConfig, bool on)
    {
        if (!EnabledLine.IsMatch(modConfig))
            throw new InvalidOperationException("mod 的 config.toml 里没有 enabled 这一行。");
        return EnabledLine.Replace(modConfig, "${1}" + (on ? "true" : "false"));
    }

    private static readonly Regex EnabledLine = new(@"(?m)^([ \t]*enabled[ \t]*=[ \t]*)(true|false)");

    /// <summary>Copy config.toml aside before changing it, and report where the copy went.</summary>
    public static string Backup(string path)
    {
        var backup = $"{path}.bak.{DateTime.Now:yyyyMMdd-HHmmss}";
        File.Copy(path, backup, overwrite: true);
        return backup;
    }
}
