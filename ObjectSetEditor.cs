using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Collections;
using System.Reflection;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace DivaScanner.WinForms;

/// <summary>
/// Reads and rewrites the object sets inside a mod's .farc archives.
///
/// A texture ID lives in three places at once: the tex_db entry, the object set's TextureIds
/// list, and every material that samples that texture. Renumbering only the database leaves
/// the models pointing at an ID that is no longer theirs, so the texture is lost while the
/// repair reports success. The texture file itself stores no IDs -- its entries are positional,
/// matched to TextureIds by index -- so it never has to be rewritten, which matters because it
/// is routinely the largest file in the archive.
///
/// The bundled MikuMikuLibrary 2.2.0 inflates only the first gzip member of a FArC entry,
/// yielding roughly an eighth of the data and making the object set unreadable. Only reading
/// is affected -- its writer round-trips correctly -- so the archive header is parsed here and
/// the payload inflated with GZipStream, which reads every concatenated member.
/// </summary>
public static class ObjectSetEditor
{
    /// <summary>
    /// One file inside a FARC archive, as described by the archive header. Flags only carry
    /// meaning for the 'FARC' variant, where each entry states for itself whether it is
    /// compressed (bit 2) and encrypted (bit 4).
    /// </summary>
    public sealed record FarcEntry(string Name, int Offset, int Compressed, int Uncompressed, int Flags = 0);

    /// <summary>
    /// A farc whose table stops before its own end says it does. ReadHeader used to hand back the
    /// entries read so far, and every caller took them for the whole archive: a picture past the
    /// break read as missing, a file past it was never rewritten.
    /// Valid FARC archives always yield the full entry count declared in the header; a truncated
    /// archive has trailing entries lying past the end of the file.
    /// </summary>
    public sealed class FarcTableException(string message) : IOException(message);

    /// <summary>An object set shipped by a mod, and the texture IDs it asks for.</summary>
    public sealed class ModObjectSet
    {
        public string FarcPath { get; init; } = "";
        public string EntryName { get; init; } = "";
        /// <summary>Every texture ID this model references, from TextureIds and its materials.</summary>
        public HashSet<uint> TextureIds { get; init; } = new();
    }

    // ==================== MikuMikuLibrary reflection ====================

    private static readonly object Gate = new();
    private static bool _initialised;
    private static Assembly? _assembly;
    private static Type? _objectSetType, _farcType, _materialTextureType;
    private static MethodInfo? _loadFromStream;

    internal static bool EnsureMml(Action<string>? log)
    {
        lock (Gate)
        {
            if (_initialised) return _assembly != null;
            _initialised = true;
            try
            {
                _assembly = Assembly.Load("MikuMikuLibrary");
                var binaryFile = _assembly.GetTypes().First(t => t.Name == "BinaryFile");
                _loadFromStream = binaryFile
                    .GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .First(m => m.Name == "Load" && m.IsGenericMethodDefinition
                                && m.GetParameters().Length == 2
                                && m.GetParameters()[0].ParameterType == typeof(Stream));
                _objectSetType = _assembly.GetTypes().First(t => t.Name == "ObjectSet");
                _farcType = _assembly.GetTypes().First(t => t.Name == "FarcArchive");
                _materialTextureType = _assembly.GetTypes().First(t => t.Name == "MaterialTexture");
            }
            catch (Exception ex)
            {
                log?.Invoke($"[ERROR] MikuMikuLibrary unavailable for object sets: {ex.Message}");
                _assembly = null;
            }
            return _assembly != null;
        }
    }

    // ==================== FARC ====================

    /// <summary>
    /// Parse a FARC header. Fields are big-endian. 'FArc' stores entries verbatim as
    /// (name, offset, size); 'FArC' gzips each one and adds the uncompressed size; 'FARC'
    /// encrypts the table as well and is handled in ReadEncryptedHeader. Anything else
    /// returns an empty list.
    ///
    /// The whole table or FarcTableException: a table that stops before its stated end is never
    /// handed back in part. A 12-byte FArc / FArC is a complete, empty archive -- mods ship eight
    /// of them to blank a game file out -- and reads as no entries.
    /// </summary>
    public static (string Magic, List<FarcEntry> Entries) ReadHeader(byte[] farc, string where)
    {
        var entries = new List<FarcEntry>();
        if (farc.Length < 4) return ("", entries);

        var magic = Encoding.ASCII.GetString(farc, 0, 4);
        if (magic == "FARC") return ReadEncryptedHeader(farc, where);
        if (magic != "FArc" && magic != "FArC" && magic != "FARC") return (magic, entries);

        FarcTableException CutShort() => new($"'{where}' 的目录在第 {entries.Count + 1} 项中断，读不全。");
        if (farc.Length < 12) throw CutShort();

        int Be(int o) => (int)BinaryPrimitives.ReadUInt32BigEndian(farc.AsSpan(o, 4));

        int headerSize = Be(4);
        int o = 12;
        while (o < headerSize + 8)
        {
            int end = Array.IndexOf(farc, (byte)0, o);
            if (end < 0 || end <= o) throw CutShort();

            var name = Encoding.ASCII.GetString(farc, o, end - o);
            o = end + 1;
            if (o + 8 > farc.Length) throw CutShort();

            int offset = Be(o); o += 4;
            int compressed = Be(o); o += 4;
            int uncompressed = compressed;
            if (magic == "FArC")
            {
                if (o + 4 > farc.Length) throw CutShort();
                uncompressed = Be(o); o += 4;
            }

            if (offset < 0 || compressed < 0 || offset + compressed > farc.Length) throw CutShort();
            entries.Add(new FarcEntry(name, offset, compressed, uncompressed));
        }
        return (magic, entries);
    }

