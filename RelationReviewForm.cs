using System.Drawing;
using System.Windows.Forms;

namespace DivaScanner.WinForms;

/// <summary>
/// Puts each pair of mods that looks like one mod twice over to the user, with what the files
/// actually say, and records what they decide.
///
/// It is not modal: the evidence is worth checking against the game, and the conflict list behind
/// it is worth reading, so the window can be left open or closed and reopened at any time.
/// </summary>
public sealed class RelationReviewForm : Form
{
    private readonly TreeView _tree = new() { Dock = DockStyle.Fill, HideSelection = false, ShowLines = false };
    private readonly TextBox _detail = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None,
        ScrollBars = ScrollBars.Vertical, BackColor = SystemColors.Window
    };
    // The buttons and the line explaining them run the whole width of the window: a mod name is
    // long, and squeezed into the detail column "关掉 MissingPSPEditStages" came out cut in half.
    private readonly FlowLayoutPanel _buttons = new()
    {
        Dock = DockStyle.Bottom, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        Padding = new Padding(8, 6, 8, 2), WrapContents = true
    };
    private readonly Label _mode = new() { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8, 2, 8, 8), ForeColor = SystemColors.GrayText };
    private readonly Label _heading = new() { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8, 8, 8, 6) };
    private readonly Label _reason = new() { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8, 0, 8, 2), ForeColor = SystemColors.GrayText };

    private readonly SplitContainer _split = new() { Dock = DockStyle.Fill, FixedPanel = FixedPanel.None };

    private readonly List<ModRelation> _relations;
    private readonly UiLanguage _lang;
    private readonly Func<string, bool, bool> _setEnabled;
    /// <summary>Which of the two 两个都保留 moves. The main window decides, because it knows which mods are protected.</summary>
    private readonly Func<ModRelation, string> _sideToMove;
    private readonly Func<ModRelation, string, bool> _makeCoexist;
    private readonly Action<ModRelation?> _decided;
    private readonly Action<string> _openFolder;
    private readonly Action<string> _openHomepage;
    private readonly Func<string, string?> _homepageOf;
    private readonly Func<string, (bool Enabled, bool Exists)> _stateOf;
    /// <summary>How many module names the two sides publish alike, and the fix for it.</summary>
    private readonly Func<ModRelation, int> _sharedNames;
    private readonly Action<ModRelation> _tellApart;

    /// <summary>Opens the restore window on this pair, which is the only real way to take a repair back.</summary>
    private readonly Action<ModRelation> _openRestore;

    /// <summary>
    /// Which question this pair is on. The choices are not parallel -- what to do next depends on
    /// what the pair is -- so they are asked one at a time rather than laid out all at once.
    /// </summary>
    private ModRelation? _asking;
    private int _step;
    private readonly ContextMenuStrip _menu = new();
    /// <summary>Holds the explanation of how a pair is judged: knowledge you need once, not on every pair.</summary>
    private readonly ToolTip _tips = new() { AutoPopDelay = 30000, InitialDelay = 400, ReshowDelay = 200 };
    private readonly Dictionary<TreeNode, List<RowSegment>> _segments = new();

    public RelationReviewForm(List<ModRelation> relations, UiLanguage lang,
        Func<string, bool, bool> setEnabled, Func<ModRelation, string> sideToMove,
        Func<ModRelation, string, bool> makeCoexist,
        Action<ModRelation?> decided, Action<string> openFolder, Action<string> openHomepage,
        Func<string, string?> homepageOf, Func<string, (bool Enabled, bool Exists)> stateOf,
        Func<ModRelation, int> sharedNames, Action<ModRelation> tellApart,
        Action<ModRelation> openRestore)
    {
        _openRestore = openRestore;
        _sharedNames = sharedNames;
        _tellApart = tellApart;
        _relations = relations;
        _lang = lang;
        _setEnabled = setEnabled;
        _sideToMove = sideToMove;
        _makeCoexist = makeCoexist;
        _decided = decided;
        _openFolder = openFolder;
        _openHomepage = openHomepage;
        _homepageOf = homepageOf;
        _stateOf = stateOf;
        Activated += (_, _) => RefreshEnabled();

        Text = L.T(lang, "RelationTitle");
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(760, 420);
        Size = new Size(960, 560);
        ShowIcon = false;

        _split.Panel1.Controls.Add(_tree);
        var right = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10, 4, 4, 4) };
        right.Controls.Add(_detail);
        _split.Panel2.Controls.Add(right);

        // Docking is applied last-added-first, so the bottom strips claim their edges before the
        // split takes what is left.
        Controls.Add(_split);
        Controls.Add(_buttons);
        Controls.Add(_reason);
        Controls.Add(_mode);
        Controls.Add(_heading);

        _tree.AfterSelect += (_, _) => ShowSelected();
        // Each half of a row says whether that mod is switched on, and a TreeNode has only one
        // ForeColor, so the text is drawn piece by piece instead.
        _tree.DrawMode = TreeViewDrawMode.OwnerDrawText;
        _tree.DrawNode += DrawRow;
        _tree.ContextMenuStrip = _menu;
        // Right-clicking a row acts on that row, not on whatever was selected before.
        _tree.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right) return;
            var hit = _tree.GetNodeAt(e.X, e.Y);
            if (hit != null) _tree.SelectedNode = hit;
        };
        _menu.Opening += (_, e) => e.Cancel = !BuildMenu();
        Build();
    }

    /// <summary>
    /// The columns are set once the window has a size: a SplitterDistance given before that is
    /// measured against a form that is still 300 wide, and the detail column came out a third of
    /// what it needed.
    /// </summary>
    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        try { _split.SplitterDistance = Math.Max(240, (int)(_split.Width * 0.52)); }
        catch { /* a window too small for the split keeps the default */ }
    }

    /// <summary>
    /// Re-read which of these mods the game loads. Switching one off is done in DivaModManager,
    /// so coming back to this window is the moment to notice: only the mods on this list are
    /// looked at, which is ninety small files at the outside.
    /// </summary>
    private void RefreshEnabled()
    {
        var known = new Dictionary<string, (bool Enabled, bool Exists)>(StringComparer.OrdinalIgnoreCase);
        (bool Enabled, bool Exists) Now(string mod)
        {
            if (!known.TryGetValue(mod, out var state)) known[mod] = state = _stateOf(mod);
            return state;
        }

        var changed = false;
        foreach (var relation in _relations)
        {
            var a = Now(relation.ModA);
            var b = Now(relation.ModB);
            if (a.Enabled == relation.EnabledA && a.Exists == relation.ExistsA
                && b.Enabled == relation.EnabledB && b.Exists == relation.ExistsB) continue;
            (relation.EnabledA, relation.ExistsA) = a;
            (relation.EnabledB, relation.ExistsB) = b;
            changed = true;
        }
        if (!changed) return;

        var selected = _tree.SelectedNode?.Tag as ModRelation;
        Build();
        if (selected != null) Reselect(selected);
        _decided(null!);
    }

    /// <summary>
    /// What still needs answering, and what a mod being switched off has already settled. The
    /// window stops opening itself once nothing is pending, and the toolbar number follows it.
    /// </summary>
    public static int Pending(IEnumerable<ModRelation> relations) => ModRelation.Pending(relations);

    public static int SetAside(IEnumerable<ModRelation> relations) => ModRelation.SetAside(relations);

    public static string KindLabel(UiLanguage lang, ModRelationKind kind) => kind switch
    {
        ModRelationKind.DuplicateInstall => L.T(lang, "RelationKindDuplicate"),
        ModRelationKind.TwoVersions => L.T(lang, "RelationKindTwoVersions"),
        ModRelationKind.AbsorbedByPack => L.T(lang, "RelationKindAbsorbed"),
        ModRelationKind.SameModuleTwice => L.T(lang, "RelationKindSameModule"),
        ModRelationKind.SamePathsDifferentContent => L.T(lang, "RelationKindSameFiles"),
        ModRelationKind.SettledEarlier => L.T(lang, "RelationKindSettled"),
        _ => L.T(lang, "RelationKindSameFiles")
    };

    private void Build()
    {
        _tree.BeginUpdate();
        _tree.Nodes.Clear();
        _segments.Clear();
        foreach (var group in _relations.GroupBy(r => r.Kind).OrderBy(g => g.Key))
        {
            var undecided = Pending(group);
            var parent = new TreeNode($"{KindLabel(_lang, group.Key)}    {undecided} / {group.Count()}")
            {
                ForeColor = undecided > 0 ? Color.FromArgb(176, 92, 0) : SystemColors.GrayText
            };
            foreach (var relation in group)
            {
                var segments = RowSegments(relation);
                // The text still has to be right: the tree measures the row with it, and it is
                // what an accessibility reader and a copy of the row report.
                var node = new TreeNode(string.Concat(segments.Select(x => x.Text))) { Tag = relation };
                _segments[node] = segments;
                parent.Nodes.Add(node);
            }
            _tree.Nodes.Add(parent);
            parent.Expand();
        }
        _tree.EndUpdate();
        _heading.Text = string.Format(L.T(_lang, "RelationPending"), Pending(_relations), SetAside(_relations));
        _tips.SetToolTip(_heading, L.T(_lang, "RelationWhyAsk"));
        _mode.Text = L.T(_lang, "RelationConfigOn");
        SelectFirstUndecided();
    }

    /// <summary>
    /// A pair with one side already switched off is not urgent, and the row has to say which
    /// side that is: half the pairs here have one. Each mod's name carries its own colour, so a
    /// row with one live side and one dead one reads as exactly that.
    /// </summary>
    private List<RowSegment> RowSegments(ModRelation r)
    {
        var settled = r.Decision != ModRelationDecision.Undecided;
        var mark = r.Decision switch
        {
            ModRelationDecision.SameThing or ModRelationDecision.MadeToCoexist => "✓ ",
            ModRelationDecision.LeaveAsIs => "– ",
            _ => ""
        };
        // Gone and switched off are different things and get different words: a deleted mod is
        // not coming back by itself, and calling it "off" would invite switching it on again.
        string Suffix(bool exists, bool enabled) =>
            !exists ? L.T(_lang, "RelationGoneSuffix")
            : !enabled ? L.T(_lang, "RelationOffSuffix") : "";
        Color? Ink(bool live) => settled || !live ? RowPainter.Disabled : null;

        var segments = new List<RowSegment>();
        if (mark.Length > 0) segments.Add(new RowSegment(mark, RowPainter.Disabled));
        segments.Add(new RowSegment(r.ModA, Ink(r.LiveA)));
        if (Suffix(r.ExistsA, r.EnabledA) is { Length: > 0 } sa)
            segments.Add(new RowSegment(sa, RowPainter.Disabled));
        segments.Add(new RowSegment("  |  ", RowPainter.Disabled));
        segments.Add(new RowSegment(r.ModB, Ink(r.LiveB)));
        if (Suffix(r.ExistsB, r.EnabledB) is { Length: > 0 } sb)
            segments.Add(new RowSegment(sb, RowPainter.Disabled));
        return segments;
    }

    /// <summary>
    /// Only the text belongs to us in OwnerDrawText mode; the expander stays the control's. Rows
    /// with no pieces of their own -- the headings -- are left to it entirely.
    /// </summary>
    private void DrawRow(object? sender, DrawTreeNodeEventArgs e)
    {
        try
        {
            if (e.Node == null || !_segments.TryGetValue(e.Node, out var segments))
            {
                e.DrawDefault = true;
                return;
            }

            e.DrawDefault = false;
            var selected = e.Node == _tree.SelectedNode;
            using (var back = new SolidBrush(selected ? SystemColors.Highlight : _tree.BackColor))
                e.Graphics.FillRectangle(back, e.Bounds);

            RowPainter.Draw(e.Graphics, segments, e.Node.NodeFont ?? _tree.Font, _tree.Font,
                e.Bounds, selected ? SystemColors.HighlightText : _tree.ForeColor, selected);
        }
        catch { /* drawing must never throw */ }
    }

    /// <summary>Land on a named pair instead of the first unanswered one; for screenshots.</summary>
    public void SelectMatching(string text)
    {
        foreach (TreeNode parent in _tree.Nodes)
            foreach (TreeNode kid in parent.Nodes)
                if (kid.Tag is ModRelation r
                    && (r.ModA.Contains(text, StringComparison.OrdinalIgnoreCase)
                        || r.ModB.Contains(text, StringComparison.OrdinalIgnoreCase)))
                {
                    parent.Expand();
                    _tree.SelectedNode = kid;
                    return;
                }
    }

    private void SelectFirstUndecided()
    {
        foreach (TreeNode parent in _tree.Nodes)
            foreach (TreeNode kid in parent.Nodes)
                if (kid.Tag is ModRelation { Decision: ModRelationDecision.Undecided })
                {
                    _tree.SelectedNode = kid;
                    return;
                }
        _tree.SelectedNode = _tree.Nodes.Count > 0 && _tree.Nodes[0].Nodes.Count > 0 ? _tree.Nodes[0].Nodes[0] : null;
    }

    private void ShowSelected()
    {
        _buttons.Controls.Clear();
        if (_tree.SelectedNode?.Tag is not ModRelation r)
        {
            _detail.Text = string.Empty;
            return;
        }

        var lines = new List<string> { r.ModA, r.ModB, "" };
        lines.Add(r.EnabledA && r.EnabledB ? L.T(_lang, "RelationBothOn")
            : !r.EnabledA && !r.EnabledB ? L.T(_lang, "RelationBothOff")
            : string.Format(L.T(_lang, "RelationOneOff"), r.EnabledA ? r.ModB : r.ModA));
        lines.Add("");

        if (r.Kind == ModRelationKind.SameModuleTwice)
        {
            lines.Add(string.Format(L.T(_lang, "RelationModulesLine"), r.SharedModules));
            lines.AddRange(r.Examples.Select(e => "    " + e));
            if (r.SharedModules > r.Examples.Count)
                lines.Add(string.Format(L.T(_lang, "RelationMore"), r.SharedModules - r.Examples.Count));
        }
        else
        {
            lines.Add(r.SharedFiles == r.TotalA && r.TotalA == r.TotalB
                ? string.Format(L.T(_lang, "RelationSamePaths"), r.SharedFiles)
                : string.Format(L.T(_lang, "RelationCoverLine"), r.ModA, r.TotalA, r.SharedFiles, r.ModB, r.TotalB));
            lines.Add(r.DifferentContent == 0
                ? L.T(_lang, "RelationAllSame")
                : string.Format(L.T(_lang, "RelationDifferLine"), r.DifferentContent));
            lines.AddRange(r.Examples.Select(e => "    " + e));
            if (r.DifferentContent > r.Examples.Count)
                lines.Add(string.Format(L.T(_lang, "RelationMore"), r.DifferentContent - r.Examples.Count));
        }

        lines.Add("");
        // The one part of this worth repeating on every pair is the promise. How the pairing is
        // judged is knowledge you need once, and it sat here three lines deep every time.
        lines.Add(L.T(_lang, "RelationNoChangeYet"));
        _detail.Text = string.Join(Environment.NewLine, lines);

        // Moving to another pair starts its questions over.
        if (!ReferenceEquals(_asking, r)) { _asking = r; _step = 0; }

        var canCoexist = r.Kind is ModRelationKind.TwoVersions or ModRelationKind.AbsorbedByPack;

        if (_step == 1)
        {
            // Second question: which of the two to keep. The counts are the material for it.
            foreach (var (mod, exists, total) in new[]
                     { (r.ModA, r.ExistsA, r.TotalA), (r.ModB, r.ExistsB, r.TotalB) })
            {
                if (!exists) continue;
                var keep = mod;
                var drop = string.Equals(mod, r.ModA, StringComparison.OrdinalIgnoreCase) ? r.ModB : r.ModA;
                AddButton(string.Format(L.T(_lang, "RelationKeepThis"), keep, total),
                          () => Switch(r, drop, false), true);
            }
            AddButton(L.T(_lang, "RelationBack"), () => { _step = 0; ShowSelected(); }, true);
        }
        else
        {
            AddButton(L.T(_lang, "RelationStepKeepOne"), () => { _step = 1; ShowSelected(); }, true);
            if (canCoexist)
                AddButton(L.T(_lang, "RelationStepKeepBoth"), () => RunCoexist(r), true);
            AddButton(L.T(_lang, "RelationStepUnrelated"),
                      () => Settle(r, ModRelationDecision.LeaveAsIs), true);
        }

        // A decision is only a record; the files were changed by the repair, and the restore
        // window is what puts those back. The old "take the decision back" button moved the
        // record and left every renamed file where it was, which read as an undo and was not one.
        if (r.Decision != ModRelationDecision.Undecided)
            AddButton(L.T(_lang, "RelationOpenRestore"), () => _openRestore(r), true);

        var why = CannotCoexist(r.Kind);
        _reason.Text = why ?? string.Empty;
        _reason.Visible = why != null;
    }

    /// <summary>
    /// Everything "keep both" takes, in one go. Separate numbers are only half of it: two entries
    /// in the game's module list under one name leave the user unable to say which mod either came
    /// from, and one outfit twice over lists its accessory twice. Asking for each of the three
    /// separately left two variants of the same mod renumbered and still indistinguishable.
    /// </summary>
    private void RunCoexist(ModRelation r)
    {
        var move = _sideToMove(r);
        if (MessageBox.Show(this, string.Format(L.T(_lang, "RelationCoexistAsk"), move),
                L.T(_lang, "RelationCoexist"), MessageBoxButtons.OKCancel, MessageBoxIcon.Question)
            != DialogResult.OK) return;
        if (!_makeCoexist(r, move)) return;

        if (r.ExistsA && r.ExistsB && _sharedNames(r) > 0) TellApart(r);

        Settle(r, ModRelationDecision.MadeToCoexist);
    }

    /// <summary>
    /// The two things checking a pair actually needs: the folders, to compare them, and the pages
    /// they came from, to see what the author says. Both are done by the main window, which owns
    /// the check on what may be handed to the shell.
    /// </summary>
    private bool BuildMenu()
    {
        _menu.Items.Clear();
        if (_tree.SelectedNode?.Tag is not ModRelation r) return false;

        foreach (var mod in new[] { r.ModA, r.ModB })
        {
            if (_menu.Items.Count > 0) _menu.Items.Add(new ToolStripSeparator());

            var folder = new ToolStripMenuItem(string.Format(L.T(_lang, "RelationOpenFolder"), mod));
            folder.Click += (_, _) => _openFolder(mod);
            _menu.Items.Add(folder);

            var page = _homepageOf(mod);
            var open = new ToolStripMenuItem(page == null
                ? string.Format(L.T(_lang, "RelationNoPage"), mod)
                : string.Format(L.T(_lang, "RelationOpenPage"), mod)) { Enabled = page != null };
            if (page != null) open.Click += (_, _) => _openHomepage(mod);
            _menu.Items.Add(open);
        }

        _menu.Items.Add(new ToolStripSeparator());
        var copy = new ToolStripMenuItem(L.T(_lang, "RelationCopyNames"));
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText($"{r.ModA}\t{r.ModB}"); } catch { /* another app can hold the clipboard */ }
        };
        _menu.Items.Add(copy);
        return true;
    }

    private string? CannotCoexist(ModRelationKind kind) => kind switch
    {
        ModRelationKind.DuplicateInstall => L.T(_lang, "RelationNoCoexistDuplicate"),
        ModRelationKind.SamePathsDifferentContent => L.T(_lang, "RelationNoCoexistVanilla"),
        ModRelationKind.SameModuleTwice => L.T(_lang, "RelationAlreadyCoexist"),
        ModRelationKind.SettledEarlier => L.T(_lang, "RelationSettledNote"),
        _ => null
    };

    private void AddButton(string text, Action click, bool enabled)
    {
        var button = new Button { Text = text, AutoSize = true, Enabled = enabled, Margin = new Padding(0, 0, 6, 0) };
        button.Click += (_, _) => click();
        _buttons.Controls.Add(button);
    }

    private void Switch(ModRelation r, string mod, bool on)
    {
        if (!_setEnabled(mod, on)) return;
        if (string.Equals(mod, r.ModA, StringComparison.OrdinalIgnoreCase)) r.EnabledA = on;
        else r.EnabledB = on;
        // Switching one off settles the pair; switching it back on opens the question again.
        Settle(r, on ? ModRelationDecision.Undecided : ModRelationDecision.SameThing);
    }

    /// <summary>Rename each side's shared module names after its own mod, then redraw the row.</summary>
    private void TellApart(ModRelation r)
    {
        if (MessageBox.Show(this, string.Format(L.T(_lang, "RelationTellApartAsk"), r.ModA, r.ModB),
                L.T(_lang, "RelationTellApartTitle"), MessageBoxButtons.OKCancel, MessageBoxIcon.Question)
            != DialogResult.OK) return;
        _tellApart(r);
        ShowSelected();
    }

    private void Settle(ModRelation r, ModRelationDecision decision)
    {
        r.Decision = decision;
        _decided(r);
        var selected = _tree.SelectedNode;
        Build();
        if (selected?.Tag is ModRelation same) Reselect(same);
    }

    private void Reselect(ModRelation r)
    {
        foreach (TreeNode parent in _tree.Nodes)
            foreach (TreeNode kid in parent.Nodes)
                if (ReferenceEquals(kid.Tag, r)) { _tree.SelectedNode = kid; return; }
    }
}
