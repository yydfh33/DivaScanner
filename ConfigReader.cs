namespace DivaScanner.WinForms;

public sealed class ModConfig
{
    public bool Enabled { get; set; } = true;
    /// <summary>Raw, unparsed value of config.toml's `date` key: authors write it in
    /// half a dozen incompatible formats, so parsing happens in ModMetadata.</summary>
    public string Date { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;

    /// <summary>
    /// config.toml's `include`: the directories DivaModLoader mounts for this mod, each one
    /// relative to the mod folder. Almost every mod states ["."], the mod folder itself.
    /// A mod that states no `include` replaces no files -- DivaModLoader's README tells authors
    /// of DLL-only mods to remove the key -- so an empty list here is a statement, not a gap.
    /// </summary>
    public List<string> Include { get; set; } = new();

    /// <summary>False when config.toml states no `include` at all. See <see cref="Include"/>.</summary>
    public bool HasInclude { get; set; }
}

public static class ConfigReader
{
    public static ModConfig? TryRead(string modRootPath)
    {
        var configPath = Path.Combine(modRootPath, "config.toml");
        if (!File.Exists(configPath))
            return null;

        try
        {
            var text = File.ReadAllText(configPath);
            var config = new ModConfig
            {
                Include = LoaderConfig.ReadStringArray(text, "include"),
                HasInclude = LoaderConfig.HasStringArray(text, "include"),
            };
            foreach (var line in text.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                    continue;
                if (trimmed.StartsWith('['))
                    continue;

                var eqPos = trimmed.IndexOf('=');
                if (eqPos < 0)
                    continue;

                var key = trimmed[..eqPos].Trim().ToLowerInvariant();
                var value = trimmed[(eqPos + 1)..].Trim().Trim('"');

                switch (key)
                {
                    case "enabled":
                        config.Enabled = value.Equals("true", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "date":
                        config.Date = value;
                        break;
                    case "name":
                        config.Name = value;
                        break;
                    case "author":
                        config.Author = value;
                        break;
                    case "description":
                        config.Description = value;
                        break;
                    case "version":
                        config.Version = value;
                        break;
                }
            }
            return config;
        }
        catch
        {
            return null;
        }
    }
}