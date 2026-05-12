using System.Text;

namespace DivaScanner.WinForms;

public sealed class RepairEngine
{
    private readonly DbParser _parser = new();

    public int FindFreeId(IEnumerable<InventoryEntry> entries, DbIdType type)
    {
        var used = new HashSet<int>();
        foreach (var entry in entries)
        {
            var ids = type switch
            {
                DbIdType.ObjectSet => entry.Ids.ObjectSetIds,
                DbIdType.Object => entry.Ids.ObjectIds,
                DbIdType.Texture => entry.Ids.TextureIds,
                DbIdType.Sprite => entry.Ids.SpriteIds,
                _ => new List<int>()
            };
            foreach (var id in ids)
                used.Add(id);
        }

        var candidate = used.Count == 0 ? 1 : used.Max() + 1;
        while (used.Contains(candidate))
            candidate++;
        return candidate;
    }

    public void Repair(string modsRoot, ConflictItem conflict, ConflictParty target, InventoryFile inventory)
    {
        var fullPath = Path.Combine(modsRoot, target.RelativePath);
        var backupPath = GetBackupPath(fullPath);
        File.Copy(fullPath, backupPath, overwrite: false);

        var newId = FindFreeId(inventory.Entries, conflict.Type);
        _parser.ReplaceIdAndSave(fullPath, conflict.Type, conflict.Id, newId);

        File.AppendAllLines(Path.Combine(modsRoot, "repair_history.log"), new[]
        {
            $"UTC={DateTime.UtcNow:O} | Type={conflict.Type} | OldId={conflict.Id} | NewId={newId} | Mod={target.ModName} | File={target.RelativePath} | Status=OK"
        });
    }

    public void RepairModConflicts(string modsRoot, string modName, List<ConflictDetail> conflicts, InventoryFile inventory)
    {
        foreach (var detail in conflicts)
        {
            var targetPath = detail.OpponentModPath;
            var parts = targetPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var actualModName = parts.Length > 0 ? parts[0] : "Unknown";

            // Only repair files belonging to the specified mod
            if (!string.Equals(actualModName, modName, StringComparison.OrdinalIgnoreCase))
                continue;

            var fullPath = Path.Combine(modsRoot, targetPath);
            var backupPath = GetBackupPath(fullPath);
            File.Copy(fullPath, backupPath, overwrite: false);

            var newId = FindFreeId(inventory.Entries, detail.Type);
            _parser.ReplaceIdAndSave(fullPath, detail.Type, detail.Id, newId);

            File.AppendAllLines(Path.Combine(modsRoot, "repair_history.log"), new[]
            {
                $"UTC={DateTime.UtcNow:O} | Type={detail.Type} | OldId={detail.Id} | NewId={newId} | Mod={modName} | File={targetPath} | Status=OK"
            });
        }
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

    private static string GetBackupPath(string filePath)
    {
        var directBak = filePath + ".bak";
        if (!File.Exists(directBak))
            return directBak;
        return $"{filePath}.bak.{DateTime.Now:yyyyMMdd-HHmmss}";
    }
}