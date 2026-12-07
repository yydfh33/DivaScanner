using System.Text;
using MikuMikuLibrary.Databases;
using MikuMikuLibrary.IO;
using MikuMikuLibrary.Sprites;

namespace DivaScanner.WinForms;

/// <summary>
/// What a sprite database says a sprite set holds, and what the archive at that path actually
/// holds. DbParser reads the same mod_spr_db.bin for the IDs in it; this reads the names instead,
/// because a picture is fetched by name and a missing name is what leaves a thumbnail blank.
///
/// The game resolves rom\2d\spr_sel_md217cmn.farc by path, so the archive a set is read from need
/// not come from the mod whose mod_spr_db.bin declared the set. When the two disagree the set is
/// described one way and stored another: Mod A declares MD_IMG and MD_IMG_FT
/// for module 217, another mod wins that path with an archive holding only MD_IMG,
/// and the module select screen shows nothing.
/// </summary>
public static class SpriteSetContents
{
    /// <summary>
    /// One picture in a set, under both the names it goes by: the database calls it
    /// SPR_SEL_MD217CMN_MD_IMG and the archive calls it MD_IMG.
    /// </summary>
    /// <param name="Name">What the archive calls it, with the set's name taken off the front.</param>
    /// <param name="FullName">What the database calls it, word for word.</param>
    public sealed record DeclaredSprite(string Name, string FullName);

    /// <summary>One sprite set as a sprite database describes it.</summary>
    /// <param name="Name">The set's own name, such as SPR_SEL_MD217CMN.</param>
    /// <param name="FileName">The file the entry names, such as spr_sel_md217cmn.bin.</param>
    /// <param name="Sprites">The pictures in the set.</param>
    public sealed record DeclaredSet(string Name, string FileName, List<DeclaredSprite> Sprites);

    /// <summary>
    /// The sets a sprite database declares, or an empty list when the file is not one this reads.
    /// </summary>
    public static List<DeclaredSet> ReadDatabase(string sprDbPath) =>
        Describe(() => BinaryFile.Load<SpriteDatabase>(sprDbPath));

    /// <summary>The same, for a database that is not a file on disk -- the game's own, out of a .cpk.</summary>
    public static List<DeclaredSet> ReadDatabase(byte[] bytes) =>
        Describe(() =>
        {
            using var stream = new MemoryStream(bytes, writable: false);
            return BinaryFile.Load<SpriteDatabase>(stream, true);
        });

    private static List<DeclaredSet> Describe(Func<SpriteDatabase> load)
    {
        var sets = new List<DeclaredSet>();
        try
        {
            foreach (var set in load().SpriteSets)
            {
                var name = set.Name ?? "";
                var prefix = name + "_";
                var sprites = new List<DeclaredSprite>();
                foreach (var sprite in set.Sprites)
                {
                    var full = sprite.Name ?? "";
                    sprites.Add(new DeclaredSprite(
                        full.StartsWith(prefix, StringComparison.Ordinal) ? full[prefix.Length..] : full,
                        full));
                }
                sets.Add(new DeclaredSet(name, set.FileName ?? "", sprites));
            }
        }
        catch
        {
            // An unreadable database costs this check its answer for that mod and nothing else.
        }
        return sets;
    }

    /// <summary>
    /// What Future Tone Customization adds to the end of a picture's name for the version it draws.
    /// </summary>
    public const string FutureToneSuffix = "_FT";

