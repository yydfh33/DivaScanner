namespace DivaScanner.WinForms;

using System.Collections.Concurrent;

public sealed class ScanEngine
{
    private readonly DbParser _parser = new();

    public ScanResult Scan(string modsRoot, Action<string> log, Action<int, int> progress,
        HashSet<string>? ignoredMods = null, bool includeDisabled = true)
    {
        var inventoryPath = Path.Combine(modsRoot, "mod_inventory.json");
        var oldInventory = InventoryStore.TryLoad(inventoryPath);
        var oldMap = (oldInventory?.ModsRoot == modsRoot)
            ? oldInventory.Entries.ToDictionary(e => e.RelativePath, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, InventoryEntry>(StringComparer.OrdinalIgnoreCase);

        // Load previously ignored conflicts
        var ignoredConflicts = oldInventory?.IgnoredConflicts ?? new HashSet<string>();

        // Get files without loading all into memory at once
        var files = Directory.EnumerateFiles(modsRoot, "*_db.bin", SearchOption.AllDirectories);

        // Process files in batches to control memory usage
        var entries = new List<InventoryEntry>();
        var conflictBuilder = new OptimizedConflictBuilder();
        int processedCount = 0;

        foreach (var file in files)
        {
            var fi = new FileInfo(file);
            var rel = Path.GetRelativePath(modsRoot, file);

            // Extract mod name from path (first directory in the relative path)
            var modName = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).FirstOrDefault() ?? "Unknown";

            // Skip if mod is in ignored list
            if (ignoredMods != null && ignoredMods.Contains(modName, StringComparer.OrdinalIgnoreCase))
            {
                log($"[IGNORE] Skipping mod '{modName}': {rel}");
                continue;
            }

            processedCount++;
            progress(processedCount, -1); // -1 indicates unknown total

            if (oldMap.TryGetValue(rel, out var old) &&
                old.LastWriteTimeUtcTicks == fi.LastWriteTimeUtc.Ticks &&
                old.Size == fi.Length)
            {
                // Check if disabled mod should be excluded
                if (!includeDisabled && !old.IsEnabled)
                {
                    log($"[SKIP] Mod '{modName}' is disabled in config.toml: {rel}");
                    continue;
                }

                entries.Add(old);
                conflictBuilder.AddEntry(old);
                log($"[SKIP] {rel}");
                continue;
            }

            log($"[DEBUG] Parsing file: {rel}");
            var outcome = _parser.Parse(file);

            var entry = new InventoryEntry
            {
                RelativePath = rel,
                LastWriteTimeUtcTicks = fi.LastWriteTimeUtc.Ticks,
                Size = fi.Length,
                DbKind = outcome.Kind,
                Ids = outcome.IdSets,
                ParseError = outcome.Error
            };

            // Read config.toml for enabled state
            var modDir = Path.GetDirectoryName(Path.GetFullPath(file));
            if (modDir != null)
            {
                var config = ConfigReader.TryRead(modDir);
                entry.IsEnabled = config?.Enabled ?? true;
            }

            // Skip disabled mods if not including them
            if (!includeDisabled && !entry.IsEnabled)
            {
                log($"[SKIP] Mod '{modName}' is disabled in config.toml: {rel}");
                continue;
            }

            entries.Add(entry);
            conflictBuilder.AddEntry(entry);

            if (outcome.Error is null)
            {
                log($"[PARSE] {rel} ({outcome.Kind})");
            }
            else
            {
                log($"[ERROR] {rel} {outcome.Error}");
            }

            // Per-mod lifecycle: force GC to prevent LOH accumulation
            GC.Collect(2, GCCollectionMode.Forced);
            GC.WaitForPendingFinalizers();
        }

        // Preserve ignored conflicts from previous inventory
        var inventory = new InventoryFile
        {
            ModsRoot = modsRoot,
            Entries = entries,
            IgnoredConflicts = ignoredConflicts
        };
        InventoryStore.Save(inventoryPath, inventory);
        var conflicts = conflictBuilder.BuildConflicts();

        // Build aggregated conflict map: Mod -> List<ConflictDetail>
        var conflictMap = new Dictionary<string, List<ConflictDetail>>();
        foreach (var conflict in conflicts)
        {
            for (int i = 0; i < conflict.Parties.Count; i++)
            {
                var currentParty = conflict.Parties[i];
                var opponentParties = conflict.Parties.Where((p, index) => index != i).ToList();

                foreach (var opponent in opponentParties)
                {
                    if (!conflictMap.ContainsKey(currentParty.ModName))
                    {
                        conflictMap[currentParty.ModName] = new List<ConflictDetail>();
                    }

                    conflictMap[currentParty.ModName].Add(new ConflictDetail
                    {
                        Id = conflict.Id,
                        OpponentModPath = opponent.RelativePath,
                        Type = conflict.Type
                    });
                }
            }
        }

        return new ScanResult
        {
            Inventory = inventory,
            Conflicts = conflicts,
            ConflictMap = conflictMap
        };
    }

