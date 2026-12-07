using System.Reflection;
using System.Text;

namespace DivaScanner.WinForms;

/// <summary>
/// One database entry's text, kept twice over: <c>Full</c> is every field but the Id, so two
/// entries that match on it are the same entry; <c>Identity</c> is only the fields naming the
/// asset slot, so entries matching on it describe the same asset even when the rest differs.
/// The text itself is kept rather than a hash of it -- a hash can collide, and a collision here
/// would silently drop a real conflict, which is the one outcome this comparison exists to
/// prevent. It also lets the entries be shown to the user side by side.
/// </summary>
/// <param name="Files">
/// The archive this entry stands for, so two mods holding the same entry can still be told apart
/// when what they ship under it differs. Empty when the entry names no file of its own.
/// </param>
public readonly record struct EntryFingerprint(string Full, string Identity, string Files = "");

public sealed class DbParseOutcome
{
    public DbKind Kind { get; set; }
    public DbIdSets IdSets { get; set; } = new();
    public string? Error { get; set; }
    /// <summary>
    /// Per-entry hashes, filled only when the caller asks. <c>Full</c> covers every field but
    /// the Id, so an entry equal to the base game's is a verbatim copy. <c>Identity</c> covers
    /// only the name and archive name, which say which asset slot the entry occupies: an entry
    /// that keeps the vanilla identity but changes the rest is replacing that asset on purpose,
    /// while one that differs in identity too has landed on a vanilla ID by accident.
    /// </summary>
    public Dictionary<(DbIdType Type, int Id), EntryFingerprint>? Fingerprints { get; set; }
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
            ?? throw new InvalidOperationException("在 MikuMikuLibrary 中找不到 BinaryFile 类型");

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

