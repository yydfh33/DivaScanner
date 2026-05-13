namespace DivaScanner.WinForms;

public sealed class MainForm : Form
{
    private const string TagMod = "Mod";
    private const string TagConflict = "Conflict";

    // ============ Top toolbar ============
    private readonly FlowLayoutPanel _toolbar = new()
    {
        Dock = DockStyle.Top, Height = 40, Padding = new Padding(4),
        WrapContents = false, AutoSize = false
    };
    private readonly TextBox _modsPathTextBox = new() { ReadOnly = true, Width = 300 };
    private readonly Button _selectButton = new() { Text = "浏览...", AutoSize = true };
    private readonly Button _scanButton = new() { Text = "开始扫描", AutoSize = true };
    private readonly Button _reportButton = new() { Text = "生成报告", AutoSize = true };
    private readonly ComboBox _langCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120 };
    private readonly CheckBox _includeDisabledCheck = new() { Text = "含禁用Mod", AutoSize = true, Checked = true };
    private readonly CheckBox _showIgnoredCheck = new() { Text = "显示忽略项", AutoSize = true };

    // ============ Progress area ============
    private readonly Panel _progressPanel = new() { Dock = DockStyle.Top, Height = 30, Padding = new Padding(4) };
    private readonly ProgressBar _progressBar = new() { Dock = DockStyle.Fill, Height = 20, Style = ProgressBarStyle.Continuous };
    private readonly Label _progressLabel = new() { Dock = DockStyle.Right, Width = 120, TextAlign = ContentAlignment.MiddleLeft };

    // ============ Batch action toolbar ============
    private readonly FlowLayoutPanel _batchToolbar = new()
    {
        Dock = DockStyle.Top, Height = 36, Padding = new Padding(4), WrapContents = false
    };
    private readonly Button _batchFixButton = new() { Text = "批量修复 (0)", AutoSize = true };
    private readonly Button _batchIgnoreButton = new() { Text = "批量忽略 (0)", AutoSize = true };
    private readonly Button _expandAllButton = new() { Text = "全部展开", AutoSize = true };
    private readonly Button _collapseAllButton = new() { Text = "全部折叠", AutoSize = true };

    // ============ Content area ============
    private readonly SplitContainer _mainSplit = new() { Dock = DockStyle.Fill, Orientation = Orientation.Vertical };
    private readonly SplitContainer _treeSplit = new() { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
    private readonly TreeView _modTree = new() { Dock = DockStyle.Fill, ShowNodeToolTips = true, CheckBoxes = true };
    private readonly Panel _detailPanel = new() { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle };
    private readonly FlowLayoutPanel _detailLayout = new()
    {
        Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
        Padding = new Padding(8), AutoSize = false
    };
    private readonly RichTextBox _logBox = new() { Dock = DockStyle.Fill, ReadOnly = true };

    // Detail controls
    private readonly Label _detailTitle = new() { AutoSize = true };
    private readonly Label _detailStats = new() { AutoSize = true, ForeColor = Color.Gray };
    private readonly Button _fixModButton = new() { AutoSize = true };
    private readonly Button _ignoreModButton = new() { AutoSize = true };
    private readonly Button _fixSelfButton = new() { AutoSize = true };
    private readonly Button _fixOpponentButton = new() { AutoSize = true };
    private readonly Button _ignoreConflictButton = new() { AutoSize = true };
    private readonly Button _restoreButton = new() { AutoSize = true };

    // ============ Context menu ============
    private readonly ContextMenuStrip _treeContextMenu = new();

    // ============ State ============
    private readonly ScanEngine _scanEngine = new();
    private readonly RepairEngine _repairEngine = new();
    private ScanResult? _currentResult;
    private Dictionary<string, List<ConflictDetail>>? _conflictMap;
    private string _inventoryPath = string.Empty;
    private UiLanguage _currentLang = UiLanguage.ZhCn;

    // Tag helpers
    private static string[] ParseNodeTag(TreeNode node) =>
        (node.Tag as string)?.Split('|') ?? Array.Empty<string>();
    private static string IgnoredModKey(string modName) => $"Mod|{modName}|*";
    private static string IgnoredConflictKey(string modName, string type, int id) => $"Conflict|{modName}|{type}|{id}";

    public MainForm()
    {
        StartPosition = FormStartPosition.CenterScreen;
        WindowState = FormWindowState.Normal;
        Text = "Project DIVA Mod 冲突扫描器";
        Width = 1200; Height = 800;
        MinimumSize = new Size(900, 600);

        // ============ Top toolbar ============
        _toolbar.Controls.Add(new Label { Text = "路径:", AutoSize = true, TextAlign = ContentAlignment.MiddleCenter });
        _toolbar.Controls.Add(_modsPathTextBox);
        _toolbar.Controls.Add(_selectButton);
        _toolbar.Controls.Add(_scanButton);
        _toolbar.Controls.Add(_reportButton);
        _toolbar.Controls.Add(new Label { Text = "语言:", AutoSize = true, TextAlign = ContentAlignment.MiddleCenter });
        _toolbar.Controls.Add(_langCombo);

        // ============ Progress panel ============
        _progressPanel.Controls.Add(_progressBar);
        _progressPanel.Controls.Add(_progressLabel);

        // ============ Batch toolbar ============
        _batchToolbar.Controls.Add(new Label { Text = "批量操作:", AutoSize = true, TextAlign = ContentAlignment.MiddleCenter });
        _batchToolbar.Controls.Add(_batchFixButton);
        _batchToolbar.Controls.Add(_batchIgnoreButton);
        _batchToolbar.Controls.Add(new Label { Text = "  |  ", AutoSize = true });
        _batchToolbar.Controls.Add(_expandAllButton);
        _batchToolbar.Controls.Add(_collapseAllButton);
        _batchToolbar.Controls.Add(_includeDisabledCheck);
        _batchToolbar.Controls.Add(_showIgnoredCheck);

        // ============ TreeView ============
        _modTree.AfterSelect += ModTree_AfterSelect;
        _modTree.AfterCheck += ModTree_AfterCheck;
        _modTree.Font = new Font("Consolas", 10);
        _modTree.ContextMenuStrip = _treeContextMenu;
        BuildContextMenu();

        // ============ Detail panel ============
        _detailPanel.Padding = new Padding(4);
        _detailTitle.Font = new Font("Consolas", 10, FontStyle.Bold);
        _detailTitle.Margin = new Padding(0, 0, 0, 6);
        _detailStats.Margin = new Padding(0, 0, 0, 10);
        _detailLayout.Controls.Add(_detailTitle);
        _detailLayout.Controls.Add(_detailStats);
        _detailLayout.Controls.Add(_fixModButton);
        _detailLayout.Controls.Add(_ignoreModButton);
        _detailLayout.Controls.Add(_fixSelfButton);
        _detailLayout.Controls.Add(_fixOpponentButton);
        _detailLayout.Controls.Add(_ignoreConflictButton);
        _detailLayout.Controls.Add(_restoreButton);
        _detailPanel.Controls.Add(_detailLayout);

        // ============ Splits ============
        _treeSplit.Panel1.Controls.Add(_modTree);
        _treeSplit.Panel2.Controls.Add(_detailPanel);
        _mainSplit.Panel1.Controls.Add(_treeSplit);
        _mainSplit.Panel2.Controls.Add(_logBox);

        // ============ Add to form (dock order: top to fill) ============
        Controls.Add(_mainSplit);
        Controls.Add(_batchToolbar);
        Controls.Add(_progressPanel);
        Controls.Add(_toolbar);

        // ============ Events ============
        _selectButton.Click += SelectButton_Click;
        _scanButton.Click += ScanButton_Click;
        _reportButton.Click += ReportButton_Click;
        _langCombo.SelectedIndexChanged += LangCombo_SelectedIndexChanged;
        _includeDisabledCheck.CheckedChanged += IncludeDisabledCheck_Changed;
        _showIgnoredCheck.CheckedChanged += ShowIgnoredCheck_Changed;
        _batchFixButton.Click += BatchFixButton_Click;
        _batchIgnoreButton.Click += BatchIgnoreButton_Click;
        _expandAllButton.Click += ExpandAllButton_Click;
        _collapseAllButton.Click += CollapseAllButton_Click;
        _fixModButton.Click += FixModButton_Click;
        _ignoreModButton.Click += IgnoreModButton_Click;
        _fixSelfButton.Click += FixSelfButton_Click;
        _fixOpponentButton.Click += FixOpponentButton_Click;
        _ignoreConflictButton.Click += IgnoreConflictButton_Click;
        _restoreButton.Click += RestoreButton_Click;

        // No global handlers - keep constructor minimal

        // Init detail state
        ClearDetailPanel();

        // Init language combo
        _langCombo.Items.AddRange(Enum.GetValues<UiLanguage>().Cast<object>().ToArray());
        _langCombo.SelectedItem = _currentLang;
        UpdateUILanguage();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        _mainSplit.SplitterDistance = (int)(_mainSplit.Height * 0.7);
        _treeSplit.SplitterDistance = (int)(_treeSplit.Height * 0.6);
    }

    // ==================== Button handlers ====================

    private void SelectButton_Click(object? sender, EventArgs e)
    {
        using var dlg = new FolderBrowserDialog();
        if (dlg.ShowDialog(this) == DialogResult.OK)
            _modsPathTextBox.Text = dlg.SelectedPath;
    }

    private async void ScanButton_Click(object? sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_modsPathTextBox.Text) || !Directory.Exists(_modsPathTextBox.Text))
        {
            MessageBox.Show(this, "请先选择有效的 Mods 目录。");
            return;
        }

        _scanButton.Enabled = false;
        _progressBar.Style = ProgressBarStyle.Marquee;
        _progressLabel.Text = "扫描中...";
        _modTree.Nodes.Clear();
        ClearDetailPanel();
        _logBox.Clear();

        try
        {
            var includeDisabled = _includeDisabledCheck.Checked;
            var result = await Task.Run(() =>
                _scanEngine.Scan(_modsPathTextBox.Text, AppendLog, UpdateProgress, null, includeDisabled));

            _currentResult = result;
            _conflictMap = result.BuildConflictMap();
            _inventoryPath = Path.Combine(_modsPathTextBox.Text, "mod_inventory.json");

            PopulateConflictTree();
            _progressBar.Style = ProgressBarStyle.Continuous;
            _progressBar.Value = _progressBar.Maximum;
            _progressLabel.Text = $"扫描完成，冲突数: {result.Conflicts.Count}";
            AppendLog($"[DONE] 扫描完成，冲突数: {result.Conflicts.Count}");
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] 扫描失败: {ex.Message}");
            MessageBox.Show(this, ex.ToString(), "扫描失败");
            _progressLabel.Text = "扫描失败";
        }
        finally
        {
            _scanButton.Enabled = true;
        }
    }

    private void ReportButton_Click(object? sender, EventArgs e)
    {
        if (_currentResult?.Inventory is null || string.IsNullOrWhiteSpace(_modsPathTextBox.Text))
            return;
        _repairEngine.WriteReport(_modsPathTextBox.Text, _currentResult.Inventory);
        AppendLog("[REPORT] 已生成 mod_id_report.txt");
    }

    // ==================== TreeView ====================

    private void PopulateConflictTree()
    {
        try
        {
            if (_currentResult == null) return;

            _modTree.BeginUpdate();
            try
            {
                _modTree.Nodes.Clear();

                var showIgnored = _showIgnoredCheck.Checked;
                var ignoredSet = _currentResult.Inventory.IgnoredConflicts;
                var map = _conflictMap ?? new Dictionary<string, List<ConflictDetail>>();

                foreach (var kvp in map)
                {
                    var modName = kvp.Key;
                    var conflicts = kvp.Value;
                    var modIgnored = ignoredSet.Contains(IgnoredModKey(modName));

                    var visibleCount = conflicts.Count(c =>
                        !modIgnored && !ignoredSet.Contains(IgnoredConflictKey(modName, c.Type.ToString(), c.Id)));

                    if (modIgnored && !showIgnored) continue;
                    if (conflicts.Count == 0) continue;

                    var prefix = modIgnored ? "[忽略]" : "";
                    var modNode = new TreeNode($"[+] {modName} {prefix}({visibleCount}/{conflicts.Count})");
                    modNode.Tag = $"Mod|{modName}|{conflicts.Count}";
                    if (modIgnored) modNode.ForeColor = Color.Gray;
                    modNode.Checked = modIgnored;

                    foreach (var detail in conflicts)
                    {
                        var ck = IgnoredConflictKey(modName, detail.Type.ToString(), detail.Id);
                        var ci = modIgnored || ignoredSet.Contains(ck);
                        if (ci && !showIgnored) continue;

                        var opp = detail.OpponentModName;
                        var kid = new TreeNode(
                            $"{(ci ? "[忽略]" : "")} ID:{detail.Id}  ⇄  {opp}");
                        kid.Tag = $"Conflict|{modName}|{detail.Type}|{detail.Id}|{opp}|{detail.OpponentModPath}|{(ci ? "1" : "0")}";
                        if (ci) kid.ForeColor = Color.Gray;
                        kid.Checked = ci;
                        modNode.Nodes.Add(kid);
                    }

                    if (modNode.Nodes.Count > 0)
                    {
                        _modTree.Nodes.Add(modNode);
                    }
                }

                UpdateBatchButtonText();
            }
            finally
            {
                _modTree.EndUpdate();
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] PopulateConflictTree: {ex.Message}");
            MessageBox.Show(this, ex.ToString(), "Error in PopulateConflictTree");
        }
    }

    private void ModTree_AfterSelect(object? sender, TreeViewEventArgs e)
    {
        try
        {
            if (e.Node is null) { ClearDetailPanel(); return; }
            var tags = ParseNodeTag(e.Node);
            if (tags.Length < 2) { ClearDetailPanel(); return; }

            switch (tags[0])
            {
                case TagMod: ShowModDetail(tags); break;
                case TagConflict: ShowConflictDetail(tags); break;
                default: ClearDetailPanel(); break;
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] AfterSelect: {ex.Message}");
            ClearDetailPanel();
        }
    }

    private void ModTree_AfterCheck(object? sender, TreeViewEventArgs e)
    {
        try
        {
            if (e.Node is null) return;
            var tags = ParseNodeTag(e.Node);
            if (tags.Length < 2) return;

            // Cascade: checking a mod node checks all children
            if (tags[0] == TagMod && e.Node.Nodes.Count > 0)
            {
                foreach (TreeNode child in e.Node.Nodes)
                    if (child.Checked != e.Node.Checked) child.Checked = e.Node.Checked;
            }

            // Cascade: checking a conflict node auto-checks same (Type, Id) across all mods
            if (tags[0] == TagConflict && tags.Length >= 4 && e.Node.Checked)
            {
                var type = tags[2];
                var id = tags[3];
                foreach (TreeNode modNode in _modTree.Nodes)
                {
                    foreach (TreeNode child in modNode.Nodes)
                    {
                        var ct = ParseNodeTag(child);
                        if (ct.Length >= 4 && ct[0] == TagConflict && ct[2] == type && ct[3] == id)
                            if (!child.Checked) child.Checked = true;
                    }
                }
            }

            UpdateBatchButtonText();
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] AfterCheck: {ex.Message}");
        }
    }

    private void ShowModDetail(string[] tags)
    {
        try
        {
            var mn = tags.Length > 1 ? tags[1] : "";
            var cc = tags.Length > 2 ? tags[2] : "0";
            var ignored = (_currentResult?.Inventory.IgnoredConflicts ?? new()).Contains(IgnoredModKey(mn));

            _detailTitle.Text = $"[Mod] {mn}  ({cc})";
            _detailStats.Text = $"共 {cc} 个冲突";
            _fixModButton.Text = L.T(_currentLang, "FixThisMod") + $" ({mn})";
            _fixModButton.Visible = true; _fixModButton.Enabled = !ignored;
            _ignoreModButton.Text = ignored ? L.T(_currentLang, "Restore") : L.T(_currentLang, "IgnoreThisMod");
            _ignoreModButton.Visible = true;
            _fixSelfButton.Visible = false;
            _fixOpponentButton.Visible = false;
            _ignoreConflictButton.Visible = false;
            _restoreButton.Visible = false;
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] ShowModDetail: {ex.Message}");
            ClearDetailPanel();
        }
    }

    private void ShowConflictDetail(string[] tags)
    {
        try
        {
            if (tags.Length < 7) { ClearDetailPanel(); return; }
            var mn = tags[1]; var typ = tags[2]; var id = tags[3];
            var opp = tags[4]; var ignored = tags[6] == "1";

            _detailTitle.Text = $"[冲突] {typ} #{id}";
            _detailStats.Text = $"冲突方: {mn} ⇄ {opp}";
            _fixModButton.Visible = false;
            _ignoreModButton.Visible = false;
            _fixSelfButton.Text = L.T(_currentLang, "FixSelf") + $" ({mn})";
            _fixSelfButton.Visible = true; _fixSelfButton.Enabled = !ignored;
            _fixOpponentButton.Text = L.T(_currentLang, "FixOpponent") + $" ({opp})";
            _fixOpponentButton.Visible = true; _fixOpponentButton.Enabled = !ignored;
            _ignoreConflictButton.Visible = !ignored;
            _restoreButton.Visible = ignored;
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] ShowConflictDetail: {ex.Message}");
            ClearDetailPanel();
        }
    }

    private void ClearDetailPanel()
    {
        _detailTitle.Text = "← 选择节点";
        _detailStats.Text = "";
        _fixModButton.Visible = false;
        _ignoreModButton.Visible = false;
        _fixSelfButton.Visible = false;
        _fixOpponentButton.Visible = false;
        _ignoreConflictButton.Visible = false;
        _restoreButton.Visible = false;
    }

    // ==================== Context Menu ====================

    private void BuildContextMenu()
    {
        _treeContextMenu.Items.Clear();
        _treeContextMenu.Items.Add("修复自身", null, (_, _) => FixSelfButton_Click(this, EventArgs.Empty));
        _treeContextMenu.Items.Add("修复对手", null, (_, _) => FixOpponentButton_Click(this, EventArgs.Empty));
        _treeContextMenu.Items.Add(new ToolStripSeparator());
        _treeContextMenu.Items.Add("忽略此冲突", null, (_, _) => IgnoreConflictButton_Click(this, EventArgs.Empty));
        _treeContextMenu.Items.Add("恢复此冲突", null, (_, _) => RestoreButton_Click(this, EventArgs.Empty));
        _treeContextMenu.Opening += (_, e) =>
        {
            var node = _modTree.SelectedNode;
            if (node == null) { e.Cancel = true; return; }
            var tags = ParseNodeTag(node);
            bool isConflict = tags.Length > 0 && tags[0] == TagConflict;
            bool ignored = tags.Length > 6 && tags[6] == "1";
            _treeContextMenu.Items[0].Visible = isConflict;
            _treeContextMenu.Items[1].Visible = isConflict;
            _treeContextMenu.Items[3].Visible = isConflict && !ignored;
            _treeContextMenu.Items[4].Visible = isConflict && ignored;
        };
    }

    // ==================== Actions ====================

    private void FixModButton_Click(object? sender, EventArgs e)
    {
        if (_modTree.SelectedNode == null || _currentResult == null) return;
        var tags = ParseNodeTag(_modTree.SelectedNode);
        if (tags[0] != TagMod) return;
        var mn = tags[1];
        if (_conflictMap == null || !_conflictMap.TryGetValue(mn, out var list)) return;
        try
        {
            _progressLabel.Text = $"修复 Mod '{mn}' 中...";
            Task.Run(() => _repairEngine.RepairModConflicts(_modsPathTextBox.Text, mn, list, _currentResult.Inventory))
                .ContinueWith(_ =>
                {
                    AppendLog($"[REPAIR] Mod '{mn}' 全部冲突已修复");
                    Invoke(() => { _progressLabel.Text = "修复完成"; ScanButton_Click(null, EventArgs.Empty); });
                });
        }
        catch (Exception ex) { AppendLog($"[ERROR] {ex.Message}"); MessageBox.Show(this, ex.ToString(), "修复失败"); }
    }

    private void IgnoreModButton_Click(object? sender, EventArgs e)
    {
        if (_modTree.SelectedNode == null) return;
        var tags = ParseNodeTag(_modTree.SelectedNode);
        if (tags[0] != TagMod) return;
        var mn = tags[1];
        var ignoring = !_ignoreModButton.Text.Contains("取消");
        InventoryStore.ToggleIgnoreConflict(_inventoryPath, IgnoredModKey(mn), ignoring);
        AppendLog(ignoring ? $"[IGNORE] Mod '{mn}'" : $"[RESTORE] Mod '{mn}'");
        RefreshTreeFromMemory();
    }

    private void FixSelfButton_Click(object? sender, EventArgs e) => _ = FixConflict(true);
    private void FixOpponentButton_Click(object? sender, EventArgs e) => _ = FixConflict(false);

    private async Task FixConflict(bool self)
    {
        if (_modTree.SelectedNode == null || _currentResult == null) return;
        var tags = ParseNodeTag(_modTree.SelectedNode);
        if (tags[0] != TagConflict || tags.Length < 7) return;
        if (!int.TryParse(tags[3], out var id)) return;
        if (!Enum.TryParse<DbIdType>(tags[2], out var typ)) return;

        var conflict = _currentResult.Conflicts.FirstOrDefault(c => c.Type == typ && c.Id == id);
        if (conflict == null) return;

        var tgtMod = self ? tags[1] : tags[4];
        var tgt = conflict.Parties.FirstOrDefault(p => string.Equals(p.ModName, tgtMod, StringComparison.OrdinalIgnoreCase));
        if (tgt == null) return;

        try
        {
            await Task.Run(() => _repairEngine.Repair(_modsPathTextBox.Text, conflict, tgt, _currentResult.Inventory));
            AppendLog($"[REPAIR] {typ}#{id} in {tgtMod}");
            ScanButton_Click(null, EventArgs.Empty);
        }
        catch (Exception ex) { AppendLog($"[ERROR] {ex.Message}"); MessageBox.Show(this, ex.ToString(), "修复失败"); }
    }

    private void IgnoreConflictButton_Click(object? sender, EventArgs e)
    {
        if (_modTree.SelectedNode == null) return;
        var t = ParseNodeTag(_modTree.SelectedNode);
        if (t[0] != TagConflict || t.Length < 7) return;
        InventoryStore.ToggleIgnoreConflict(_inventoryPath, IgnoredConflictKey(t[1], t[2], int.Parse(t[3])), true);
        AppendLog($"[IGNORE] {t[2]}#{t[3]}");
        RefreshTreeFromMemory();
    }

    private void RestoreButton_Click(object? sender, EventArgs e)
    {
        if (_modTree.SelectedNode == null) return;
        var t = ParseNodeTag(_modTree.SelectedNode);
        if (t[0] != TagConflict || t.Length < 7) return;
        InventoryStore.ToggleIgnoreConflict(_inventoryPath, IgnoredConflictKey(t[1], t[2], int.Parse(t[3])), false);
        AppendLog($"[RESTORE] {t[2]}#{t[3]}");
        RefreshTreeFromMemory();
    }

    // ==================== Batch operations ====================

    private void UpdateBatchButtonText()
    {
        var checkedCount = CountCheckedConflicts();
        _batchFixButton.Text = $"批量修复 ({checkedCount})";
        _batchIgnoreButton.Text = $"批量忽略 ({checkedCount})";
        _batchFixButton.Enabled = checkedCount > 0;
        _batchIgnoreButton.Enabled = checkedCount > 0;
    }

    private int CountCheckedConflicts()
    {
        int count = 0;
        foreach (TreeNode modNode in _modTree.Nodes)
            foreach (TreeNode child in modNode.Nodes)
                if (child.Checked) count++;
        return count;
    }

    private List<(string modName, DbIdType type, int id, string[] tags)> GetCheckedConflicts()
    {
        var list = new List<(string, DbIdType, int, string[])>();
        foreach (TreeNode modNode in _modTree.Nodes)
            foreach (TreeNode child in modNode.Nodes)
                if (child.Checked)
                {
                    var t = ParseNodeTag(child);
                    if (t.Length >= 4 && int.TryParse(t[3], out var id) && Enum.TryParse<DbIdType>(t[2], out var typ))
                        list.Add((t[1], typ, id, t));
                }
        return list;
    }

    private async void BatchFixButton_Click(object? sender, EventArgs e)
    {
        var conflicts = GetCheckedConflicts();
        if (conflicts.Count == 0) return;

        _progressLabel.Text = $"批量修复 {conflicts.Count} 个冲突...";
        try
        {
            foreach (var (modName, type, id, tags) in conflicts)
            {
                var conflict = _currentResult?.Conflicts.FirstOrDefault(c => c.Type == type && c.Id == id);
                if (conflict == null) continue;
                var tgt = conflict.Parties.FirstOrDefault(p => string.Equals(p.ModName, modName, StringComparison.OrdinalIgnoreCase));
                if (tgt == null) continue;
                await Task.Run(() => _repairEngine.Repair(_modsPathTextBox.Text, conflict, tgt, _currentResult!.Inventory));
                AppendLog($"[REPAIR] {type}#{id} in {modName}");
            }
            ScanButton_Click(null, EventArgs.Empty);
        }
        catch (Exception ex) { AppendLog($"[ERROR] {ex.Message}"); MessageBox.Show(this, ex.ToString(), "批量修复失败"); }
    }

    private void BatchIgnoreButton_Click(object? sender, EventArgs e)
    {
        var conflicts = GetCheckedConflicts();
        if (conflicts.Count == 0) return;

        foreach (var (modName, type, id, tags) in conflicts)
        {
            InventoryStore.ToggleIgnoreConflict(_inventoryPath, IgnoredConflictKey(modName, type.ToString(), id), true);
            AppendLog($"[IGNORE] {type}#{id} in {modName}");
        }
        RefreshTreeFromMemory();
    }

    private void ExpandAllButton_Click(object? sender, EventArgs e)
    {
        _modTree.BeginUpdate();
        foreach (TreeNode node in _modTree.Nodes) node.Expand();
        _modTree.EndUpdate();
    }

    private void CollapseAllButton_Click(object? sender, EventArgs e)
    {
        _modTree.BeginUpdate();
        foreach (TreeNode node in _modTree.Nodes) node.Collapse();
        _modTree.EndUpdate();
    }

    // ==================== Checkboxes ====================

    private void IncludeDisabledCheck_Changed(object? sender, EventArgs e)
    {
        // Only refresh UI from memory - do NOT re-scan
        if (_currentResult != null)
            RefreshTreeFromMemory();
    }

    private void ShowIgnoredCheck_Changed(object? sender, EventArgs e)
    {
        RefreshTreeFromMemory();
    }

    // ==================== Refresh (UI only) ====================

    private bool _isRefreshing;
    private async void RefreshTreeFromMemory()
    {
        if (_currentResult == null || _isRefreshing) return;
        _isRefreshing = true;

        try
        {
            await Task.Run(() =>
            {
                var inv = InventoryStore.TryLoad(_inventoryPath);
                if (inv != null) _currentResult!.Inventory.IgnoredConflicts = inv.IgnoredConflicts;
                _conflictMap = _currentResult!.BuildConflictMap();
            });

            Invoke(new MethodInvoker(PopulateConflictTree));
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] RefreshTreeFromMemory: {ex.Message}");
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    // ==================== Log / Progress ====================

    private void AppendLog(string msg)
    {
        if (InvokeRequired) { Invoke(() => AppendLog(msg)); return; }
        _logBox.AppendText($"{DateTime.Now:HH:mm:ss} {msg}{Environment.NewLine}");
        _logBox.ScrollToCaret();
    }

    private void UpdateProgress(int done, int total)
    {
        if (InvokeRequired) { Invoke(() => UpdateProgress(done, total)); return; }
        if (total < 0)
        {
            _progressBar.Style = ProgressBarStyle.Marquee;
            _progressLabel.Text = "扫描中...";
        }
        else
        {
            _progressBar.Style = ProgressBarStyle.Continuous;
            _progressBar.Maximum = Math.Max(1, total);
            _progressBar.Value = Math.Min(_progressBar.Maximum, done);
            _progressLabel.Text = $"{done}/{total}";
        }
    }

    // ==================== Language ====================

    private void LangCombo_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_langCombo.SelectedItem is UiLanguage lang)
        { _currentLang = lang; UpdateUILanguage(); }
    }

    private void UpdateUILanguage()
    {
        _selectButton.Text = L.T(_currentLang, "SelectModsDir");
        _scanButton.Text = L.T(_currentLang, "StartScan");
        _reportButton.Text = L.T(_currentLang, "ExportReport");
        Text = L.T(_currentLang, "AppTitle");
        _includeDisabledCheck.Text = L.T(_currentLang, "IncludeDisabledMods");
        _showIgnoredCheck.Text = L.T(_currentLang, "ShowIgnoredConflicts");
        _batchFixButton.Text = "批量修复 (0)";
        _batchIgnoreButton.Text = "批量忽略 (0)";
        _expandAllButton.Text = L.T(_currentLang, "ExpandAll") ?? "全部展开";
        _collapseAllButton.Text = L.T(_currentLang, "CollapseAll") ?? "全部折叠";
        _fixModButton.Text = L.T(_currentLang, "FixThisMod");
        _ignoreModButton.Text = L.T(_currentLang, "IgnoreThisMod");
        _fixSelfButton.Text = L.T(_currentLang, "FixSelf");
        _fixOpponentButton.Text = L.T(_currentLang, "FixOpponent");
        _ignoreConflictButton.Text = L.T(_currentLang, "IgnoreConflict");
        _restoreButton.Text = L.T(_currentLang, "Restore");
        if (_modTree.SelectedNode != null)
            ModTree_AfterSelect(null, new TreeViewEventArgs(_modTree.SelectedNode));
    }
}
