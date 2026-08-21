using System.Text;

namespace DivaScanner.WinForms;

/// <summary>One completed ID replacement, for reporting back to the user.</summary>
public sealed record RepairRecord(
    string ModName,
    string RelativePath,
    DbIdType Type,
    int OldId,
    int NewId,
    string BackupPath);

public sealed class RepairEngine
{
    private readonly DbParser _parser = new();

    private static List<int> IdList(InventoryEntry entry, DbIdType type)
    {
        return type switch
        {
            DbIdType.ObjectSet => entry.Ids.ObjectSetIds,
            DbIdType.Object => entry.Ids.ObjectIds,
            DbIdType.Texture => entry.Ids.TextureIds,
            DbIdType.Sprite => entry.Ids.SpriteIds,
            DbIdType.Aet => entry.Ids.AetIds,
            _ => new List<int>()
        };
    }

    /// <summary>
    /// Find the lowest available ID for the given type.
    /// Includes base game IDs to avoid collisions with vanilla data.
    /// </summary>
    public int FindFreeId(IEnumerable<InventoryEntry> entries, DbIdType type,
        Dictionary<DbIdType, HashSet<int>>? baseGameIds = null)
    {
        var used = new HashSet<int>();
        foreach (var entry in entries)
        {
            var ids = IdList(entry, type);
            foreach (var id in ids)
                used.Add(id);
        }

        // Include base game IDs if provided to avoid conflicts with vanilla data
        if (baseGameIds != null && baseGameIds.TryGetValue(type, out var baseIds))
        {
            foreach (var id in baseIds)
                used.Add(id);
        }

        // Prefer the lowest free slot so repaired IDs stay in a sane range instead of
        // climbing past 65000; scan for the first gap in the used set.
        if (used.Count == 0)
            return 1;

        // Walk upwards from 1 until a value is not taken. Probing the set directly
        // avoids sorting tens of thousands of IDs on every single repair.
        int candidate = 1;
        while (used.Contains(candidate))
            candidate++;
        return candidate;
    }

    public RepairRecord Repair(string modsRoot, ConflictItem conflict, ConflictParty target, InventoryFile inventory)
    {
        var fullPath = Path.Combine(modsRoot, target.RelativePath);
        var backupPath = EnsureBackup(fullPath);

        var newId = FindFreeId(inventory.Entries, conflict.Type, inventory.BaseGameIds);
        _parser.ReplaceIdAndSave(fullPath, conflict.Type, conflict.Id, newId);

        // Write back to inventory: update the Id in the inventory entry
        var entry = inventory.Entries.FirstOrDefault(e =>
            string.Equals(e.RelativePath, target.RelativePath, StringComparison.OrdinalIgnoreCase));
        if (entry != null)
        {
            var idList = IdList(entry, conflict.Type);
            if (idList.Contains(conflict.Id))
            {
                idList.Remove(conflict.Id);
                idList.Add(newId);
            }
        }

        File.AppendAllLines(Path.Combine(modsRoot, "repair_history.log"), new[]
        {
            $"UTC={DateTime.UtcNow:O} | Type={conflict.Type} | OldId={conflict.Id} | NewId={newId} | Mod={target.ModName} | File={target.RelativePath} | Status=OK"
        });

        return new RepairRecord(target.ModName, target.RelativePath, conflict.Type, conflict.Id, newId, backupPath);
    }

    public List<RepairRecord> RepairModConflicts(string modsRoot, string modName, List<ConflictDetail> conflicts, InventoryFile inventory)
    {
        var records = new List<RepairRecord>();
        var seen = new HashSet<(string, DbIdType, int)>();
        foreach (var detail in conflicts)
        {
            // Same (file, type, id) can appear once per opponent; repair it only once
            if (!seen.Add((detail.SelfRelativePath, detail.Type, detail.Id))) continue;

            var targetPath = detail.SelfRelativePath;
            var fullPath = Path.Combine(modsRoot, targetPath);
            var backupPath = EnsureBackup(fullPath);

            var newId = FindFreeId(inventory.Entries, detail.Type, inventory.BaseGameIds);
            _parser.ReplaceIdAndSave(fullPath, detail.Type, detail.Id, newId);

            // Write back to inventory: update the Id in the inventory entry
            var entry = inventory.Entries.FirstOrDefault(e =>
                string.Equals(e.RelativePath, targetPath, StringComparison.OrdinalIgnoreCase));
            if (entry != null)
            {
                var idList = IdList(entry, detail.Type);
                if (idList.Contains(detail.Id))
                {
                    idList.Remove(detail.Id);
                    idList.Add(newId);
                }
            }

            File.AppendAllLines(Path.Combine(modsRoot, "repair_history.log"), new[]
            {
                $"UTC={DateTime.UtcNow:O} | Type={detail.Type} | OldId={detail.Id} | NewId={newId} | Mod={modName} | File={targetPath} | Status=OK"
            });

            records.Add(new RepairRecord(modName, targetPath, detail.Type, detail.Id, newId, backupPath));
        }

        return records;
    }

    public void WriteReport(string modsRoot, InventoryFile inventory)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"== GeneratedAt(UTC): {DateTime.UtcNow:O}");
        sb.AppendLine($"== ModsRoot: {modsRoot}");
        sb.AppendLine();

        foreach (var group in inventory.Entries.GroupBy(e => e.RelativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).FirstOrDefault() ?? "Unknown"))
        {
            sb.AppendLine($"[Mod: {group.Key}]");
            foreach (var e in group)
            {
                sb.AppendLine($"  - File: {e.RelativePath} ({e.DbKind})");
                sb.AppendLine($"    ObjectSetIds: {e.Ids.ObjectSetIds.Count}");
                sb.AppendLine($"    ObjectIds: {e.Ids.ObjectIds.Count}");
                sb.AppendLine($"    TextureIds: {e.Ids.TextureIds.Count}");
                sb.AppendLine($"    SpriteIds: {e.Ids.SpriteIds.Count}");
                sb.AppendLine($"    AetIds: {e.Ids.AetIds.Count}");
                if (!string.IsNullOrWhiteSpace(e.ParseError))
                    sb.AppendLine($"    Error: {e.ParseError}");
            }
            sb.AppendLine();
        }

        var historyPath = Path.Combine(modsRoot, "repair_history.log");
        if (File.Exists(historyPath))
        {
            sb.AppendLine("[Repairs]");
            foreach (var line in File.ReadLines(historyPath))
                sb.AppendLine($"  - {line}");
        }

        File.WriteAllText(Path.Combine(modsRoot, "mod_id_report.txt"), sb.ToString(), Encoding.UTF8);
    }

    /// <summary>
    /// Back up the file only once; the .bak keeps the state before any repair.
    /// Returns the path to the backup file.
    /// </summary>
    private static string EnsureBackup(string fullPath)
    {
        var backupPath = fullPath + ".bak";
        if (!File.Exists(backupPath))
            File.Copy(fullPath, backupPath, overwrite: false);
        return backupPath;
    }
}