    /// <summary>
    /// The archive with a copy of each picture in <paramref name="wanted"/> it does not hold, taken
    /// from the picture that name is built on: ITM_IMG_FT is a copy of ITM_IMG, the same part of the
    /// same texture under another name. Null when nothing was added.
    ///
    /// Future Tone Customization declares those names for the sprite sets it restyles and asks for
    /// them even where another mod's archive wins the path, so an archive without them draws
    /// nothing at all. Adding the picture costs the archive one more entry and leaves every name it
    /// already had where it was, so what the archive drew before it still draws.
    /// </summary>
    public static byte[]? AddPictures(byte[] farc, string where, IReadOnlyCollection<string> wanted,
                                      Action<string>? log, out List<string> added)
    {
        added = new List<string>();
        var (magic, entries) = ObjectSetEditor.ReadHeader(farc, where);
        if (entries.Count == 0) return null;
        var entry = entries.FirstOrDefault(e => e.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
                    ?? entries[0];

        var payloads = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var one in entries) payloads[one.Name] = ObjectSetEditor.Extract(farc, magic, one);

        SpriteSet set;
        using (var stream = new MemoryStream(payloads[entry.Name], writable: false))
            set = BinaryFile.Load<SpriteSet>(stream, true);

        foreach (var name in wanted)
        {
            if (!name.EndsWith(FutureToneSuffix, StringComparison.Ordinal)) continue;
            if (set.Sprites.Any(s => string.Equals(s.Name, name, StringComparison.Ordinal))) continue;
            var sourceName = name[..^FutureToneSuffix.Length];
            var source = set.Sprites.FirstOrDefault(s => string.Equals(s.Name, sourceName, StringComparison.Ordinal));
            // Nothing to copy from: the archive does not hold the picture this one is named after,
            // and inventing one would put an empty frame where a picture is expected.
            if (source == null) continue;
            set.Sprites.Add(new Sprite
            {
                Name = name,
                TextureIndex = source.TextureIndex,
                ResolutionMode = source.ResolutionMode,
                RectangleBegin = source.RectangleBegin,
                RectangleEnd = source.RectangleEnd,
                X = source.X,
                Y = source.Y,
                Width = source.Width,
                Height = source.Height
            });
            added.Add(name);
        }
        if (added.Count == 0) return null;

        using (var written = new MemoryStream())
        {
            set.Save(written, true);
            payloads[entry.Name] = written.ToArray();
        }

        if (!ObjectSetEditor.EnsureMml(log))
            throw new InvalidOperationException("MikuMikuLibrary 不可用，无法写入档案。");
        var order = entries.Select(e => e.Name).ToList();
        var alignment = ObjectSetEditor.ReadAlignment(farc);
        var temp = Path.Combine(Path.GetTempPath(), $"divascanner-{Guid.NewGuid():N}.farc");
        try
        {
            ObjectSetEditor.Repack(temp, magic != "FArc", order, payloads, alignment);
            ObjectSetEditor.VerifyRepack(temp, order, payloads, alignment);
            return File.ReadAllBytes(temp);
        }
        finally
        {
            try { File.Delete(temp); } catch { }
        }
    }

    /// <summary>The pictures and textures an archive holds, under the short names it stores.</summary>
    /// <param name="Sprites">A picture's name as the archive stores it, such as ITM_IMG.</param>
    /// <param name="Textures">A texture's name as the archive stores it, such as MERGE_BC5COMP_0.</param>
    public sealed record ArchiveContents(List<string> Sprites, List<string> Textures);

    /// <summary>
    /// The pictures in a sprite set archive, or null when the archive cannot be read -- which is
    /// not the same answer as "it holds nothing" and must not be reported as a missing picture.
    /// </summary>
    public static HashSet<string>? ReadArchive(byte[] farc, string where) =>
        ReadArchiveContents(farc, where) is { } contents
            ? new HashSet<string>(contents.Sprites, StringComparer.Ordinal)
            : null;

    /// <summary>
    /// The same archive read for everything in it, pictures and textures alike. A database entry
    /// written for this archive has to name what the archive really holds: the game asks the set
    /// for a picture by name, and a name the archive does not carry draws nothing.
    /// </summary>
    public static ArchiveContents? ReadArchiveContents(byte[] farc, string where)
    {
        try
        {
            var (magic, entries) = ObjectSetEditor.ReadHeader(farc, where);
            if (entries.Count == 0) return null;
            // The set itself is the .bin inside; a farc may also carry a .spi index beside it.
            var entry = entries.FirstOrDefault(e => e.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
                        ?? entries[0];
            var bytes = ObjectSetEditor.Extract(farc, magic, entry);
            if (bytes.Length == 0) return null;
            using var stream = new MemoryStream(bytes, writable: false);
            var set = BinaryFile.Load<SpriteSet>(stream, true);
            var sprites = new List<string>();
            foreach (var sprite in set.Sprites)
                if (sprite.Name is { Length: > 0 } name) sprites.Add(name);
            // The textures sit in a set of their own inside the same file, and a thumbnail's
            // database entry names its texture as well as its picture.
            var textures = new List<string>();
            foreach (var texture in set.TextureSet?.Textures ?? new List<MikuMikuLibrary.Textures.Texture>())
                if (texture.Name is { Length: > 0 } name) textures.Add(name);
            return new ArchiveContents(sprites, textures);
        }
        catch
        {
            return null;
        }
    }
}
