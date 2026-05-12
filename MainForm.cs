namespace DivaScanner.WinForms;

public sealed class MainForm : Form
{
    private const string TagMod = "Mod";
    private const string TagConflict = "Conflict";

    // ============ Top area ============
    private readonly TableLayoutPanel _topBar = new()
    {
        Dock = DockStyle.Top, Height = 70, Padding = new Padding(4),
        ColumnCount = 8, RowCount = 2
    };
    private readonly TextBox _modsPathTextBox = new() { ReadOnly = true };
    private readonly Button _selectButton = new() { Text = "浏览...", Width = 80 };
    private readonly Button _scanButton = new() { Text = "开始扫描", Width = 100 };
    private readonly Button _reportButton = new() { Text = "生成报告", Width = 100 };
    private readonly ComboBox _langCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 80 };
    private readonly CheckBox _includeDisabledCheck = new() { Text = "含禁用Mod", Width = 100, Checked = true };
    private readonly CheckBox _showIgnoredCheck = new() { Text = "显示忽略", Width = 90 };
    private readonly ProgressBar _progressBar = new() { Dock = DockStyle.Fill, Height = 20, Style = ProgressBarStyle.Continuous };

    // ============ Content area ============
    private readonly SplitContainer _logSplit = new() { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
    private readonly SplitContainer _topSplit = new() { Dock = DockStyle.Fill, Orientation = Orientation.Vertical };
    private readonly TreeView _modTree = new() { Dock = DockStyle.Fill, ShowNodeToolTips = true };
    private readonly Panel _detailPanel = new() { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle };
    private readonly FlowLayoutPanel _detailLayout = new()
    {
        Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
        Padding = new Padding(8), AutoSize = true
    };
    private readonly RichTextBox _logBox = new() { Dock = DockStyle.Fill, ReadOnly = true };

    // Detail controls
    private readonly Label _detailTitle = new() { AutoSize = true };
    private readonly Button _fixModButton = new() { Width = 170 };
    private readonly Button _ignoreModButton = new() { Width = 140 };
    private readonly Button _fixSelfButton = new() { Width = 170 };
    private readonly Button _fixOpponentButton = new() { Width = 170 };
    private readonly Button _ignoreConflictButton = new() { Width = 140 };
    private readonly Button _restoreButton = new() { Width = 140 };

    // ============ State ============
    private readonly ScanEngine _scanEngine = new();
    private readonly RepairEngine _repairEngine = new();
    private ScanResult? _currentResult;
    private string _inventoryPath = string.Empty;
    private UiLanguage _currentLang = UiLanguage.ZhCn;

    // Tag helpers
    private static string[] ParseNodeTag(TreeNode node) =>
        (node.Tag as string)?.Split('|') ?? Array.Empty<string>();
    private static string IgnoredModKey(string modName) => $"Mod|{modName}|*";
    private static string IgnoredConflictKey(string modName, string type, int id) => $"Conflict|{modName}|{type}|{id}";

    public MainForm()
    {
        Text = "Project DIVA Mod 冲突扫描器";
        Width = 1200; Height = 800;
        MinimumSize = new Size(900, 600);

        // ============ Top bar layout (2 rows × 8 cols via TableLayoutPanel) ============
        // Row 0: [path textbox       ] [browse] [scan] [report] [lang]
        // Row 1: [progress bar       ] [chkDisabled] [chkIgnored]
        _topBar.ColumnStyles.Clear();
        for (int i = 0; i < 8; i++)
            _topBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _topBar.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        _topBar.RowStyles.Add(new RowStyle(SizeType.Percent, 50));

        // Row 0
        _modsPathTextBox.Dock = DockStyle.Fill;
        _topBar.SetColumnSpan(_modsPathTextBox, 3);
        _topBar.Controls.Add(_modsPathTextBox, 0, 0);
        _topBar.Controls.Add(_selectButton, 3, 0);
        _topBar.Controls.Add(_scanButton, 4, 0);
        _topBar.Controls.Add(_reportButton, 5, 0);
        _langCombo.Margin = new Padding(8, 0, 0, 0);
        _topBar.Controls.Add(_langCombo, 6, 0);

        // Row 1
        _progressBar.Margin = new Padding(0, 2, 4, 2);
        _topBar.SetColumnSpan(_progressBar, 4);
        _topBar.Controls.Add(_progressBar, 0, 1);
        _includeDisabledCheck.TextAlign = ContentAlignment.MiddleLeft;
        _showIgnoredCheck.TextAlign = ContentAlignment.MiddleLeft;
        _topBar.Controls.Add(_includeDisabledCheck, 4, 1);
        _topBar.Controls.Add(_showIgnoredCheck, 5, 1);
        _topBar.SetColumnSpan(_includeDisabledCheck, 1);
        _topBar.SetColumnSpan(_showIgnoredCheck, 1);

        // ============ TreeView ============
        _modTree.AfterSelect += ModTree_AfterSelect;
        _modTree.Font = new Font("Consolas", 10);

        // ============ Detail panel ============
        _detailPanel.Padding = new Padding(4);
        _detailTitle.Font = new Font("Consolas", 10, FontStyle.Bold);
        _detailTitle.Margin = new Padding(0, 0, 0, 6);
        _detailLayout.Controls.Add(_detailTitle);
        _detailLayout.Controls.Add(_fixModButton);
        _detailLayout.Controls.Add(_ignoreModButton);
        _detailLayout.Controls.Add(_fixSelfButton);
        _detailLayout.Controls.Add(_fixOpponentButton);
        _detailLayout.Controls.Add(_ignoreConflictButton);
        _detailLayout.Controls.Add(_restoreButton);
        _detailPanel.Controls.Add(_detailLayout);

        // ============ Splits ============
        _topSplit.Panel1.Controls.Add(_modTree);
        _topSplit.Panel2MinSize = 120;
        _topSplit.Panel2.Controls.Add(_detailPanel);
        _logSplit.Panel1.Controls.Add(_topSplit);
        _logSplit.Panel2MinSize = 80;
        _logSplit.Panel2.Controls.Add(_logBox);

        // ============ Add to form (dock order: top to fill) ============
        Controls.Add(_logSplit);
        Controls.Add(_topBar);

        // ============ Events ============
        _selectButton.Click += SelectButton_Click;
        _scanButton.Click += ScanButton_Click;
        _reportButton.Click += ReportButton_Click;
        _langCombo.SelectedIndexChanged += LangCombo_SelectedIndexChanged;
        _includeDisabledCheck.CheckedChanged += IncludeDisabledCheck_Changed;
        _showIgnoredCheck.CheckedChanged += ShowIgnoredCheck_Changed;
        _fixModButton.Click += FixModButton_Click;
        _ignoreModButton.Click += IgnoreModButton_Click;
        _fixSelfButton.Click += FixSelfButton_Click;
        _fixOpponentButton.Click += FixOpponentButton_Click;
        _ignoreConflictButton.Click += IgnoreConflictButton_Click;
        _restoreButton.Click += RestoreButton_Click;

        // Init detail state
        ClearDetailPanel();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        _logSplit.SplitterDistance = (int)(ClientSize.Height * 0.6);
        _topSplit.SplitterDistance = (int)(_topSplit.Width * 0.65);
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
        _progressBar.Value = 0;
        _modTree.Nodes.Clear();
        ClearDetailPanel();
        _logBox.Clear();

        try
        {
            var includeDisabled = _includeDisabledCheck.Checked;
            var result = await Task.Run(() =>
                _scanEngine.Scan(_modsPathTextBox.Text, AppendLog, UpdateProgress, null, includeDisabled));

            _currentResult = result;
            _inventoryPath = Path.Combine(_modsPathTextBox.Text, "mod_inventory.json");

            BeginInvoke(new Action(() => PopulateConflictTree(result)));
            AppendLog($"[DONE] 扫描完成，冲突数: {result.Conflicts.Count}");
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] 扫描失败: {ex.Message}");
            MessageBox.Show(this, ex.ToString(), "扫描失败");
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

    private void PopulateConflictTree(ScanResult result)
    {
        _modTree.BeginUpdate();
        _modTree.Nodes.Clear();

        var showIgnored = _showIgnoredCheck.Checked;
        var ignoredSet = result.Inventory.IgnoredConflicts;

        foreach (var kvp in result.ConflictMap)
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

            foreach (var detail in conflicts)
            {
                var ck = IgnoredConflictKey(modName, detail.Type.ToString(), detail.Id);
                var ci = modIgnored || ignoredSet.Contains(ck);
                if (ci && !showIgnored) continue;

                var opp = Path.GetFileName(Path.GetDirectoryName(detail.OpponentModPath)) ?? detail.OpponentModPath;
                var kid = new TreeNode(
                    $"{(ci ? "[忽略]" : "")} ID:{detail.Id}  ⇄  {opp}");
                kid.Tag = $"Conflict|{modName}|{detail.Type}|{detail.Id}|{opp}|{detail.OpponentModPath}|{(ci ? "1" : "0")}";
                if (ci) kid.ForeColor = Color.Gray;
                modNode.Nodes.Add(kid);
            }

            if (modIgnored) modNode.ForeColor = Color.Gray;
            if (modNode.Nodes.Count > 0)
            {
                _modTree.Nodes.Add(modNode);
                modNode.Expand();
            }
        }

        _modTree.EndUpdate();
    }

    // ==================== Selection / Detail ====================

    private void ModTree_AfterSelect(object? sender, TreeViewEventArgs e)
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

    private void ShowModDetail(string[] tags)
    {
        var mn = tags.Length > 1 ? tags[1] : "";
        var cc = tags.Length > 2 ? tags[2] : "0";
        var ignored = (_currentResult?.Inventory.IgnoredConflicts ?? new()).Contains(IgnoredModKey(mn));

        _detailTitle.Text = $"[Mod] {mn}  ({cc})";
        _fixModButton.Text = "修复此Mod全部冲突"; _fixModButton.Visible = true; _fixModButton.Enabled = !ignored;
        _ignoreModButton.Text = ignored ? "取消忽略此Mod" : "忽略此Mod"; _ignoreModButton.Visible = true;
        _fixSelfButton.Visible = false;
        _fixOpponentButton.Visible = false;
        _ignoreConflictButton.Visible = false;
        _restoreButton.Visible = false;
    }

    private void ShowConflictDetail(string[] tags)
    {
        if (tags.Length < 7) { ClearDetailPanel(); return; }
        var mn = tags[1]; var typ = tags[2]; var id = tags[3];
        var opp = tags[4]; var ignored = tags[6] == "1";

        _detailTitle.Text = $"[冲突] {typ} #{id}";
        _fixModButton.Visible = false;
        _ignoreModButton.Visible = false;
        _fixSelfButton.Text = $"修复自身 ({mn})"; _fixSelfButton.Visible = true; _fixSelfButton.Enabled = !ignored;
        _fixOpponentButton.Text = $"修复对手 ({opp})"; _fixOpponentButton.Visible = true; _fixOpponentButton.Enabled = !ignored;
        _ignoreConflictButton.Visible = !ignored;
        _restoreButton.Visible = ignored;
    }

    private void ClearDetailPanel()
    {
        _detailTitle.Text = "← 选择节点";
        _fixModButton.Visible = false;
        _ignoreModButton.Visible = false;
        _fixSelfButton.Visible = false;
        _fixOpponentButton.Visible = false;
        _ignoreConflictButton.Visible = false;
        _restoreButton.Visible = false;
    }

    // ==================== Actions ====================

    private async void FixModButton_Click(object? sender, EventArgs e)
    {
        if (_modTree.SelectedNode == null || _currentResult == null) return;
        var tags = ParseNodeTag(_modTree.SelectedNode);
        if (tags[0] != TagMod) return;
        var mn = tags[1];
        if (!_currentResult.ConflictMap.TryGetValue(mn, out var list)) return;
        try
        {
            await Task.Run(() => _repairEngine.RepairModConflicts(_modsPathTextBox.Text, mn, list, _currentResult.Inventory));
            AppendLog($"[REPAIR] Mod '{mn}' 全部冲突已修复");
            ScanButton_Click(null, EventArgs.Empty);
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

    private async void FixSelfButton_Click(object? sender, EventArgs e) => await FixConflict(true);
    private async void FixOpponentButton_Click(object? sender, EventArgs e) => await FixConflict(false);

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

    // ==================== Checkboxes ====================

    private void IncludeDisabledCheck_Changed(object? sender, EventArgs e)
    {
        if (_currentResult != null && !string.IsNullOrWhiteSpace(_modsPathTextBox.Text))
            ScanButton_Click(null, e);
    }

    private void ShowIgnoredCheck_Changed(object? sender, EventArgs e)
    {
        RefreshTreeFromMemory();
    }

    // ==================== Refresh (UI only) ====================

    private void RefreshTreeFromMemory()
    {
        if (_currentResult == null) return;
        var inv = InventoryStore.TryLoad(_inventoryPath);
        if (inv != null) _currentResult.Inventory.IgnoredConflicts = inv.IgnoredConflicts;
        BeginInvoke(new Action(() => PopulateConflictTree(_currentResult)));
    }

    // ==================== Log / Progress ====================

    private void AppendLog(string msg)
    {
        if (InvokeRequired) { BeginInvoke(() => AppendLog(msg)); return; }
        _logBox.AppendText($"{DateTime.Now:HH:mm:ss} {msg}{Environment.NewLine}");
        _logBox.ScrollToCaret();
    }

    private void UpdateProgress(int done, int total)
    {
        if (InvokeRequired) { BeginInvoke(() => UpdateProgress(done, total)); return; }
        _progressBar.Style = total < 0 ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
        if (total > 0) { _progressBar.Maximum = Math.Max(1, total); _progressBar.Value = Math.Min(_progressBar.Maximum, done); }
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