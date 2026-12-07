using System.Buffers.Binary;
using System.Text;

namespace DivaScanner.WinForms;

/// <summary>
/// The sprite database layout Mega Mix+ mods ship (<c>mod_spr_db.bin</c>), read and renamed byte by
/// byte.
///
/// Header: sprite set count, set table offset, sprite count, sprite table offset. A set entry is
/// 16 bytes: ID, name offset, file name offset, index. A sprite entry is 12 bytes: ID, name offset,
/// then a 16-bit index and a 16-bit set index (whose 0x1000 bit marks a texture rather than a
/// sprite). Names are null-terminated strings the entries point at.
///
/// Renaming never moves anything already in the file. A new name that fits the old one's bytes is
/// written over it; one that does not is appended after the last byte and the entry pointed at it.
/// So a module can move to a number with more digits -- 43 to 1043 -- without the database being
/// rebuilt by a library that lays it out its own way.
/// </summary>
public static class ClassicSpriteDatabase
{
    private const int SetEntrySize = 16;
    private const int SpriteEntrySize = 12;

    public sealed record Name(int EntryOffset, int FieldOffset, uint StringOffset, string Text);

    /// <summary>Every name the file's entries point at, or null when the bytes are not this layout.</summary>
    public static List<Name>? TryReadNames(byte[] b)
    {
        try
        {
            if (b.Length < 16) return null;
            var setCount = U32(b, 0);
            var setOffset = U32(b, 4);
            var spriteCount = U32(b, 8);
            var spriteOffset = U32(b, 12);
            if (setCount > 1_000_000 || spriteCount > 10_000_000) return null;
            if (setOffset + (long)setCount * SetEntrySize > b.Length) return null;
            if (spriteOffset + (long)spriteCount * SpriteEntrySize > b.Length) return null;

            var names = new List<Name>();
            for (int i = 0; i < setCount; i++)
            {
                var o = (int)setOffset + i * SetEntrySize;
                names.Add(ReadName(b, o, o + 4));
                names.Add(ReadName(b, o, o + 8));
            }
            for (int i = 0; i < spriteCount; i++)
            {
                var o = (int)spriteOffset + i * SpriteEntrySize;
                names.Add(ReadName(b, o, o + 4));
            }
            return names;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// The bytes with each name <paramref name="rename"/> changes rewritten, and how many changed.
    /// Strings shared by several entries are handled per entry, so one entry's rename cannot change
    /// another's name.
    /// </summary>
    public static (byte[] Bytes, int Changed) Rename(byte[] original, Func<string, string> rename)
    {
        var names = TryReadNames(original) ?? throw new InvalidOperationException("不是旧式 sprite database");
        // A string another entry also points at must not be overwritten in place.
        var sharedCount = names.GroupBy(n => n.StringOffset).ToDictionary(g => g.Key, g => g.Count());

        using var tail = new MemoryStream();
        var result = (byte[])original.Clone();
        var appended = new Dictionary<string, uint>(StringComparer.Ordinal);
        int changed = 0;
        foreach (var n in names)
        {
            var renamed = rename(n.Text);
            if (renamed == n.Text) continue;
            changed++;
            var bytes = Encoding.UTF8.GetBytes(renamed);
            var oldLength = Encoding.UTF8.GetByteCount(n.Text);
            if (bytes.Length <= oldLength && sharedCount[n.StringOffset] == 1)
            {
                // Fits: write it over the old name and pad the rest with zeros.
                bytes.CopyTo(result, (int)n.StringOffset);
                Array.Clear(result, (int)n.StringOffset + bytes.Length, oldLength - bytes.Length);
                continue;
            }
            if (!appended.TryGetValue(renamed, out var at))
            {
                at = (uint)(original.Length + tail.Length);
                tail.Write(bytes);
                tail.WriteByte(0);
                appended[renamed] = at;
            }
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(n.FieldOffset), at);
        }
        if (tail.Length == 0) return (result, changed);
        return (result.Concat(tail.ToArray()).ToArray(), changed);
    }

    /// <summary>
    /// Every ID the file's sprite sets and sprites carry, or null when the bytes are not this
    /// layout. DbParser reads the layout MikuMikuLibrary writes; this reads the one the entries
    /// here are written in, and an ID missed is an ID handed out a second time.
    /// </summary>
    public static List<uint>? TryReadIds(byte[] b)
    {
        try
        {
            if (b.Length < 16) return null;
            var setCount = U32(b, 0);
            var setOffset = U32(b, 4);
            var spriteCount = U32(b, 8);
            var spriteOffset = U32(b, 12);
            if (setCount > 1_000_000 || spriteCount > 10_000_000) return null;
            if (setOffset + (long)setCount * SetEntrySize > b.Length) return null;
            if (spriteOffset + (long)spriteCount * SpriteEntrySize > b.Length) return null;

            var ids = new List<uint>();
            for (int i = 0; i < setCount; i++) ids.Add(U32(b, (int)setOffset + i * SetEntrySize));
            for (int i = 0; i < spriteCount; i++) ids.Add(U32(b, (int)spriteOffset + i * SpriteEntrySize));
            return ids;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>One sprite set as the file's table holds it.</summary>
    public sealed record SetEntry(uint Id, string Name, string FileName);

    /// <summary>
    /// Every sprite set the file declares, or null when the bytes are not this layout. The ID is
    /// what the game merges on, so this is how an entry is found when its name says nothing about
    /// the number it serves.
    /// </summary>
    public static List<SetEntry>? TryReadSets(byte[] b)
    {
        try
        {
            if (b.Length < 16) return null;
            var setCount = U32(b, 0);
            var setOffset = U32(b, 4);
            if (setCount > 1_000_000) return null;
            if (setOffset + (long)setCount * SetEntrySize > b.Length) return null;
            var sets = new List<SetEntry>();
            for (int i = 0; i < setCount; i++)
            {
                var o = (int)setOffset + i * SetEntrySize;
                sets.Add(new SetEntry(U32(b, o), ReadName(b, o, o + 4).Text, ReadName(b, o, o + 8).Text));
            }
            return sets;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// The bytes with the sprite set carrying <paramref name="oldId"/> carrying
    /// <paramref name="newId"/> instead; nothing else moves. An ID the base game's database also
    /// holds makes the entry replace that one, so a set that is to stand on its own needs an ID no
    /// database in the library holds.
    /// </summary>
    public static byte[] ChangeSetId(byte[] original, uint oldId, uint newId)
    {
        if (TryReadNames(original) is null) throw new InvalidOperationException("不是旧式 sprite database");
        var setCount = U32(original, 0);
        var setOffset = U32(original, 4);
        int targetOffset = -1;
        bool hasNewId = false;
        for (int i = 0; i < setCount; i++)
        {
            var o = (int)setOffset + i * SetEntrySize;
            var id = U32(original, o);
            if (id == oldId && targetOffset < 0) targetOffset = o;
            if (id == newId) hasNewId = true;
        }
        if (targetOffset < 0)
            throw new InvalidOperationException($"sprite database 里没有 ID 为 {oldId} 的 sprite set。");
        if (hasNewId)
            throw new InvalidOperationException($"sprite database 里已存在 ID 为 {newId} 的 sprite set。");
        var result = (byte[])original.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(targetOffset), newId);
        return result;
    }

    /// <summary>A sprite set to add, with the sprites and textures it holds.</summary>
    public sealed record NewSet(uint Id, string Name, string FileName, IReadOnlyList<NewSprite> Sprites);

    /// <summary>One entry of the sprite table: a texture rather than a sprite when IsTexture.</summary>
    public sealed record NewSprite(uint Id, string Name, bool IsTexture);

    /// <summary>A database holding nothing, for a mod that ships no sprite database of its own.</summary>
    public static byte[] Empty()
    {
        var b = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(12), 16);
        return b;
    }

    /// <summary>
    /// The bytes with <paramref name="set"/> added.
    ///
    /// Nothing already in the file moves: the new names, a copy of the set table with the new entry
    /// on the end, and a copy of the sprite table with the new set's sprites on the end are all
    /// appended, and the header is pointed at the two new tables. Every offset an existing entry
    /// holds therefore stays valid.
    ///
    /// The ID is what the game merges on -- a set whose ID the base game's database also uses
    /// replaces that entry -- so the caller picks one no database in the library uses.
    /// </summary>
    public static byte[] AddSet(byte[] original, NewSet set)
    {
        if (TryReadNames(original) is null) throw new InvalidOperationException("不是旧式 sprite database");
        var setCount = U32(original, 0);
        var setOffset = U32(original, 4);
        var spriteCount = U32(original, 8);
        var spriteOffset = U32(original, 12);
        // A sprite entry holds its set's index in twelve bits, the rest being the texture flag.
        if (setCount >= 0x1000) throw new InvalidOperationException("sprite set 数量已达上限");

        using var buffer = new MemoryStream();
        buffer.Write(original);

        uint Append(string text)
        {
            var at = (uint)buffer.Length;
            buffer.Write(Encoding.UTF8.GetBytes(text));
            buffer.WriteByte(0);
            return at;
        }
        var nameAt = Append(set.Name);
        var fileAt = Append(set.FileName);
        var spriteNameAt = set.Sprites.Select(s => Append(s.Name)).ToArray();

        // The set table: every entry as it stands, then the new one. Its last field is its place in
        // the table, which is what a sprite entry's set index refers to.
        Pad(buffer);
        var newSetOffset = (uint)buffer.Length;
        buffer.Write(original.AsSpan((int)setOffset, (int)setCount * SetEntrySize));
        WriteU32(buffer, set.Id);
        WriteU32(buffer, nameAt);
        WriteU32(buffer, fileAt);
        WriteU32(buffer, setCount);

        // The sprite table, the same way. 0x1000 in the set index marks a texture.
        Pad(buffer);
        var newSpriteOffset = (uint)buffer.Length;
        buffer.Write(original.AsSpan((int)spriteOffset, (int)spriteCount * SpriteEntrySize));
        // The 16-bit index is the entry's place in its set: pictures counted 0, 1, 2 … among the
        // pictures, textures counted the same way among the textures, in the order the archive
        // holds them. Future Tone Customization's own database writes SPR_CMNITM_THMB000_ITM_IMG 0,
        // _ITM_IMG_FT 1, and its two textures 0 and 1. Written 0 for every entry, as it was, every
        // picture after the first drew the first one.
        int pictures = 0, textures = 0;
        for (int i = 0; i < set.Sprites.Count; i++)
        {
            WriteU32(buffer, set.Sprites[i].Id);
            WriteU32(buffer, spriteNameAt[i]);
            var place = (ushort)(set.Sprites[i].IsTexture ? textures++ : pictures++);
            var index = (ushort)(setCount | (set.Sprites[i].IsTexture ? 0x1000u : 0u));
            buffer.WriteByte((byte)(place & 0xFF));
            buffer.WriteByte((byte)(place >> 8));
            buffer.WriteByte((byte)(index & 0xFF));
            buffer.WriteByte((byte)(index >> 8));
        }

        var result = buffer.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0), setCount + 1);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), newSetOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8), spriteCount + (uint)set.Sprites.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(12), newSpriteOffset);
        if (TryReadNames(result) is null) throw new InvalidOperationException("写入后无法再读取");
        return result;
    }

    private static void Pad(MemoryStream s)
    {
        while (s.Length % 4 != 0) s.WriteByte(0);
    }

    private static void WriteU32(MemoryStream s, uint value)
    {
        Span<byte> four = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(four, value);
        s.Write(four);
    }

    private static Name ReadName(byte[] b, int entry, int field)
    {
        var at = U32(b, field);
        if (at >= b.Length) throw new FormatException();
        var end = Array.IndexOf(b, (byte)0, (int)at);
        if (end < 0) throw new FormatException();
        return new Name(entry, field, at, Encoding.UTF8.GetString(b, (int)at, end - (int)at));
    }

    private static uint U32(byte[] b, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(offset, 4));
}
