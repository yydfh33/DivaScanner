using System.Buffers.Binary;
using System.Text;

namespace DivaScanner.WinForms;

/// <summary>
/// The object database layout Mega Mix+ mods ship (<c>mod_obj_db.bin</c>), read and patched
/// byte by byte rather than through MikuMikuLibrary.
///
/// Header: set count, max set ID, set table offset, object count, object table offset.
/// A set entry is 36 bytes: name offset, ID, file name, texture file name, archive name, and
/// four unused words. An object entry is 8 bytes: an ID whose upper 16 bits are the owning
/// set's ID and lower 16 its index, then a name offset.
///
/// MikuMikuLibrary resolves every object to its set and throws when one does not match. Mods
/// with a set ID past 65535 have exactly that -- the object's 16-bit field cannot hold it --
/// and the one throw lost every ID in the file: Sailor Girls's 82 object sets never took part
/// in conflict detection, and two of them shared numbers with another mod unnoticed.
/// </summary>
public static class ClassicObjectDatabase
{
    private const int SetEntrySize = 36;
    private const int ObjectEntrySize = 8;

    public sealed record Set(int Index, uint Id, string Name, string FileName, string TextureFileName, string ArchiveFileName);

    public sealed record Object(int Index, uint Id, string Name)
    {
        public uint SetId => Id >> 16;
    }

    public sealed record Contents(uint MaxId, List<Set> Sets, List<Object> Objects)
    {
        /// <summary>Objects whose set ID names no set in the file.</summary>
        public IEnumerable<Object> Orphans
        {
            get
            {
                var ids = Sets.Select(s => s.Id).ToHashSet();
                return Objects.Where(o => !ids.Contains(o.SetId));
            }
        }
    }

    /// <summary>The file's contents, or null when the bytes are not this layout.</summary>
    public static Contents? TryRead(byte[] b)
    {
        try
        {
            if (b.Length < 20) return null;
            var setCount = U32(b, 0);
            var maxId = U32(b, 4);
            var setOffset = U32(b, 8);
            var objCount = U32(b, 12);
            var objOffset = U32(b, 16);
            if (setCount == 0 || setCount > 1_000_000 || objCount > 10_000_000) return null;
            if (setOffset + (long)setCount * SetEntrySize > b.Length) return null;
            if (objOffset + (long)objCount * ObjectEntrySize > b.Length) return null;

            var sets = new List<Set>((int)setCount);
            for (int k = 0; k < setCount; k++)
            {
                var o = (int)setOffset + k * SetEntrySize;
                sets.Add(new Set(k, U32(b, o + 4), Str(b, U32(b, o)), Str(b, U32(b, o + 8)),
                                 Str(b, U32(b, o + 12)), Str(b, U32(b, o + 16))));
            }

            var objects = new List<Object>((int)objCount);
            for (int k = 0; k < objCount; k++)
            {
                var o = (int)objOffset + k * ObjectEntrySize;
                objects.Add(new Object(k, U32(b, o), Str(b, U32(b, o + 4))));
            }

            // Every set must be named and IDs unique; otherwise these bytes are some other layout
            // that happened to have plausible offsets.
            if (sets.Any(s => s.Name.Length == 0) || sets.Select(s => s.Id).Distinct().Count() != sets.Count)
                return null;
            return new Contents(maxId, sets, objects);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// The bytes with object set <paramref name="oldId"/> renumbered to <paramref name="newId"/>:
    /// the set's ID, the upper half of each of its objects' IDs, and the header's max ID. Nothing
    /// else moves, so strings, order and padding stay as the mod shipped them.
    /// </summary>
    public static byte[] ReplaceSetId(byte[] original, uint oldId, uint newId)
    {
        var contents = TryRead(original)
            ?? throw new InvalidOperationException("不是旧式 object database");
        if (newId > 0xFFFF)
            throw new InvalidOperationException($"ID {newId} 超出 object 的 set 字段的 16 位范围。");
        var set = contents.Sets.SingleOrDefault(s => s.Id == oldId)
            ?? throw new InvalidOperationException($"文件中没有 object set {oldId}。");
        if (contents.Sets.Any(s => s.Id == newId))
            throw new InvalidOperationException($"文件中已存在 object set {newId}。");
        // A set past 16 bits cannot be the owner its objects' fields name, so which objects are
        // its own cannot be told from the file.
        if (oldId > 0xFFFF)
            throw new InvalidOperationException($"object set {oldId} 超出 16 位，无法识别它的 object。");

        var b = (byte[])original.Clone();
        var setOffset = (int)U32(b, 8);
        var objOffset = (int)U32(b, 16);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(setOffset + set.Index * SetEntrySize + 4), newId);
        foreach (var obj in contents.Objects.Where(o => o.SetId == oldId))
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(objOffset + obj.Index * ObjectEntrySize),
                                                     (newId << 16) | (obj.Id & 0xFFFF));

        // The header records the largest set ID; keep it true rather than stale.
        var max = contents.Sets.Select(s => s.Id == oldId ? newId : s.Id).Max();
        if (contents.MaxId == contents.Sets.Max(s => s.Id))
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), max);
        return b;
    }

    /// <summary>
    /// The bytes with object set <paramref name="oldName"/> renamed to <paramref name="newName"/>
    /// and its archive file name set to <paramref name="newArchiveFileName"/>. The new strings are
    /// appended after the last byte and only the set's two offset fields change, so every other
    /// set, object, string (including shared suffixes) and any ID past 16 bits stay untouched.
    /// </summary>
    public static byte[] RenameSet(byte[] original, string oldName, string newName, string newArchiveFileName)
    {
        if (string.IsNullOrEmpty(newName))
            throw new ArgumentException("新的 object set 名字不能为空。", nameof(newName));
        var contents = TryRead(original)
            ?? throw new InvalidOperationException("不是旧式 object database");
        var set = contents.Sets.FirstOrDefault(s => s.Name.Equals(oldName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"文件中没有名为 {oldName} 的 object set。");
        if (contents.Sets.Any(s => s.Name.Equals(newName, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"文件中已存在名为 {newName} 的 object set。");

        var b = (byte[])original.Clone();
        using var tail = new MemoryStream();
        uint AppendString(string value)
        {
            var at = (uint)(original.Length + tail.Length);
            tail.Write(Encoding.UTF8.GetBytes(value));
            tail.WriteByte(0);
            return at;
        }

        var setOffset = (int)U32(b, 8);
        var entryOffset = setOffset + set.Index * SetEntrySize;
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(entryOffset), AppendString(newName));
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(entryOffset + 16), AppendString(newArchiveFileName));
        return b.Concat(tail.ToArray()).ToArray();
    }

    private static uint U32(byte[] b, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(offset, 4));

    private static string Str(byte[] b, uint offset)
    {
        if (offset >= b.Length) throw new FormatException();
        var end = Array.IndexOf(b, (byte)0, (int)offset);
        if (end < 0) throw new FormatException();
        return Encoding.UTF8.GetString(b, (int)offset, end - (int)offset);
    }
}