    /// <summary>
    /// Memory-optimized conflict builder that stores only mod names (strings)
    /// instead of full ConflictParty objects during accumulation.
    /// </summary>
    private sealed class OptimizedConflictBuilder
    {
        // (Type, Id) -> list of mod names that use this Id
        private readonly Dictionary<(DbIdType Type, int Id), List<string>> _usageMap = new();
        // (Type, Id, ModName) -> relative path (resolved only at ConflictItem build time)
        private readonly Dictionary<(DbIdType Type, int Id, string ModName), string> _pathMap = new();
        private readonly object _lock = new();

        public void AddEntry(InventoryEntry entry)
        {
            var modName = entry.RelativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).FirstOrDefault() ?? "Unknown";

            lock (_lock)
            {
                AddUsages(DbIdType.ObjectSet, entry.Ids.ObjectSetIds, modName, entry.RelativePath);
                AddUsages(DbIdType.Object, entry.Ids.ObjectIds, modName, entry.RelativePath);
                AddUsages(DbIdType.Texture, entry.Ids.TextureIds, modName, entry.RelativePath);
                AddUsages(DbIdType.Sprite, entry.Ids.SpriteIds, modName, entry.RelativePath);
            }
        }

        private void AddUsages(DbIdType type, List<int> ids, string modName, string relativePath)
        {
            foreach (var id in ids)
            {
                var key = (type, id);
                if (!_usageMap.TryGetValue(key, out var modList))
                {
                    modList = new List<string>();
                    _usageMap[key] = modList;
                }

                // Record mod name (string) only, not full ConflictParty
                if (!modList.Contains(modName, StringComparer.OrdinalIgnoreCase))
                {
                    modList.Add(modName);
                    // Track path mapping for later ConflictParty construction
                    _pathMap[(type, id, modName)] = relativePath;
                }
            }
        }

        public List<ConflictItem> BuildConflicts()
        {
            var conflicts = new List<ConflictItem>();

            foreach (var kvp in _usageMap)
            {
                var (type, id) = kvp.Key;
                var modNames = kvp.Value;

                if (modNames.Count < 2)
                    continue;

                var parties = new List<ConflictParty>(modNames.Count);
                foreach (var modName in modNames)
                {
                    var path = _pathMap.GetValueOrDefault((type, id, modName), modName);
                    parties.Add(new ConflictParty { ModName = modName, RelativePath = path });
                }

                conflicts.Add(new ConflictItem
                {
                    Type = type,
                    Id = id,
                    Parties = parties
                });
            }

            conflicts.Sort((a, b) =>
            {
                int typeComparison = a.Type.CompareTo(b.Type);
                if (typeComparison != 0) return typeComparison;
                return a.Id.CompareTo(b.Id);
            });

            return conflicts;
        }
    }
}