using System.Reflection;
using System.Text;

namespace DivaScanner.WinForms;

public sealed class DbParseOutcome
{
    public DbKind Kind { get; set; }
    public DbIdSets IdSets { get; set; } = new();
    public string? Error { get; set; }
}

/// <summary>
/// Streaming binary parser for _db.bin files that extracts only IDs
/// without materializing full MML object models. Memory: O(IDs) not O(file).
/// Falls back to MikuMikuLibrary for compressed or unrecognized formats.
/// </summary>
public sealed class DbParser
{
    private readonly Assembly _assembly;
    private readonly Type _binaryFileType;
    private readonly MethodInfo? _streamLoadMethod;
    private readonly MethodInfo? _saveMethod;

    public DbParser()
    {
        _assembly = Assembly.Load("MikuMikuLibrary");
        _binaryFileType = _assembly.GetTypes().FirstOrDefault(t => t.Name == "BinaryFile")
            ?? throw new InvalidOperationException("Could not find BinaryFile type in MikuMikuLibrary");

        var allLoadMethods = _binaryFileType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name == "Load" && m.IsGenericMethodDefinition)
            .ToList();

        _streamLoadMethod = allLoadMethods
            .FirstOrDefault(m =>
            {
                var p = m.GetParameters();
                return p.Length == 2 && p[0].ParameterType == typeof(Stream) && p[1].ParameterType == typeof(bool);
            });