    public DbParseOutcome Parse(string filePath, bool withFingerprints = false)
    {
        // Custom streaming parser (zero full-object allocation).
        // MML fallback also reads from the same stream if needed.
        var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read);
        try
        {
            // The streaming reader collects IDs only, so it cannot answer a fingerprint
            // request; go straight to MML when the caller needs one.
            if (!withFingerprints)
            {
                var result = TryParseStreaming(fs);
                if (result != null)
                    return result;
            }

            // Fallback: use MML streaming load but dispose aggressively
            return ParseMmlFallback(fs, filePath, withFingerprints);
        }
        finally
        {
            fs.Dispose();
        }
    }

    /// <summary>
    /// Parse from an already-open stream, e.g. an entry inside a CPK archive.
    /// </summary>
    public DbParseOutcome Parse(Stream stream, string displayName, bool withFingerprints = false)
    {
        if (!withFingerprints)
        {
            var result = TryParseStreaming(stream);
            if (result != null)
                return result;
        }

        stream.Position = 0;
        return ParseMmlFallback(stream, displayName, withFingerprints);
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
                reader.ReadUInt32(); // objId, intentionally not collected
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

            // The children are the sprites of the set, and their IDs are game-wide -- new-style mods
            // number them with the MurmurHash of the name. An earlier note here called them
            // per-set indexes starting at 0; the files say otherwise (446895492 in Bloom).
            try
            {
                var childCount = reader.ReadInt32();
                for (int j = 0; j < childCount; j++)
                {
                    idSets.SpriteImageIds.Add(unchecked((int)reader.ReadUInt32()));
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
    private DbParseOutcome ParseMmlFallback(Stream stream, string filePath, bool withFingerprints = false)
    {
        if (_streamLoadMethod == null)
            return new DbParseOutcome { Error = "MikuMikuLibrary 没有可用的流式 Load 方法" };

        stream.Position = 0; // Reset for MML re-read

        var all = new[]
        {
            (Kind: DbKind.ObjectDatabase, TypeName: "ObjectDatabase"),
            (Kind: DbKind.TextureDatabase, TypeName: "TextureDatabase"),
            (Kind: DbKind.SpriteDatabase, TypeName: "SpriteDatabase")
        };

        // When the name states the kind, that is the only reader worth running:
        // trying the others in turn is what mis-typed most of the mod files.
        var declared = KindFromFileName(filePath);

        // A name we do not recognise is a kind we do not handle -- auth_3d and aet databases,
        // mostly. Trying all three readers on them and recording the three failures made 46
        // entries look broken when nothing was wrong, which buried the six that were.
        if (declared == DbKind.Unknown)
            return new DbParseOutcome { Kind = DbKind.Unknown };

        var candidates = all.Where(c => c.Kind == declared).ToArray();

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
                if (withFingerprints)
                {
                    outcome.Fingerprints = new Dictionary<(DbIdType Type, int Id), EntryFingerprint>();
                    ExtractFingerprints(dbObject, candidate.Kind, outcome.Fingerprints);
                }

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

        if (declared == DbKind.ObjectDatabase && ReadClassicObjectDatabase(stream, withFingerprints) is { } classic)
            return classic;

        return new DbParseOutcome
        {
            Kind = DbKind.Unknown,
            Error = declared == DbKind.Unknown
                ? string.Join(" | ", errors)
                : $"name says {declared} but reading as {declared} failed: {string.Join(" | ", errors)}"
        };
    }

    /// <summary>
    /// An object database MikuMikuLibrary refused, read by layout instead (see
    /// <see cref="ClassicObjectDatabase"/>). The IDs and fingerprints come out in the same form
    /// the library's path gives, so the rest of the scan cannot tell which reader ran.
    /// </summary>
    private static DbParseOutcome? ReadClassicObjectDatabase(Stream stream, bool withFingerprints)
    {
        stream.Position = 0;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var contents = ClassicObjectDatabase.TryRead(buffer.ToArray());
        if (contents is null) return null;

        var outcome = new DbParseOutcome { Kind = DbKind.ObjectDatabase };
        foreach (var set in contents.Sets)
            outcome.IdSets.ObjectSetIds.Add(unchecked((int)set.Id));
        if (withFingerprints)
        {
            outcome.Fingerprints = new Dictionary<(DbIdType Type, int Id), EntryFingerprint>();
            foreach (var set in contents.Sets)
                outcome.Fingerprints[(DbIdType.ObjectSet, unchecked((int)set.Id))] = new EntryFingerprint(
                    $"{set.Name}{set.FileName}{set.TextureFileName}{set.ArchiveFileName}",
                    $"{set.Name}{set.ArchiveFileName}", set.ArchiveFileName);
        }
        return outcome;
    }

    /// <summary>
    /// The sprite set IDs a mod's aet database points at. An aet set names its sprites by
    /// sprite set ID, so moving a set the mod's own aet uses would leave that UI animation
    /// drawing nothing. Only read at repair time: scanning deliberately skips aet files.
    /// Throws when the file cannot be read; the caller treats that as "cannot tell".
    /// </summary>
    public HashSet<int> ReadAetSpriteSetRefs(string filePath)
    {
        if (_streamLoadMethod == null)
            throw new InvalidOperationException("MikuMikuLibrary 没有可用的流式 Load 方法");
        var aetType = _assembly.GetTypes().FirstOrDefault(t => t.Name == "AetDatabase")
            ?? throw new InvalidOperationException("在 MikuMikuLibrary 中找不到 AetDatabase 类型");

        object? db = null;
        try
        {
            using var stream = File.OpenRead(filePath);
            db = _streamLoadMethod.MakeGenericMethod(aetType).Invoke(null, new object[] { stream, true });

            var refs = new HashSet<int>();
            if (db?.GetType().GetProperty("AetSets")?.GetValue(db) is not System.Collections.IEnumerable sets)
                return refs;
            foreach (var set in sets)
            {
                if (set?.GetType().GetProperty("SpriteSetId")?.GetValue(set) is uint id)
                    refs.Add(unchecked((int)id));
            }
            return refs;
        }
        finally
        {
            if (db is IDisposable disposable)
                disposable.Dispose();
        }
    }

    public void ReplaceIdAndSave(string filePath, DbIdType type, int oldId, int newId,
                                Action<string>? aboutToWrite = null)
    {
        // Refuse when the file is not the kind this ID lives in. Saving a sprite
        // database through the texture writer silently discarded 83% of one mod's
        // data; this check alone would have stopped it.
        var declaredKind = KindFromFileName(filePath);
        var requiredKind = ResolveDbKind(type);
        // A file whose name says no database at all -- a model archive -- is not read as the one
        // this ID lives in either. Let through, undoing a Texture ID change by its record loaded
        // a model .farc as a texture database and failed inside the library with nothing but
        // "Exception has been thrown by the target of an invocation".
        if (declaredKind == DbKind.Unknown)
            throw new InvalidOperationException(
                $"{Path.GetFileName(filePath)} 不是 {requiredKind}，里面的 {type} ID 不能在这里改。");
        if (declaredKind != requiredKind)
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
            _ => throw new InvalidOperationException("不支持的类型")
        };

        if (_streamLoadMethod == null)
            throw new InvalidOperationException("MikuMikuLibrary 没有可用于修复的流式 Load 方法");

        // Both write paths below are past this point, so one call here covers them. Every check
        // that can refuse the write has already run, so this is not a backup taken in vain.
        aboutToWrite?.Invoke(filePath);

        // Snapshot for the post-write check below
        var idsBefore = IdsOf(Parse(filePath).IdSets, type).Count;

        // An object database in the layout mods ship is patched where the numbers sit: only the
        // set's ID and its objects' IDs change. A library save rewrites the whole file, and cannot
        // load the ones holding a set past 16 bits at all.
        if (requiredKind == DbKind.ObjectDatabase)
        {
            var original = File.ReadAllBytes(filePath);
            if (ClassicObjectDatabase.TryRead(original) is not null)
            {
                File.WriteAllBytes(filePath, ClassicObjectDatabase.ReplaceSetId(original, unchecked((uint)oldId), unchecked((uint)newId)));
                VerifyOrRollback(filePath, type, oldId, newId, idsBefore);
                return;
            }
        }

        var targetType = _assembly.GetTypes().First(t => t.Name == target);

        object? dbObject = null;
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read);
            var loadMethod = _streamLoadMethod.MakeGenericMethod(targetType);
            dbObject = loadMethod.Invoke(null, new object[] { fs, false });

            if (dbObject is null)
                throw new InvalidOperationException("无法载入数据库文件。");

            var changed = ReplaceIds(dbObject, type, oldId, newId);
            if (changed == 0)
                throw new InvalidOperationException($"文件中找不到 {type} 的 ID {oldId}。");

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
        DbIdType.Texture => DbKind.TextureDatabase,
        DbIdType.Sprite => DbKind.SpriteDatabase,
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
        // aet databases are deliberately unrecognised: nothing repairs aet IDs, so an
        // Unknown kind here means the候选 table is empty and MML never loads the file.
        return DbKind.Unknown;
    }

    internal static List<int> IdsOf(DbIdSets s, DbIdType type) => type switch
    {
        DbIdType.ObjectSet => s.ObjectSetIds,
        DbIdType.Texture => s.TextureIds,
        DbIdType.Sprite => s.SpriteIds,
        DbIdType.SpriteImage => s.SpriteImageIds,
        _ => new List<int>()
    };

    private static int TotalIds(DbIdSets s) =>
        s.ObjectSetIds.Count + s.TextureIds.Count + s.SpriteIds.Count;

    private static void ExtractIds(object dbObject, DbKind kind, DbIdSets idSets)
    {
        switch (kind)
        {
            case DbKind.ObjectDatabase:
                // Only the set IDs are globally unique. The objects inside a set are numbered
                // per set and restart at 0, so collecting them would report a clash between
                // every pair of mods that happen to ship a set at all.
                FillIds(dbObject, new[] { "ObjectSets", "ObjectSetInfos" }, idSets.ObjectSetIds);
                break;
            case DbKind.TextureDatabase:
                FillIds(dbObject, new[] { "Textures", "TextureInfos" }, idSets.TextureIds);
                break;
            case DbKind.SpriteDatabase:
                FillIds(dbObject, new[] { "SpriteSets", "SpriteSetInfos" }, idSets.SpriteIds);
                // The sprites inside each set are numbered game-wide too (see DbIdType.SpriteImage).
                foreach (var set in Children(dbObject, "SpriteSets", "SpriteSetInfos"))
                    FillIds(set, new[] { "Sprites", "SpriteInfos" }, idSets.SpriteImageIds);
                break;
        }
    }

    /// <summary>
    /// Hash every field of an entry except its Id, so a mod's entry can be compared against
    /// the base game's for the same Id. A mod shipping a whole copy of a vanilla database
    /// leaves thousands of entries untouched, and those must not be counted as claimants.
    /// </summary>
    private static void ExtractFingerprints(object dbObject, DbKind kind,
        Dictionary<(DbIdType Type, int Id), EntryFingerprint> output)
    {
        // The identity fields are the ones that say which asset slot an entry occupies, so a
        // mod keeping them while changing the rest is deliberately replacing that asset.
        switch (kind)
        {
            case DbKind.ObjectDatabase:
                FillFingerprints(dbObject, new[] { "ObjectSets", "ObjectSetInfos" }, DbIdType.ObjectSet,
                    new[] { "Name", "FileName", "TextureFileName", "ArchiveFileName" },
                    new[] { "Name", "ArchiveFileName" }, output, fileField: "ArchiveFileName");
                break;
            case DbKind.TextureDatabase:
                // A texture has no file of its own: it sits inside the object set that samples it.
                FillFingerprints(dbObject, new[] { "Textures", "TextureInfos" }, DbIdType.Texture,
                    new[] { "Name" }, new[] { "Name" }, output);
                break;
            case DbKind.SpriteDatabase:
                FillFingerprints(dbObject, new[] { "SpriteSets", "SpriteSetInfos" }, DbIdType.Sprite,
                    new[] { "Name", "FileName" }, new[] { "Name", "FileName" }, output, fileField: "FileName");
                foreach (var set in Children(dbObject, "SpriteSets", "SpriteSetInfos"))
                {
                    // A sprite is one picture inside its set's archive, so that archive stands for it.
                    var archive = set.GetType().GetProperty("FileName")?.GetValue(set) as string ?? "";
                    FillFingerprints(set, new[] { "Sprites", "SpriteInfos" }, DbIdType.SpriteImage,
                        new[] { "Name" }, new[] { "Name" }, output, files: archive);
                }
                break;
        }
    }

    /// <summary>The items of the first of the named collections the object has.</summary>
    private static IEnumerable<object> Children(object owner, params string[] collectionNames)
    {
        var prop = collectionNames.Select(n => owner.GetType().GetProperty(n)).FirstOrDefault(p => p is not null);
        if (prop?.GetValue(owner) is not System.Collections.IEnumerable items) yield break;
        foreach (var item in items)
            if (item is not null) yield return item;
    }

    private static void FillFingerprints(object dbObject, IEnumerable<string> collectionNames,
        DbIdType type, string[] fieldNames, string[] identityFields,
        Dictionary<(DbIdType Type, int Id), EntryFingerprint> output,
        string? fileField = null, string? files = null)
    {
        var collProp = collectionNames.Select(name => dbObject.GetType().GetProperty(name)).FirstOrDefault(p => p is not null);
        if (collProp is null) return;
        if (collProp.GetValue(dbObject) is not System.Collections.IEnumerable items) return;

        foreach (var item in items)
        {
            if (item is null) continue;
            if (!TryReadItemId(item, out var id)) continue;

            var itemType = item.GetType();
            var full = JoinFields(item, itemType, fieldNames);
            // For a texture the two field lists are the same, so the one string serves both
            // and the base game's 48000 entries do not pay for a second copy of it.
            var identity = ReferenceEquals(fieldNames, identityFields) || fieldNames.SequenceEqual(identityFields)
                ? full
                : JoinFields(item, itemType, identityFields);
            var ownFiles = files ?? (fileField is null ? ""
                : itemType.GetProperty(fileField)?.GetValue(item) as string ?? "");
            output[(type, id)] = new EntryFingerprint(full, identity, ownFiles);
        }
    }

    /// <summary>
    /// The named fields joined by a character no file name contains, so that "ab" and "c"
    /// cannot read the same as "a" and "bc".
    /// </summary>
    private static string JoinFields(object item, Type itemType, string[] fieldNames)
    {
        if (fieldNames.Length == 1)
            return itemType.GetProperty(fieldNames[0])?.GetValue(item)?.ToString() ?? "";

        var sb = new StringBuilder();
        foreach (var field in fieldNames)
        {
            sb.Append(itemType.GetProperty(field)?.GetValue(item)?.ToString() ?? "");
            sb.Append('');
        }
        return sb.ToString();
    }

    private static int ReplaceIds(object dbObject, DbIdType type, int oldId, int newId)
    {
        return type switch
        {
            DbIdType.ObjectSet => ReplaceIdsInCollection(dbObject, new[] { "ObjectSets", "ObjectSetInfos" }, oldId, newId),
            DbIdType.Texture => ReplaceIdsInCollection(dbObject, new[] { "Textures", "TextureInfos" }, oldId, newId),
            DbIdType.Sprite => ReplaceIdsInCollection(dbObject, new[] { "SpriteSets", "SpriteSetInfos" }, oldId, newId),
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
            if (TryReadItemId(item, out var id)) output.Add(id);
        }
    }

    private static PropertyInfo? IdProperty(Type itemType) =>
        itemType.GetProperty("Id") ?? itemType.GetProperty("ID");

    /// <summary>
    /// Read one entry's ID using the file's bit pattern rather than a checked conversion.
    /// Convert.ToInt32 threw on anything past int.MaxValue, and one throw cost the whole file:
    /// 52 sprite databases were dropped that way, taking their IDs out of conflict detection.
    /// </summary>
    private static bool TryReadItemId(object item, out int id)
    {
        id = 0;
        var idProp = IdProperty(item.GetType());
        if (idProp is null) return false;
        if (IdAsInt(idProp.GetValue(item)) is not { } parsed) return false;
        id = parsed;
        return true;
    }

    /// <summary>An ID as this code carries it: the file's bits, not a checked conversion.</summary>
    private static int? IdAsInt(object? raw) => raw switch
    {
        int i => i,
        uint u => unchecked((int)u),
        long l => unchecked((int)l),
        ulong u => unchecked((int)u),
        IConvertible c => TryConvertible(c),
        _ => int.TryParse(raw?.ToString(), out var parsed) ? parsed : null
    };

    private static int? TryConvertible(IConvertible value)
    {
        try { return unchecked((int)Convert.ToInt64(value)); }
        catch (OverflowException) { return null; }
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
            var idProp = IdProperty(item.GetType());
            if (idProp?.CanWrite != true) continue;
            // The same bit pattern the reader uses, for the same reason: these IDs are uint
            // in the file and int in here, so a set at 3362959152 reads as -932008144. Parsing
            // the text "3362959152" into an int fails, and every sprite set past int.MaxValue
            // was unmovable for it -- a mod's SPR_CMNITM_THMB entry came back as "not found".
            if (IdAsInt(idProp.GetValue(item)) is not { } currentId || currentId != oldId) continue;

            object converted = idProp.PropertyType == typeof(int) ? newId
                : idProp.PropertyType == typeof(uint) ? unchecked((uint)newId)
                : Convert.ChangeType(newId, idProp.PropertyType);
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

        throw new InvalidOperationException("MikuMikuLibrary 没有可用的保存接口。");
    }
}
