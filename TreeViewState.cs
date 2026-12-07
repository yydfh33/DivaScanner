namespace DivaScanner.WinForms;

/// <summary>
/// Where the user was in a list that is about to be rebuilt: which rows were open, which were
/// selected, and which row was at the top. Rows are found again by what they stand for, because
/// a rebuild throws every TreeNode away and makes new ones.
///
/// Without this, protecting a mod under the by-ID arrangement closed the conflict the mod's row
/// sat in and sent the list back to the top, so the [保护] that had just appeared could not be
/// seen, and the conflict had to be found again among three thousand.
/// </summary>
internal sealed class TreeViewState
{
    /// <summary>
    /// One step down from the top of the list: the row's key, and how many rows with the same key
    /// come before it under the same parent. Several section headings share one key.
    /// </summary>
    internal readonly record struct Step(string Key, int Ordinal);

    private readonly List<List<Step>> _expanded = new();
    private readonly List<List<Step>> _selected = new();
    private List<Step>? _focused;
    private List<Step>? _top;

    public int ExpandedCount => _expanded.Count;

    public static TreeViewState Capture(TreeView tree, Func<TreeNode, string> key, IEnumerable<TreeNode> selected)
    {
        var state = new TreeViewState();
        void Walk(TreeNodeCollection nodes)
        {
            foreach (TreeNode node in nodes)
            {
                if (!node.IsExpanded) continue;
                state._expanded.Add(PathOf(node, key));
                Walk(node.Nodes);
            }
        }
        Walk(tree.Nodes);

        foreach (var node in selected) state._selected.Add(PathOf(node, key));
        if (tree.SelectedNode != null) state._focused = PathOf(tree.SelectedNode, key);
        if (tree.TopNode != null) state._top = PathOf(tree.TopNode, key);
        return state;
    }

    /// <summary>
    /// Open the rows that were open, and say which rows to select and which to put at the top.
    /// Opening a row builds its children, so the rows are opened in the order they were found,
    /// a parent before anything inside it.
    /// </summary>
    /// <returns>
    /// The rows to select, the one to give the focus, and the one to put at the top. A row that
    /// no longer exists is stood in for by the nearest row above it that does.
    /// </returns>
    public (List<TreeNode> Selected, TreeNode? Focused, TreeNode? Top) Restore(
        TreeView tree, Func<TreeNode, string> key)
    {
        foreach (var path in _expanded)
            if (Find(tree.Nodes, path, key) is { Depth: var depth, Node: { } node } && depth == path.Count)
                node.Expand();

        var selected = new List<TreeNode>();
        foreach (var path in _selected)
            if (Find(tree.Nodes, path, key).Node is { } node && !selected.Contains(node))
                selected.Add(node);

        var focused = _focused == null ? null : Find(tree.Nodes, _focused, key).Node;
        var top = _top == null ? null : Find(tree.Nodes, _top, key).Node;
        return (selected, focused, top);
    }

    public static List<Step> PathOf(TreeNode node, Func<TreeNode, string> key)
    {
        var path = new List<Step>();
        for (TreeNode? at = node; at != null; at = at.Parent)
        {
            var siblings = at.Parent?.Nodes ?? at.TreeView?.Nodes;
            var own = key(at);
            var ordinal = 0;
            if (siblings != null)
                foreach (TreeNode sibling in siblings)
                {
                    if (ReferenceEquals(sibling, at)) break;
                    if (key(sibling) == own) ordinal++;
                }
            path.Add(new Step(own, ordinal));
        }
        path.Reverse();
        return path;
    }

    /// <summary>
    /// Follow a path down from the top of the list as far as it still goes. Depth is how many of
    /// its steps were found; Node is the row the last of them led to, or null if not even the
    /// first was.
    /// </summary>
    public static (TreeNode? Node, int Depth) Find(TreeNodeCollection roots, IReadOnlyList<Step> path,
                                                   Func<TreeNode, string> key)
    {
        TreeNode? found = null;
        var nodes = roots;
        for (int depth = 0; depth < path.Count; depth++)
        {
            var step = path[depth];
            TreeNode? next = null;
            var seen = 0;
            foreach (TreeNode node in nodes)
            {
                if (key(node) != step.Key) continue;
                if (seen++ == step.Ordinal) { next = node; break; }
            }
            if (next == null) return (found, depth);
            found = next;
            nodes = next.Nodes;
        }
        return (found, path.Count);
    }
}