    /// <summary>
    /// The padding boundary the archive was built with, held at offset 8 of an FArc/FArC
    /// header. MikuMikuLibrary's writer defaults to 16, but plenty of mods ship archives
    /// packed at 1, and repacking one at a different boundary moves every entry in the file.
    /// Returns 0 when there is no alignment to preserve, which includes the encrypted FARC
    /// form -- that header is laid out differently and the library owns the choice there.
    /// </summary>
    public static int ReadAlignment(byte[] farc)
    {
        if (farc.Length < 16) return 0;

        var magic = Encoding.ASCII.GetString(farc, 0, 4);
        if (magic != "FArc" && magic != "FArC") return 0;

        var alignment = BinaryPrimitives.ReadUInt32BigEndian(farc.AsSpan(8, 4));
        return alignment is 0 or > int.MaxValue ? 0 : (int)alignment;
    }

    /// <summary>
    /// The key Future Tone archives are encrypted with, read out of MikuMikuLibrary's own
    /// FarcArchive.CreateAesManagedForFT. Mega Mix+ mods that ship 'FARC' archives use it for
    /// both the file table and every entry.
    /// </summary>
    private static readonly byte[] FutureToneKey =
    {
        0x13, 0x72, 0xD5, 0x7B, 0x6E, 0x9E, 0x31, 0xEB,
        0xA2, 0x39, 0xB8, 0x3C, 0x15, 0x57, 0xC6, 0xBB
    };

    private static byte[] DecryptFt(byte[] source, int offset, int length, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = FutureToneKey;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.Zeros;
        aes.IV = iv;
        using var decryptor = aes.CreateDecryptor();
        return decryptor.TransformFinalBlock(source, offset, length);
    }

    /// <summary>
    /// The 'FARC' variant. The signature is a format version, not a statement about
    /// encryption: the archive flags at offset 8 say that, with bit 2 for compression and
    /// bit 4 for encryption. When bit 4 is set, a 16-byte IV follows the flags and everything
    /// after it is AES-128-CBC, the file table included -- which is why reading it as plain
    /// bytes yields noise. Otherwise the table sits there in the clear. Either way the table
    /// holds alignment, format, entry count, reserved, then entries of
    /// (name, offset, compressed size, uncompressed size, flags).
    /// </summary>
    private static (string Magic, List<FarcEntry> Entries) ReadEncryptedHeader(byte[] farc, string where)
    {
        var entries = new List<FarcEntry>();
        FarcTableException CutShort() => new($"'{where}' 的目录在第 {entries.Count + 1} 项中断，读不全。");
        if (farc.Length < 48) throw CutShort();

        int headerSize = (int)BinaryPrimitives.ReadUInt32BigEndian(farc.AsSpan(4, 4));
        int archiveFlags = (int)BinaryPrimitives.ReadUInt32BigEndian(farc.AsSpan(8, 4));
        bool encrypted = (archiveFlags & 4) != 0;

        byte[] table;
        if (encrypted)
        {
            int tableLength = headerSize - 8 - 16;
            tableLength -= tableLength % 16;
            if (tableLength <= 0 || 32 + tableLength > farc.Length) throw CutShort();
            try
            {
                table = DecryptFt(farc, 32, tableLength, farc.AsSpan(16, 16).ToArray());
            }
            catch (Exception ex)
            {
                throw new FarcTableException($"'{where}' 的目录解不开：{ex.Message}");
            }
        }
        else
        {
            int tableLength = headerSize - 8;
            if (tableLength <= 16 || 16 + tableLength > farc.Length) throw CutShort();
            table = farc.AsSpan(16, tableLength).ToArray();
        }

        int Be(int o) => (int)BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(o, 4));

        int count = Be(8);
        int o = 16;
        for (int i = 0; i < count; i++)
        {
            int end = Array.IndexOf(table, (byte)0, o);
            if (end < 0 || end <= o) break;

            var name = Encoding.ASCII.GetString(table, o, end - o);
            o = end + 1;
            if (o + 16 > table.Length) break;

            int offset = Be(o), compressed = Be(o + 4), uncompressed = Be(o + 8), entryFlags = Be(o + 12);
            o += 16;

            if (offset < 0 || compressed < 0 || offset + compressed > farc.Length) break;
            entries.Add(new FarcEntry(name, offset, compressed, uncompressed, entryFlags));
        }

