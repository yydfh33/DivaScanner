namespace DivaScanner.WinForms;

public sealed class ModConfig
{
    public bool Enabled { get; set; } = true;
    public string Name { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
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
            var config = new ModConfig();
            foreach (var line in File.ReadLines(configPath))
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