        _saveMethod = _binaryFileType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m =>
            {
                if (m.Name != "Save" || !m.IsGenericMethodDefinition) return false;
                var p = m.GetParameters();
                return p.Length >= 2 && p[1].ParameterType == typeof(string);
            });
    }

    public DbParseOutcome Parse(string filePath)
    {
        // Custom streaming parser (zero full-object allocation).
        // MML fallback also reads from the same stream if needed.
        var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read);
        try
        {
            var result = TryParseStreaming(fs);
            if (result != null)
                return result;

            // Fallback: use MML streaming load but dispose aggressively
            return ParseMmlFallback(fs, filePath);
        }
        finally
        {
            fs.Dispose();
        }
    }

    /// <summary>
    /// Parse from an already-open stream, e.g. an entry inside a CPK archive.
    /// </summary>
    public DbParseOutcome Parse(Stream stream, string displayName)
    {
        var result = TryParseStreaming(stream);
        if (result != null)
            return result;

        stream.Position = 0;
        return ParseMmlFallback(stream, displayName);
    }

    /// <summary>
    /// Custom BinaryReader-based parser. Reads the _db.bin header,
    /// finds database sections, and extracts only Id fields.
    /// Returns null if the format is not recognized (triggers MML fallback).
    /// </summary>
    private static DbParseOutcome? TryParseStreaming(Stream stream)
    {
        try
        {
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

            // === Read file header ===
            var magic = reader.ReadBytes(3);
            if (magic[0] != 'M' || magic[1] != 'I' || magic[2] != 'L')
                return null;

            var version = reader.ReadByte();
            if (version > 1) return null;

            var format = reader.ReadInt32(); // 0=RAW, 1=GZIP, etc.
            if (format != 0) return null; // Only RAW format supported by streaming parser

            var endianness = reader.ReadInt32();
            if (endianness != 0) return null; // Only Little Endian supported

            reader.ReadBytes(8); // reserved
            var sectionCount = reader.ReadInt32();
            if (sectionCount <= 0 || sectionCount > 100) return null;

            // === Read section table ===
            var sections = new List<(string Name, long Offset, long Size)>();
            for (int i = 0; i < sectionCount; i++)
            {
                var nameLen = reader.ReadInt32();
                if (nameLen <= 0 || nameLen > 256) return null;
                var nameBytes = reader.ReadBytes(nameLen);
                var name = Encoding.UTF8.GetString(nameBytes).TrimEnd('\0');
                var dataOffset = reader.ReadInt64();
                var dataSize = reader.ReadInt64();
                if (dataOffset < 0 || dataSize < 0) return null;
                sections.Add((name, dataOffset, dataSize));
            }

            // === Process known database sections ===
            DbKind? detectedKind = null;
            var idSets = new DbIdSets();

            foreach (var (name, offset, size) in sections)
            {
                if (size == 0) continue;

                // Navigate to section data
                stream.Seek(offset, SeekOrigin.Begin);

                if (name.StartsWith("OBJ_", StringComparison.Ordinal))
                {
                    detectedKind = DbKind.ObjectDatabase;
                    ReadObjectDatabaseIds(reader, idSets);
                }
                else if (name.StartsWith("TEX_", StringComparison.Ordinal))
                {
                    detectedKind = DbKind.TextureDatabase;
                    ReadSimpleDatabaseIds(reader, idSets.TextureIds, "TEX");
                }
                else if (name.StartsWith("SPR_", StringComparison.Ordinal))
                {
                    detectedKind = DbKind.SpriteDatabase;
                    ReadSpriteDatabaseIds(reader, idSets);
                }
            }

            if (detectedKind == null)
                return null;

            return new DbParseOutcome
            {
                Kind = detectedKind.Value,
                IdSets = idSets
            };
        }
        catch
        {
            return null; // Any parsing error → trigger MML fallback
        }
    }

    /// <summary>
    /// Reads ObjectDatabase entries (ObjectSetInfo + child ObjectInfo).
    /// Format per entry: Id(uint32) + 4 length-prefixed strings + sub-object count + sub-objects.
    /// </summary>
    private static void ReadObjectDatabaseIds(BinaryReader reader, DbIdSets idSets)
    {
        var entryCount = reader.ReadInt32();
        for (int i = 0; i < entryCount; i++)
        {
            var setId = reader.ReadUInt32();
            idSets.ObjectSetIds.Add((int)setId);

            SkipLengthPrefixedString(reader); // Name
            SkipLengthPrefixedString(reader); // FileName
            SkipLengthPrefixedString(reader); // TextureFileName
            SkipLengthPrefixedString(reader); // ArchiveFileName

            var objCount = reader.ReadInt32();
            for (int j = 0; j < objCount; j++)
            {
                var objId = reader.ReadUInt32();
                idSets.ObjectIds.Add((int)objId);
                SkipLengthPrefixedString(reader); // Name
            }
        }
    }

    /// <summary>
    /// Reads simple database entries (Texture/TextureInfo).
    /// Format per entry: Id(uint32) + 1 length-prefixed string + remaining bytes to skip.
    /// </summary>
    private static void ReadSimpleDatabaseIds(BinaryReader reader, List<int> outputIds, string sectionName)
    {
        var entryCount = reader.ReadInt32();
        for (int i = 0; i < entryCount; i++)
        {
            var id = reader.ReadUInt32();
            outputIds.Add((int)id);
            SkipLengthPrefixedString(reader); // Name

            // Skip remaining entry data specific to this section type
            // at minimum: Id(4) + NameLength(4) + Name(N) = 8+N bytes per entry minimum
            // Some sections have additional fields — but we already have the Id.
        }
    }

    /// <summary>
    /// Reads SpriteDatabase entries (SpriteSetInfo + child SpriteTextureSetInfo).
    /// Format per entry: Id(uint32) + 1 length-prefixed string + child count + child entries.
    /// </summary>
    private static void ReadSpriteDatabaseIds(BinaryReader reader, DbIdSets idSets)
    {
        var entryCount = reader.ReadInt32();
        for (int i = 0; i < entryCount; i++)
        {
            var setId = reader.ReadUInt32();
            idSets.SpriteIds.Add((int)setId);

            SkipLengthPrefixedString(reader); // Name

            // Skip the child entries without recording them: their IDs are indexes
            // within the set starting at 0, so treating them as global IDs would
            // report a clash for every mod that merely references the same set.
            try
            {
                var childCount = reader.ReadInt32();
                for (int j = 0; j < childCount; j++)
                {
                    reader.ReadUInt32(); // child Id, intentionally not collected
                    SkipLengthPrefixedString(reader); // Name
                }
            }
            catch
            {
                // End of section data — no more children
            }
        }
    }

    /// <summary>
    /// Reads a length-prefixed string (int32 byte count + UTF-8 data) and skips it.
    /// </summary>
    private static void SkipLengthPrefixedString(BinaryReader reader)
    {
        var length = reader.ReadInt32();
        if (length > 0)
            reader.ReadBytes(length);
    }

    /// <summary>
    /// Fallback: uses MML's Load<T>(Stream, bool) via reflection.
    /// The MML object is disposed immediately after ID extraction.
    /// </summary>
    private DbParseOutcome ParseMmlFallback(Stream stream, string filePath)
    {
        if (_streamLoadMethod == null)
            return new DbParseOutcome { Error = "No MML stream Load method available" };

        stream.Position = 0; // Reset for MML re-read

        var all = new[]
        {
            (Kind: DbKind.ObjectDatabase, TypeName: "ObjectDatabase"),
            (Kind: DbKind.TextureDatabase, TypeName: "TextureDatabase"),
            (Kind: DbKind.SpriteDatabase, TypeName: "SpriteDatabase"),
            (Kind: DbKind.AetDatabase, TypeName: "AetDatabase")
        };

        // When the name states the kind, that is the only reader worth running:
        // trying the others in turn is what mis-typed most of the mod files.
        var declared = KindFromFileName(filePath);
        var candidates = declared == DbKind.Unknown
            ? all
            : all.Where(c => c.Kind == declared).ToArray();

        var errors = new List<string>();
        foreach (var candidate in candidates)
        {
            var targetType = _assembly.GetTypes().FirstOrDefault(t => t.Name == candidate.TypeName);
            if (targetType is null) continue;

            object? dbObject = null;
            try
            {
                stream.Position = 0;
                var loadMethod = _streamLoadMethod.MakeGenericMethod(targetType);
                dbObject = loadMethod.Invoke(null, new object[] { stream, true });
                if (dbObject is null) continue;

                var outcome = new DbParseOutcome { Kind = candidate.Kind };
                ExtractIds(dbObject, candidate.Kind, outcome.IdSets);

                // A permissive reader can succeed into an empty structure; that is a
                // failed identification, not an empty database.
                if (TotalIds(outcome.IdSets) == 0)
                {
                    errors.Add($"{candidate.TypeName}: read produced no entries");
                    continue;
                }

                return outcome;
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException tie ? tie.InnerException : ex;
                errors.Add($"{candidate.TypeName}:{inner?.Message ?? ex.Message}");
            }
            finally
            {
                if (dbObject is IDisposable disposable)
                    disposable.Dispose();
                dbObject = null;
            }
        }

        return new DbParseOutcome
        {
            Kind = DbKind.Unknown,
            Error = declared == DbKind.Unknown
                ? string.Join(" | ", errors)
                : $"name says {declared} but reading as {declared} failed: {string.Join(" | ", errors)}"
        };
    }

    public void ReplaceIdAndSave(string filePath, DbIdType type, int oldId, int newId)
    {
        // Refuse when the file is not the kind this ID lives in. Saving a sprite
        // database through the texture writer silently discarded 83% of one mod's
        // data; this check alone would have stopped it.
        var declaredKind = KindFromFileName(filePath);
        var requiredKind = ResolveDbKind(type);
        if (declaredKind != DbKind.Unknown && declaredKind != requiredKind)
            throw new InvalidOperationException(
                $"{Path.GetFileName(filePath)} is a {declaredKind}, so it cannot hold {type} IDs. Refusing to write.");

        // MML's ObjectDatabase writer produces a file its own reader cannot load once an
        // ID exceeds 16 bits; the round trip was verified to break at exactly 65536.
        // Texture and sprite databases have no such limit, so this is object-only.
        if (requiredKind == DbKind.ObjectDatabase && (newId < 0 || newId > 65535))
            throw new InvalidOperationException(
                $"ID {newId} does not fit in 16 bits, which object databases require. Refusing to write.");

        // MML is required for write operations (no custom binary writer yet)
        var target = requiredKind switch
        {
            DbKind.ObjectDatabase => "ObjectDatabase",
            DbKind.TextureDatabase => "TextureDatabase",
            DbKind.SpriteDatabase => "SpriteDatabase",
            DbKind.AetDatabase => "AetDatabase",
            _ => throw new InvalidOperationException("Unsupported type")
        };

        if (_streamLoadMethod == null)
            throw new InvalidOperationException("No MML stream Load method available for repair");

        // Snapshot for the post-write check below
        var idsBefore = IdsOf(Parse(filePath).IdSets, type).Count;

        var targetType = _assembly.GetTypes().First(t => t.Name == target);

        object? dbObject = null;
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read);
            var loadMethod = _streamLoadMethod.MakeGenericMethod(targetType);
            dbObject = loadMethod.Invoke(null, new object[] { fs, false });

            if (dbObject is null)
                throw new InvalidOperationException("Unable to load database file.");

            var changed = ReplaceIds(dbObject, type, oldId, newId);
            if (changed == 0)
                throw new InvalidOperationException($"ID {oldId} not found for {type} in file.");

            SaveDb(dbObject, filePath);
        }
        finally
        {
            if (dbObject is IDisposable disposable)
                disposable.Dispose();
            dbObject = null;
        }

        VerifyOrRollback(filePath, type, oldId, newId, idsBefore);
    }

    /// <summary>
    /// Re-reads what was just written. A wrong-typed or truncated save is otherwise
    /// silent: the file stays on disk, the log says OK, and the game fails to start.
    /// </summary>
    private void VerifyOrRollback(string filePath, DbIdType type, int oldId, int newId, int expectedCount)
    {
        string? problem = null;
        try
        {
            var after = Parse(filePath);
            if (after.Error != null)
                problem = $"file no longer parses: {after.Error}";
            else if (after.Kind != ResolveDbKind(type))
                problem = $"file now reads as {after.Kind}";
            else
            {
                var ids = IdsOf(after.IdSets, type);
                if (ids.Count != expectedCount)
                    problem = $"{type} count changed from {expectedCount} to {ids.Count}";
                else if (!ids.Contains(newId))
                    problem = $"new ID {newId} is missing after saving";
                else if (ids.Contains(oldId))
                    problem = $"old ID {oldId} is still present after saving";
            }
        }
        catch (Exception ex)
        {
            problem = $"verification threw: {ex.Message}";
        }

        if (problem == null) return;

        var backup = filePath + ".bak";
        var restored = false;
        try
        {
            if (File.Exists(backup))
            {
                File.Copy(backup, filePath, overwrite: true);
                restored = true;
            }
        }
        catch { /* report below regardless */ }

        throw new InvalidOperationException(
            $"Repair damaged {Path.GetFileName(filePath)} ({problem}). " +
            (restored ? "The file has been restored from its backup." : "RESTORE FROM THE .bak FILE MANUALLY."));
    }

    private static DbKind ResolveDbKind(DbIdType type) => type switch
    {
        DbIdType.ObjectSet => DbKind.ObjectDatabase,
        DbIdType.Object => DbKind.ObjectDatabase,
        DbIdType.Texture => DbKind.TextureDatabase,
        DbIdType.Sprite => DbKind.SpriteDatabase,
        DbIdType.Aet => DbKind.AetDatabase,
        _ => DbKind.Unknown
    };

    /// <summary>
    /// The database kind these files declare in their own name. Guessing by running
    /// each reader in turn does not work: the formats are permissive enough that the
    /// wrong reader succeeds and returns nonsense.
    /// </summary>
    private static DbKind KindFromFileName(string path)
    {
        var n = Path.GetFileName(path).ToLowerInvariant();
        if (n.Contains("obj_db")) return DbKind.ObjectDatabase;
        if (n.Contains("tex_db")) return DbKind.TextureDatabase;
        if (n.Contains("spr_db")) return DbKind.SpriteDatabase;
        if (n.Contains("aet_db")) return DbKind.AetDatabase;
        return DbKind.Unknown;
    }

    private static List<int> IdsOf(DbIdSets s, DbIdType type) => type switch
    {
        DbIdType.ObjectSet => s.ObjectSetIds,
        DbIdType.Object => s.ObjectIds,
        DbIdType.Texture => s.TextureIds,
        DbIdType.Sprite => s.SpriteIds,
        DbIdType.Aet => s.AetIds,
        _ => new List<int>()
    };

    private static int TotalIds(DbIdSets s) =>
        s.ObjectSetIds.Count + s.ObjectIds.Count + s.TextureIds.Count +
        s.SpriteIds.Count + s.AetIds.Count;

    private static void ExtractIds(object dbObject, DbKind kind, DbIdSets idSets)
    {
        switch (kind)
        {
            case DbKind.ObjectDatabase:
                FillIds(dbObject, new[] { "ObjectSets", "ObjectSetInfos" }, idSets.ObjectSetIds);
                FillIds(dbObject, new[] { "Objects", "ObjectInfos" }, idSets.ObjectIds);
                break;
            case DbKind.TextureDatabase:
                FillIds(dbObject, new[] { "Textures", "TextureInfos" }, idSets.TextureIds);
                break;
            case DbKind.SpriteDatabase:
                // Only the set IDs are globally unique. The sprites and textures held
                // inside a set are indexed per set and start at 0, so collecting them
                // would report a clash for every mod that merely references a set.
                FillIds(dbObject, new[] { "SpriteSets", "SpriteSetInfos" }, idSets.SpriteIds);
                break;
            case DbKind.AetDatabase:
                FillIds(dbObject, new[] { "AetSets", "AetSetInfos" }, idSets.AetIds);
                break;
        }
    }

    private static int ReplaceIds(object dbObject, DbIdType type, int oldId, int newId)
    {
        return type switch
        {
            DbIdType.ObjectSet => ReplaceIdsInCollection(dbObject, new[] { "ObjectSets", "ObjectSetInfos" }, oldId, newId),
            DbIdType.Object => ReplaceIdsInCollection(dbObject, new[] { "Objects", "ObjectInfos" }, oldId, newId),
            DbIdType.Texture => ReplaceIdsInCollection(dbObject, new[] { "Textures", "TextureInfos" }, oldId, newId),
            DbIdType.Sprite => ReplaceIdsInCollection(dbObject, new[] { "SpriteSets", "SpriteSetInfos" }, oldId, newId),
            DbIdType.Aet => ReplaceIdsInCollection(dbObject, new[] { "AetSets", "AetSetInfos" }, oldId, newId),
            _ => 0
        };
    }


    private static void FillIds(object dbObject, IEnumerable<string> collectionNames, List<int> output)
    {
        var collProp = collectionNames.Select(name => dbObject.GetType().GetProperty(name)).FirstOrDefault(p => p is not null);
        if (collProp is null) return;

        if (collProp.GetValue(dbObject) is not System.Collections.IEnumerable items) return;

        foreach (var item in items)
        {
            if (item is null) continue;
            var idProp = item.GetType().GetProperty("Id") ?? item.GetType().GetProperty("ID");
            if (idProp is null) continue;
            var idValue = idProp.GetValue(item);
            if (idValue is null) continue;
            if (idValue is int id)
                output.Add(id);
            else if (idValue is IConvertible)
                output.Add(Convert.ToInt32(idValue));
            else if (int.TryParse(idValue.ToString(), out var parsedId))
                output.Add(parsedId);
        }
    }

    private static int ReplaceIdsInCollection(object dbObject, IEnumerable<string> collectionNames, int oldId, int newId)
    {
        var collProp = collectionNames.Select(name => dbObject.GetType().GetProperty(name)).FirstOrDefault(p => p is not null);
        if (collProp is null) return 0;

        if (collProp.GetValue(dbObject) is not System.Collections.IEnumerable items) return 0;

        var count = 0;
        foreach (var item in items)
        {
            if (item is null) continue;
            var idProp = item.GetType().GetProperty("Id") ?? item.GetType().GetProperty("ID");
            if (idProp?.CanWrite != true) continue;
            var currentRaw = idProp.GetValue(item);
            if (!int.TryParse(currentRaw?.ToString(), out var currentId)) continue;
            if (currentId != oldId) continue;

            object converted = idProp.PropertyType == typeof(int) ? newId : Convert.ChangeType(newId, idProp.PropertyType);
            idProp.SetValue(item, converted);
            count++;
        }
        return count;
    }

    private void SaveDb(object dbObject, string filePath)
    {
        if (_saveMethod != null)
        {
            _saveMethod.MakeGenericMethod(dbObject.GetType()).Invoke(null, new[] { dbObject, filePath });
            return;
        }

        var instanceSave = dbObject.GetType().GetMethod("Save", BindingFlags.Public | BindingFlags.Instance, new[] { typeof(string) });
        if (instanceSave is not null)
        {
            instanceSave.Invoke(dbObject, new object[] { filePath });
            return;
        }

        throw new InvalidOperationException("No supported save API found on MikuMikuLibrary.");
    }
}