        // Not every archive puts its entries at the same place: some carry extra header fields
        // ahead of them, which throws a fixed-offset read out by a few bytes. The entries
        // themselves are unmistakable -- a printable name, then four big-endian fields that
        // have to describe a region inside this file -- so look for that shape instead.
        var found = entries.Count > 0 ? entries : ScanTableForEntries(table, farc.Length);
        // The table states how many entries it holds; valid FARC files give exactly
        // that many. Fewer is a table cut short, not a smaller archive.
        if (found.Count < count)
            throw new FarcTableException($"'{where}' 的目录写着 {count} 项，只读出 {found.Count} 项，读不全。");
        return ("FARC", found);
    }

    private static List<FarcEntry> ScanTableForEntries(byte[] table, int archiveLength)
    {
        var entries = new List<FarcEntry>();
        int o = 0;

        while (o < table.Length)
        {
            // A name is a run of printable ASCII ending in NUL, long enough to be a file name.
            int start = o;
            while (start < table.Length && (table[start] < 32 || table[start] > 126)) start++;
            int end = start;
            while (end < table.Length && table[end] >= 32 && table[end] <= 126) end++;

            if (end >= table.Length || end - start < 5) { o = end + 1; continue; }
            if (table[end] != 0) { o = end + 1; continue; }
            if (end + 1 + 16 > table.Length) break;

            int p = end + 1;
            int Be(int at) => (int)BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(at, 4));
            int offset = Be(p), compressed = Be(p + 4), uncompressed = Be(p + 8), flags = Be(p + 12);

            bool plausible = offset > 0 && compressed > 0
                             && (long)offset + compressed <= archiveLength
                             && uncompressed >= 0 && uncompressed <= 512 * 1024 * 1024;
            if (plausible)
            {
                entries.Add(new FarcEntry(Encoding.ASCII.GetString(table, start, end - start),
                                          offset, compressed, uncompressed, flags));
                o = p + 16;
            }
            else
            {
                o = end + 1;
            }
        }
        return entries;
    }

    /// <summary>The archive's four-byte signature, without reading the rest of the file.</summary>
    private static string PeekMagic(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> head = stackalloc byte[4];
        return stream.Read(head) < 4 ? "" : Encoding.ASCII.GetString(head);
    }

    /// <summary>Whether the archive sits under a rom\objset folder where the game keeps object sets.</summary>
    private static bool IsObjectSetFolder(string path)
    {
        var dir = Path.GetDirectoryName(path);
        while (!string.IsNullOrEmpty(dir))
        {
            var parent = Path.GetDirectoryName(dir);
            if (string.Equals(Path.GetFileName(dir), "objset", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetFileName(parent), "rom", StringComparison.OrdinalIgnoreCase))
                return true;
            dir = parent;
        }
        return false;
    }

    /// <summary>Decompressed contents of one archive entry.</summary>
    public static byte[] Extract(byte[] farc, string magic, FarcEntry entry)
    {
        if (magic == "FARC")
        {
            byte[] plain;
            if ((entry.Flags & 4) != 0)
            {
                // An encrypted entry starts with its own IV; the rest is CBC, and gzip
                // underneath that when it is compressed as well -- which is what
                // MikuMikuLibrary gets wrong, since its inflate stops after the first member.
                int payload = entry.Compressed - 16;
                payload -= payload % 16;
                if (payload <= 0)
                    throw new InvalidOperationException($"条目 '{entry.Name}' 太短，不可能是加密数据。");

                plain = DecryptFt(farc, entry.Offset + 16, payload, farc.AsSpan(entry.Offset, 16).ToArray());
            }
            else
            {
                plain = farc.AsSpan(entry.Offset, entry.Compressed).ToArray();
            }

            if (plain.Length < 2 || plain[0] != 0x1F || plain[1] != 0x8B)
                return entry.Uncompressed > 0 && entry.Uncompressed <= plain.Length
                    ? plain.AsSpan(0, entry.Uncompressed).ToArray()
                    : plain;

            using var encrypted = new MemoryStream(plain);
            using var inflate = new GZipStream(encrypted, CompressionMode.Decompress);
            var plainOutput = new MemoryStream(Math.Max(entry.Uncompressed, 4096));
            try
            {
                inflate.CopyTo(plainOutput);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"无法解压 '{entry.Name}'：{ex.Message}", ex);
            }
            return plainOutput.ToArray();
        }

        if (magic != "FArC") return farc.AsSpan(entry.Offset, entry.Compressed).ToArray();

        using var source = new MemoryStream(farc, entry.Offset, entry.Compressed);
        using var gzip = new GZipStream(source, CompressionMode.Decompress);
        var output = new MemoryStream(Math.Max(entry.Uncompressed, 4096));
        try
        {
            gzip.CopyTo(output);
        }
        catch (Exception ex)
        {
            // Name the entry: "unsupported compression method" on its own says nothing about
            // which of a mod's archives could not be opened.
            throw new InvalidOperationException($"无法解压 '{entry.Name}'：{ex.Message}", ex);
        }
        return output.ToArray();
    }

    // ==================== object sets ====================

    /// <summary>
    /// Every object set the mod ships, with the texture IDs it references. An archive or
    /// entry that cannot be read is reported through <paramref name="unreadable"/> rather
    /// than skipped silently: a repair must refuse rather than guess when a model it would
    /// have to update is unreadable.
    /// </summary>
    public static List<ModObjectSet> Scan(string modDir, List<string> unreadable, Action<string>? log = null)
    {
        var found = new List<ModObjectSet>();
        if (!EnsureMml(log) || !Directory.Exists(modDir)) return found;

        foreach (var farcPath in ModFileCopies.FindUnder(modDir, "", "*.farc"))
        {
            // Peek before loading: a mod's largest archives are its physics data, routinely
            // over 10 MB, and none of them hold an object set.
            string magic;
            try { magic = PeekMagic(farcPath); }
            catch (Exception ex) { unreadable.Add($"{Path.GetFileName(farcPath)}: {ex.Message}"); continue; }

            if (magic != "FArc" && magic != "FArC" && magic != "FARC")
            {
                // The encrypted FARC variant cannot be read here. That only blocks a repair
                // when the archive could have held an object set, and the game keeps those
                // under rom/objset -- across this mods folder the variant is otherwise used
                // for physics data and sprites, which never name a texture ID. Refusing on
                // those would block 215 mods instead of the 8 that genuinely hide a model.
                if (IsObjectSetFolder(farcPath))
                    unreadable.Add($"{Path.GetFileName(farcPath)}: unrecognised archive (magic '{magic}')");
                continue;
            }

            byte[] bytes;
            try { bytes = File.ReadAllBytes(farcPath); }
            catch (Exception ex) { unreadable.Add($"{Path.GetFileName(farcPath)}: {ex.Message}"); continue; }

            // A table cut short is treated as no table: refused over where object sets live, and
            // passed over elsewhere, where it holds physics data, animation or sprites and no
            // texture ID -- e.g. truncated archives under rom\auth_3d.
            List<FarcEntry> entries;
            try { (_, entries) = ReadHeader(bytes, farcPath); }
            catch (FarcTableException ex)
            {
                if (IsObjectSetFolder(farcPath)) unreadable.Add(ex.Message);
                continue;
            }
            if (entries.Count == 0)
            {
                // No entries can mean empty rather than broken: EFFSTGNS113.farc is twelve
                // bytes of header and nothing else. Either way it holds no object set, so it
                // is only worth refusing over where object sets live.
                if (IsObjectSetFolder(farcPath))
                    unreadable.Add($"{Path.GetFileName(farcPath)}: archive header could not be parsed");
                continue;
            }

            foreach (var entry in entries)
            {
                if (!entry.Name.EndsWith("_obj.bin", StringComparison.OrdinalIgnoreCase)) continue;

                try
                {
                    var data = Extract(bytes, magic, entry);
                    var set = LoadObjectSet(data);
                    found.Add(new ModObjectSet
                    {
                        FarcPath = farcPath,
                        EntryName = entry.Name,
                        TextureIds = CollectTextureIds(set)
                    });
                }
                catch (Exception ex)
                {
                    var inner = ex is TargetInvocationException tie ? tie.InnerException : ex;
                    unreadable.Add($"{Path.GetFileName(farcPath)}/{entry.Name}: {inner?.Message}");
                }
            }
        }
        return found;
    }

    private static object LoadObjectSet(byte[] data)
    {
        var stream = new MemoryStream(data);
        return _loadFromStream!.MakeGenericMethod(_objectSetType!).Invoke(null, new object[] { stream, true })!;
    }

    private static HashSet<uint> CollectTextureIds(object objectSet)
    {
        var ids = new HashSet<uint>();

        if (_objectSetType!.GetProperty("TextureIds")!.GetValue(objectSet) is IEnumerable list)
            foreach (var id in list)
                if (id != null) ids.Add(Convert.ToUInt32(id));

        foreach (var materialTexture in MaterialTextures(objectSet))
        {
            var value = _materialTextureType!.GetProperty("TextureId")!.GetValue(materialTexture);
            if (value != null) ids.Add(Convert.ToUInt32(value));
        }
        return ids;
    }

    /// <summary>Every MaterialTexture of every material of every object in the set.</summary>
    private static IEnumerable<object> MaterialTextures(object objectSet)
    {
        if (_objectSetType!.GetProperty("Objects")!.GetValue(objectSet) is not IEnumerable objects)
            yield break;

        foreach (var obj in objects)
        {
            if (obj == null) continue;
            if (obj.GetType().GetProperty("Materials")?.GetValue(obj) is not IEnumerable materials) continue;

            foreach (var material in materials)
            {
                if (material == null) continue;
                if (material.GetType().GetProperty("MaterialTextures")?.GetValue(material) is not IEnumerable textures)
                    continue;

                foreach (var materialTexture in textures)
                    if (materialTexture != null) yield return materialTexture;
            }
        }
    }

    // ==================== rewriting ====================

    /// <summary>
    /// Point every reference to <paramref name="oldId"/> at <paramref name="newId"/> across the
    /// mod's object sets, and repack the archives that changed. Returns the archives it wrote.
    /// Callers must back those up first; <see cref="Scan"/> tells them which ones in advance.
    ///
    /// Each archive is rebuilt into a temporary file and read back with our own reader before
    /// it replaces the original, so a write that MikuMikuLibrary got wrong cannot reach the
    /// mod folder.
    /// </summary>
    /// <param name="aboutToWrite">
    /// Called with each archive's path immediately before it is replaced, so the caller can back
    /// it up. Which archives get rewritten is decided here, from what is inside them; a caller
    /// that works the list out beforehand by its own reading can disagree, and an archive it did
    /// not expect would be rewritten with no backup behind it and nothing able to put it back.
    /// </param>
    public static List<string> ReplaceTextureId(string modDir, uint oldId, uint newId,
        Action<string>? log = null, Action<string>? aboutToWrite = null)
    {
        var written = new List<string>();
        if (!EnsureMml(log) || !Directory.Exists(modDir)) return written;

        foreach (var farcPath in ModFileCopies.FindUnder(modDir, "", "*.farc"))
        {
            var magic = PeekMagic(farcPath);
            if (magic != "FArc" && magic != "FArC" && magic != "FARC")
            {
                // Scan already refused the repair if such an archive could have held an object
                // set; anywhere else it is physics data or sprites and has no texture IDs.
                if (IsObjectSetFolder(farcPath))
                    throw new InvalidOperationException(
                        $"Cannot rewrite '{Path.GetFileName(farcPath)}': unrecognised archive (magic '{magic}').");
                continue;
            }

            var bytes = File.ReadAllBytes(farcPath);
            // As in Scan: a table cut short blocks the rewrite only where object sets live.
            List<FarcEntry> entries;
            try { (_, entries) = ReadHeader(bytes, farcPath); }
            catch (FarcTableException) when (!IsObjectSetFolder(farcPath)) { continue; }
            if (entries.Count == 0)
            {
                if (IsObjectSetFolder(farcPath))
                    throw new InvalidOperationException(
                        $"Cannot rewrite '{Path.GetFileName(farcPath)}': archive header could not be parsed.");
                continue;
            }

            // Only an object set can name a texture. Everything else in the archive is read
            // purely to be put back unchanged, so none of it is touched until this archive is
            // known to need rewriting at all -- a mod's physics archives run to tens of
            // megabytes and hold nothing that could reference a texture, and unpacking them
            // for nothing is how a batch repair died on an entry it never had to read.
            var objectSets = entries
                .Where(e => e.Name.EndsWith("_obj.bin", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (objectSets.Count == 0) continue;

            var updated = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in objectSets)
            {
                var original = Extract(bytes, magic, entry);
                var set = LoadObjectSet(original);
                var asLoaded = SaveObjectSet(set);
                if (Retarget(set, oldId, newId) == 0) continue;
                var retargeted = SaveObjectSet(set);

                updated[entry.Name] = PatchTextureIds(original, asLoaded, retargeted, oldId, newId,
                    $"{Path.GetFileName(farcPath)}/{entry.Name}");
                log?.Invoke($"[MODEL] {Path.GetFileName(farcPath)}/{entry.Name}: {oldId} -> {newId}");
            }

            if (updated.Count == 0) continue;

            // Now the rest of the archive has to come out so that it can go back in.
            var payloads = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
                payloads[entry.Name] = updated.TryGetValue(entry.Name, out var rewritten)
                    ? rewritten
                    : Extract(bytes, magic, entry);

            var temp = farcPath + ".tmp";
            try
            {
                var alignment = ReadAlignment(bytes);
                Repack(temp, magic != "FArc", entries.Select(e => e.Name), payloads, alignment);
                VerifyRepack(temp, entries.Select(e => e.Name).ToList(), payloads, alignment);
                aboutToWrite?.Invoke(farcPath);
                File.Move(temp, farcPath, overwrite: true);
                written.Add(farcPath);
            }
            catch
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                throw;
            }
        }
        return written;
    }

    /// <summary>Replace the ID in the set's texture list and in every material that samples it.</summary>
    /// <summary>
    /// Change the texture IDs in the model's own bytes and nothing else.
    ///
    /// Saving a model back through MikuMikuLibrary rewrites all of it: floats lose their last
    /// bit, a zero-length normal comes back as NaN, and some models are laid out again at a
    /// different size. None of that is ours to change, and a repair that does it hands the game
    /// a model its author never shipped. So the library is only asked where the IDs sit: the
    /// model saved as loaded and saved retargeted differ exactly at the ID fields, and those
    /// positions are patched into the original bytes. When the library's layout does not line
    /// up with the original, the positions are found by probing the original instead
    /// (<see cref="PatchTextureIdsByProbing"/>).
    /// </summary>
    private static byte[] PatchTextureIds(byte[] original, byte[] asLoaded, byte[] retargeted,
        uint oldId, uint newId, string where)
    {
        if (asLoaded.Length != retargeted.Length || asLoaded.Length != original.Length)
            return PatchTextureIdsByProbing(original, retargeted, oldId, newId, where);

        byte[] Le(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); return b; }
        byte[] Be(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); return b; }
        var (oldLe, newLe, oldBe, newBe) = (Le(oldId), Le(newId), Be(oldId), Be(newId));

        var patched = (byte[])original.Clone();
        int fields = 0;
        for (int i = 0; i < asLoaded.Length; i++)
        {
            if (asLoaded[i] == retargeted[i]) continue;

            // The first byte that differs lies somewhere inside a 4-byte ID field.
            int start = -1;
            byte[]? replacement = null, expected = null;
            for (int j = Math.Max(0, i - 3); j <= i && j + 4 <= asLoaded.Length; j++)
            {
                var before = asLoaded.AsSpan(j, 4);
                var after = retargeted.AsSpan(j, 4);
                if (before.SequenceEqual(oldLe) && after.SequenceEqual(newLe)) { (start, expected, replacement) = (j, oldLe, newLe); break; }
                if (before.SequenceEqual(oldBe) && after.SequenceEqual(newBe)) { (start, expected, replacement) = (j, oldBe, newBe); break; }
            }
            if (start < 0)
                throw new InvalidOperationException(
                    $"Cannot change texture {oldId} in '{where}' in place: retargeting changed byte {i}, " +
                    $"which is not part of a texture ID field.");
            if (!original.AsSpan(start, 4).SequenceEqual(expected))
                throw new InvalidOperationException(
                    $"Cannot change texture {oldId} in '{where}' in place: offset {start} holds " +
                    $"{Convert.ToHexString(original, start, 4)} in the original rather than the texture ID.");

            replacement!.CopyTo(patched, start);
            fields++;
            i = start + 3;
        }

        if (fields == 0)
            throw new InvalidOperationException($"在 '{where}' 中改写 Texture {oldId} 没有改动任何字节。");

        // Read the result back: it must reference exactly what the original did, with the one ID swapped.
        var want = CollectTextureIds(LoadObjectSet(original));
        want.Remove(oldId);
        want.Add(newId);
        if (!CollectTextureIds(LoadObjectSet(patched)).SetEquals(want))
            throw new InvalidOperationException(
                $"Patched '{where}' does not reference the textures it should after changing {oldId} to {newId}.");

        return patched;
    }

    /// <summary>
    /// Change the texture IDs of a model MikuMikuLibrary lays out differently from the original, so
    /// comparing its two saves says nothing about the original's byte positions.
    ///
    /// Every place the ID's bytes occur in the original is tried on its own: the number is written
    /// there and the model read back. Where the library now sees the new texture, the place is a
    /// texture reference. Where it reads a different model without the new texture, the bytes were
    /// other data that happened to equal the ID, and are left alone. Where it reads exactly the same
    /// model, the place lies in a part the library does not read, and whether the game reads a
    /// texture there cannot be told -- so the repair is refused rather than guessed.
    ///
    /// The accepted places are patched together, and the result must read back as precisely the
    /// original with the one texture swapped: saved, it equals the retargeted original's save.
    /// </summary>
    private static byte[] PatchTextureIdsByProbing(byte[] original, byte[] retargeted, uint oldId, uint newId, string where)
    {
        byte[] Le(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); return b; }
        byte[] Be(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); return b; }
        var (oldLe, oldBe) = (Le(oldId), Be(oldId));
        var asLoaded = SaveObjectSet(LoadObjectSet(original));

        var accepted = new List<(int Position, byte[] Bytes)>();
        for (int i = 0; i + 4 <= original.Length; i++)
        {
            var window = original.AsSpan(i, 4);
            byte[] replacement;
            if (window.SequenceEqual(oldLe)) replacement = Le(newId);
            else if (window.SequenceEqual(oldBe)) replacement = Be(newId);
            else continue;

            var trial = (byte[])original.Clone();
            replacement.CopyTo(trial, i);
            object reloaded;
            try
            {
                reloaded = LoadObjectSet(trial);
            }
            catch
            {
                continue;   // the change broke the read: those bytes were structure, not a texture
            }

            if (CollectTextureIds(reloaded).Contains(newId))
            {
                accepted.Add((i, replacement));
                i += 3;
                continue;
            }

            if (SaveObjectSet(reloaded).AsSpan().SequenceEqual(asLoaded))
                throw new InvalidOperationException(
                    $"Cannot change texture {oldId} in '{where}': byte {i} holds that number in a part of the model " +
                    "MikuMikuLibrary does not read, so whether the game reads a texture there cannot be told.");
        }

        if (accepted.Count == 0)
            throw new InvalidOperationException($"无法在 '{where}' 中改写 Texture {oldId}：文件里没有一处读回来是该 Texture。");

        var patched = (byte[])original.Clone();
        foreach (var (position, bytes) in accepted) bytes.CopyTo(patched, position);

        if (!SaveObjectSet(LoadObjectSet(patched)).AsSpan().SequenceEqual(retargeted))
            throw new InvalidOperationException(
                $"Patched '{where}' does not read back as the original with texture {oldId} changed to {newId}.");

        return patched;
    }

    private static int Retarget(object objectSet, uint oldId, uint newId)
    {
        int hits = 0;

        if (_objectSetType!.GetProperty("TextureIds")!.GetValue(objectSet) is IList list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] == null || Convert.ToUInt32(list[i]) != oldId) continue;
                list[i] = Convert.ChangeType(newId, list[i]!.GetType());
                hits++;
            }
        }

        var idProp = _materialTextureType!.GetProperty("TextureId")!;
        foreach (var materialTexture in MaterialTextures(objectSet))
        {
            var value = idProp.GetValue(materialTexture);
            if (value == null || Convert.ToUInt32(value) != oldId) continue;
            idProp.SetValue(materialTexture, Convert.ChangeType(newId, value.GetType()));
            hits++;
        }
        return hits;
    }

    private static byte[] SaveObjectSet(object objectSet)
    {
        var save = _objectSetType!.GetMethod("Save", BindingFlags.Public | BindingFlags.Instance,
            new[] { typeof(Stream), typeof(bool) });
        if (save != null)
        {
            using var ms = new MemoryStream();
            save.Invoke(objectSet, new object[] { ms, true });
            return ms.ToArray();
        }

        var savePath = _objectSetType.GetMethod("Save", BindingFlags.Public | BindingFlags.Instance,
            new[] { typeof(string) }) ?? throw new InvalidOperationException("ObjectSet 没有 Save 方法。");
        var temp = Path.GetTempFileName();
        try
        {
            savePath.Invoke(objectSet, new object[] { temp });
            return File.ReadAllBytes(temp);
        }
        finally
        {
            try { File.Delete(temp); } catch { }
        }
    }

    // ==================== customize items ====================

    /// <summary>
    /// Accessories name their object set by number: `cstm_item.N.obj_id=51509`. Renumbering an
    /// object set without following the reference turns the accessory into a pointer to
    /// nothing, and says nothing about it -- 18 mods here do this, and 37 repairs had already
    /// broken one before the check existed.
    /// </summary>
    /// <remarks>
    /// Only spaces and tabs count as padding, and whatever trails the number is captured so it
    /// can go back. These tables use CRLF, and in multiline mode `$` sits before the LF, so a
    /// `\s*$` tail swallows the CR -- the rewritten line came out LF-only while every other
    /// line stayed CRLF. Mods with a table rewritten that way kept the game from starting.
    /// </remarks>
    private static readonly Regex ObjIdLine = new(@"^([ \t]*cstm_item\.\d+\.obj_id[ \t]*=[ \t]*)(\d+)([ \t]*\r?)$",
        RegexOptions.Compiled | RegexOptions.Multiline);

    private static IEnumerable<string> CustomizeTables(string modDir) =>
        ModFileCopies.Find(modDir, "", "*gm_customize_item_tbl*.farc");

    /// <summary>
    /// Which costume item numbers this mod's accessories point at, and from which file.
    ///
    /// cstm_item.N.obj_id names an item.N.no, not an object set ID. Across this mods folder 1329
    /// of 1420 obj_id values (93%) are numbers the same mod's own chritm_prop table defines; on
    /// six mods the tool has never touched, every one of them is. The rest point at the base
    /// game's items. See docs/diva-file-formats.md.
    /// </summary>
    public static Dictionary<string, HashSet<int>> AccessoryItemRefs(string modDir)
    {
        var found = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(modDir)) return found;

        foreach (var table in CustomizeTables(modDir))
        {
            var bytes = File.ReadAllBytes(table);
            var (magic, entries) = ReadHeader(bytes, table);
            var ids = new HashSet<int>();

            foreach (var entry in entries)
            {
                foreach (Match match in ObjIdLine.Matches(Encoding.UTF8.GetString(Extract(bytes, magic, entry))))
                    if (int.TryParse(match.Groups[2].Value, out var id)) ids.Add(id);
            }

            if (ids.Count > 0) found[table] = ids;
        }
        return found;
    }

    /// <summary>
    /// Repoint every accessory that named costume item <paramref name="oldId"/> at the new
    /// number. Returns the archives rewritten, for the repair record.
    /// </summary>
    /// <param name="aboutToWrite">
    /// Called with each archive's path immediately before it is replaced, so the caller can back
    /// it up. Which archives get rewritten is decided here, from what is inside them; a caller
    /// that works the list out beforehand by its own reading can disagree, and an archive it did
    /// not expect would be rewritten with no backup behind it and nothing able to put it back.
    /// </param>
    public static List<string> RepointAccessoriesAtItem(string modDir, int oldId, int newId,
        Action<string>? log = null, Action<string>? aboutToWrite = null)
    {
        var written = new List<string>();
        if (!EnsureMml(log) || !Directory.Exists(modDir)) return written;

        foreach (var table in CustomizeTables(modDir))
        {
            var bytes = File.ReadAllBytes(table);
            var (magic, entries) = ReadHeader(bytes, table);
            if (entries.Count == 0)
                throw new InvalidOperationException(
                    $"Cannot rewrite '{Path.GetFileName(table)}': its header could not be parsed.");

            var payloads = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            int hits = 0;

            foreach (var entry in entries)
            {
                var raw = Extract(bytes, magic, entry);
                var text = Encoding.UTF8.GetString(raw);
                int here = 0;
                var updated = ObjIdLine.Replace(text, match =>
                {
                    if (!int.TryParse(match.Groups[2].Value, out var id) || id != oldId) return match.Value;
                    here++;
                    return match.Groups[1].Value + newId.ToString() + match.Groups[3].Value;
                });

                // The only change allowed is the digits. Anything else -- a line ending, padding --
                // means the rewrite touched bytes it had no business touching.
                int perHit = newId.ToString().Length - oldId.ToString().Length;
                if (updated.Length - text.Length != here * perHit)
                    throw new InvalidOperationException(
                        $"Rewriting '{Path.GetFileName(table)}/{entry.Name}' changed more than the object set " +
                        $"numbers ({text.Length} -> {updated.Length} chars for {here} reference(s)).");

                hits += here;
                payloads[entry.Name] = here == 0
                    ? raw
                    : Encoding.UTF8.GetBytes(updated);
            }

            if (hits == 0) continue;

            var temp = table + ".tmp";
            try
            {
                var alignment = ReadAlignment(bytes);
                Repack(temp, magic != "FArc", entries.Select(e => e.Name), payloads, alignment);
                VerifyRepack(temp, entries.Select(e => e.Name).ToList(), payloads, alignment);
                aboutToWrite?.Invoke(table);
                File.Move(temp, table, overwrite: true);
                written.Add(table);
                log?.Invoke($"[ITEM] {Path.GetFileName(table)}: {hits} accessory reference(s) {oldId} -> {newId}");
            }
            catch
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                throw;
            }
        }
        return written;
    }

    /// <summary>One accessory as its table spells it: which entry number it is, and its fields.</summary>
    public sealed record Accessory(string Table, string Entry, int Index, int Id, string Name, string Parts);

    private static readonly Regex AccessoryField =
        new(@"^[ \t]*cstm_item\.(\d+)\.([A-Za-z_]+)[ \t]*=[ \t]*(.*?)[ \t]*\r?$",
            RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>Every accessory this mod publishes, read from its customize item tables.</summary>
    public static List<Accessory> Accessories(string modDir)
    {
        var found = new List<Accessory>();
        if (!Directory.Exists(modDir)) return found;

        foreach (var table in CustomizeTables(modDir))
        {
            byte[] bytes;
            try { bytes = File.ReadAllBytes(table); } catch { continue; }
            var (magic, entries) = ReadHeader(bytes, table);

            foreach (var entry in entries)
            {
                string text;
                try { text = Encoding.UTF8.GetString(Extract(bytes, magic, entry)); }
                catch { continue; }

                var fields = new Dictionary<int, Dictionary<string, string>>();
                foreach (Match m in AccessoryField.Matches(text))
                {
                    if (!int.TryParse(m.Groups[1].Value, out var index)) continue;
                    if (!fields.TryGetValue(index, out var one)) fields[index] = one = new();
                    one[m.Groups[2].Value] = m.Groups[3].Value;
                }

                foreach (var (index, one) in fields)
                {
                    if (!one.TryGetValue("id", out var raw) || !int.TryParse(raw, out var id)) continue;
                    found.Add(new Accessory(table, entry.Name, index, id,
                                            one.GetValueOrDefault("name", ""),
                                            one.GetValueOrDefault("parts", "")));
                }
            }
        }
        return found;
    }

    internal static void Repack(string destination, bool compressed, IEnumerable<string> order,
        Dictionary<string, byte[]> payloads, int alignment)
    {
        var farc = Activator.CreateInstance(_farcType!)!;
        try
        {
            _farcType!.GetProperty("IsCompressed")!.SetValue(farc, compressed);
            // Without this the library packs at its own default and every offset shifts.
            if (alignment > 0) _farcType.GetProperty("Alignment")!.SetValue(farc, alignment);

            var add = _farcType.GetMethods()
                .First(m => m.Name == "Add" && m.GetParameters().Length == 4);
            var policy = Enum.GetValues(add.GetParameters()[3].ParameterType).GetValue(0)!;

            foreach (var name in order)
            {
                var stream = new MemoryStream(payloads[name]);
                add.Invoke(farc, new object[] { name, stream, true, policy });
            }

            var save = _farcType.GetMethod("Save", BindingFlags.Public | BindingFlags.Instance,
                new[] { typeof(string) }) ?? throw new InvalidOperationException("FarcArchive 没有 Save(string) 方法。");
            save.Invoke(farc, new object[] { destination });
        }
        finally
        {
            (farc as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// Read the freshly written archive back with our own reader and compare it with what went
    /// in -- both the contents and the shape. MikuMikuLibrary must not be trusted to check its
    /// own output here: its FArC reader is the component known to be broken, so it could agree
    /// with a bad write.
    ///
    /// Contents alone are not enough. An archive whose entries all survive can still have been
    /// rebuilt at a different padding boundary or with its entries in a new order, and the game
    /// reads these files by offset.
    /// </summary>
    internal static void VerifyRepack(string path, IReadOnlyList<string> order,
        Dictionary<string, byte[]> expected, int alignment)
    {
        var bytes = File.ReadAllBytes(path);
        var (magic, entries) = ReadHeader(bytes, path);
        if (entries.Count != expected.Count)
            throw new InvalidOperationException(
                $"Repacked archive holds {entries.Count} files, expected {expected.Count}.");

        if (alignment > 0)
        {
            var written = ReadAlignment(bytes);
            if (written != alignment)
                throw new InvalidOperationException(
                    $"Repacked archive is padded to {written} bytes, not the original {alignment}.");
        }

        for (int i = 0; i < entries.Count; i++)
            if (!entries[i].Name.Equals(order[i], StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Repacked archive lists '{entries[i].Name}' at position {i}, expected '{order[i]}'.");

        foreach (var entry in entries)
        {
            if (!expected.TryGetValue(entry.Name, out var want))
                throw new InvalidOperationException($"重新打包后的档案多出了预期之外的文件 '{entry.Name}'。");

            var got = Extract(bytes, magic, entry);
            if (got.Length != want.Length || !got.AsSpan().SequenceEqual(want))
                throw new InvalidOperationException(
                    $"Repacked '{entry.Name}' does not match what was written ({got.Length} vs {want.Length} bytes).");
        }
    }
}
