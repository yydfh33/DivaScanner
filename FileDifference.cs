using MikuMikuLibrary.Databases;
using MikuMikuLibrary.IO;

namespace DivaScanner.WinForms;

/// <summary>
/// What differs between two files a mod and another ship at the same path. Sizes alone say they
/// are not the same file; this says what is not the same about them, which is what decides whether
/// the one the loader passes over was worth keeping.
///
/// Read on demand, when a row is opened -- these are model and picture archives of tens of
/// megabytes, and a scan that compared them all would have nothing else to do.
/// </summary>
public static class FileDifference
{
    public enum DiffKind
    {
        /// <summary>Entries inside a .farc archive.</summary>
        Archive,
        /// <summary>Skeletons in bone_data.bin.</summary>
        Skeleton,
        /// <summary>Lines of a text file.</summary>
        Text
    }

    /// <param name="Added">In the first file and not the second.</param>
    /// <param name="Removed">In the second and not the first.</param>
    /// <param name="Changed">In both, with different contents.</param>
    /// <param name="Examples">A few names to look at, longest-standing first.</param>
    public sealed record Summary(DiffKind Kind, int Added, int Removed, int Changed, IReadOnlyList<string> Examples);

    /// <summary>What differs, or null when the file kind is not one this can read.</summary>
    public static Summary? Between(string mine, string theirs)
    {
        try
        {
            if (!File.Exists(mine) || !File.Exists(theirs)) return null;
            var name = Path.GetFileName(mine);

            if (name.Equals("bone_data.bin", StringComparison.OrdinalIgnoreCase))
                return Skeletons(mine, theirs);
            if (name.EndsWith(".farc", StringComparison.OrdinalIgnoreCase))
                return Archives(mine, theirs);
            if (name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".toml", StringComparison.OrdinalIgnoreCase))
                return Lines(mine, theirs);
            return null;
        }
        catch
        {
            // A file this cannot read is one it has nothing to say about, which is what null means.
            return null;
        }
    }

    /// <summary>The files packed inside two archives, compared by name and then by content.</summary>
    private static Summary? Archives(string mine, string theirs)
    {
        var ours = EntriesOf(mine);
        var yours = EntriesOf(theirs);
        if (ours == null || yours == null) return null;

        var added = ours.Keys.Except(yours.Keys, StringComparer.OrdinalIgnoreCase).ToList();
        var removed = yours.Keys.Except(ours.Keys, StringComparer.OrdinalIgnoreCase).ToList();
        var changed = ours.Keys.Intersect(yours.Keys, StringComparer.OrdinalIgnoreCase)
                          .Where(k => !ours[k].SequenceEqual(yours[k]))
                          .ToList();

        var examples = added.Select(n => n + " +")
                            .Concat(removed.Select(n => n + " -"))
                            .Concat(changed)
                            .Take(4).ToList();
        return new Summary(DiffKind.Archive, added.Count, removed.Count, changed.Count, examples);
    }

    private static Dictionary<string, byte[]>? EntriesOf(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var (magic, entries) = ObjectSetEditor.ReadHeader(bytes, path);
        if (entries.Count == 0) return null;
        var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            try { result[entry.Name] = ObjectSetEditor.Extract(bytes, magic, entry); }
            catch { return null; }
        }
        return result;
    }

    /// <summary>
    /// The skeletons in two bone databases. A mod changing a character's proportions -- what
    /// a body-proportion mod does to MEIKO -- shows up as that one skeleton's bone positions,
    /// with the other ten untouched, which a byte comparison cannot tell from a missing bone.
    /// </summary>
    private static Summary? Skeletons(string mine, string theirs)
    {
        var ours = BinaryFile.Load<BoneDatabase>(mine).Skeletons;
        var yours = BinaryFile.Load<BoneDatabase>(theirs).Skeletons;

        var ourNames = ours.Select(s => s.Name).ToList();
        var yourNames = yours.Select(s => s.Name).ToList();
        var added = ourNames.Except(yourNames, StringComparer.OrdinalIgnoreCase).ToList();
        var removed = yourNames.Except(ourNames, StringComparer.OrdinalIgnoreCase).ToList();

        var changed = new List<string>();
        foreach (var skeleton in ours)
        {
            var other = yours.FirstOrDefault(s => string.Equals(s.Name, skeleton.Name, StringComparison.OrdinalIgnoreCase));
            if (other == null) continue;

            var notes = new List<string>();
            if (!skeleton.Bones.Select(b => b.Name).SequenceEqual(other.Bones.Select(b => b.Name))) notes.Add("bones");
            if (!skeleton.ParentIndices.SequenceEqual(other.ParentIndices)) notes.Add("parents");
            if (!skeleton.Positions.SequenceEqual(other.Positions)) notes.Add("positions");
            if (!skeleton.ObjectBoneNames.SequenceEqual(other.ObjectBoneNames)) notes.Add("object bones");
            if (!skeleton.MotionBoneNames.SequenceEqual(other.MotionBoneNames)) notes.Add("motion bones");
            if (notes.Count > 0) changed.Add($"{skeleton.Name} ({string.Join(", ", notes)})");
        }

        var examples = added.Select(n => n + " +").Concat(removed.Select(n => n + " -"))
                            .Concat(changed).Take(4).ToList();
        return new Summary(DiffKind.Skeleton, added.Count, removed.Count, changed.Count, examples);
    }

    /// <summary>Lines of two text files, counted rather than diffed: the count is the point.</summary>
    private static Summary Lines(string mine, string theirs)
    {
        var ours = File.ReadAllLines(mine);
        var yours = File.ReadAllLines(theirs);
        var theirSet = yours.ToHashSet(StringComparer.Ordinal);
        var ourSet = ours.ToHashSet(StringComparer.Ordinal);

        var added = ours.Where(l => l.Length > 0 && !theirSet.Contains(l)).ToList();
        var removed = yours.Where(l => l.Length > 0 && !ourSet.Contains(l)).ToList();
        var examples = added.Take(2).Select(l => l.Trim() + " +")
                            .Concat(removed.Take(2).Select(l => l.Trim() + " -")).ToList();
        return new Summary(DiffKind.Text, added.Count, removed.Count, 0, examples);
    }
}
