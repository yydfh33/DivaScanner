// Aliased rather than a plain using: that namespace also has a ContentAlignment,
// which would collide with System.Drawing.ContentAlignment used across this form.
using CheckBoxState = System.Windows.Forms.VisualStyles.CheckBoxState;
using CheckBoxRenderer = System.Windows.Forms.CheckBoxRenderer;

namespace DivaScanner.WinForms;

public sealed class MainForm : Form
{
    private const string TagMod = "Mod";
    private const string TagConflict = "Conflict";
    private const string TagConflictGroup = "ConflictGroup";
    private const string TagPlaceholder = "Placeholder";

    private const int StateUnchecked = 0;
    private const int StateChecked = 1;
    private const int StateMixed = 2;

    private static bool IsChecked(TreeNode node) => node.StateImageIndex == StateChecked;

    // Strikeout font for ignored rows (grey is reserved for disabled mods)
    private Font? _strikeoutFont;

    // Muted tints so the row stays readable; each conflict type gets its own.
    private static Color TypeColorOf(DbIdType type) => type switch
    {
        DbIdType.ObjectSet => Color.FromArgb(232, 240, 254),   // blue
        DbIdType.Object    => Color.FromArgb(226, 245, 240),   // teal
        DbIdType.Texture   => Color.FromArgb(232, 245, 233),   // green
        DbIdType.Sprite    => Color.FromArgb(243, 235, 250),   // purple
        DbIdType.Aet       => Color.FromArgb(255, 243, 224),   // amber
        _ => Color.Transparent
    };

    // Severity tint for the total column: clashing with vanilla data is the worst case.
    private static Color SeverityColorOf(bool hitsBaseGame, int total) =>
        hitsBaseGame ? Color.FromArgb(255, 205, 210) :      // red
        total >= 100 ? Color.FromArgb(255, 224, 178) :      // orange
        total >= 10  ? Color.FromArgb(255, 249, 196) :      // yellow
                       Color.Transparent;

    // Column layout, measured from the right edge so the tree can be resized.
    // Sized from the actual header text at load time: fixed pixel widths were far
    // too narrow once the display scaling enlarged the font.
    private int ColWidth = 62;
    private int TotalColWidth = 70;
    private static readonly DbIdType[] ColumnTypes = new[]
    {
        DbIdType.ObjectSet, DbIdType.Object, DbIdType.Texture, DbIdType.Sprite, DbIdType.Aet
    };

    /// <summary>
    /// Selection state lives here rather than on TreeNode.StateImageIndex, which would
    /// vanish when a branch is collapsed under lazy loading. Keys are (ModName, Type, Id).
    /// </summary>
    private readonly HashSet<(string ModName, DbIdType Type, int Id)> _checkedKeys = new();

    // ============ Top toolbar ============
    // Wrapping panels: controls spill onto a second row instead of being clipped.
    private readonly FlowLayoutPanel _toolbar = new()
    {
        Dock = DockStyle.Top, Padding = new Padding(4),
        WrapContents = true, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink
    };
    private readonly Label _pathLabel = new() { AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(3, 7, 3, 3) };
    private readonly TextBox _modsPathTextBox = new() { ReadOnly = true, Width = 300, Margin = new Padding(3, 4, 3, 3) };
    private readonly Button _selectButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Button _scanButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Button _reportButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Label _langLabel = new() { AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(3, 7, 3, 3) };
    private readonly ComboBox _langCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170, Margin = new Padding(3, 4, 3, 3) };
    private readonly CheckBox _includeDisabledCheck = new() { AutoSize = true, Checked = true, Margin = new Padding(3, 7, 3, 3) };
    private readonly CheckBox _showIgnoredCheck = new() { AutoSize = true, Margin = new Padding(3, 7, 3, 3) };

    // ============ Progress area ============
    private readonly Panel _progressPanel = new() { Dock = DockStyle.Top, Height = 30, Padding = new Padding(4) };
    private readonly ProgressBar _progressBar = new() { Dock = DockStyle.Fill, Height = 20, Style = ProgressBarStyle.Continuous };
    private readonly Label _progressLabel = new() { Dock = DockStyle.Right, Width = 120, TextAlign = ContentAlignment.MiddleLeft };

    // ============ Batch action toolbar ============
    private readonly FlowLayoutPanel _batchToolbar = new()
    {
        Dock = DockStyle.Top, Padding = new Padding(4),
        WrapContents = true, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink
    };
    private readonly Label _batchLabel = new() { AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(3, 7, 3, 3) };
    private readonly Button _batchFixButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Button _batchIgnoreButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Button _batchRestoreButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Button _expandAllButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Button _collapseAllButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Label _sortLabel = new() { AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(3, 7, 3, 3) };
    private readonly ComboBox _sortCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150, Margin = new Padding(3, 4, 3, 3) };
    private readonly Label _viewLabel = new() { AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(3, 7, 3, 3) };
    private readonly RadioButton _viewByModRadio = new() { AutoSize = true, Checked = true, Margin = new Padding(3, 7, 3, 3) };
    private readonly RadioButton _viewByIdRadio = new() { AutoSize = true, Margin = new Padding(3, 7, 3, 3) };

    // ============ Content area ============
    private readonly SplitContainer _mainSplit = new() { Dock = DockStyle.Fill, Orientation = Orientation.Vertical };
    private readonly SplitContainer _treeSplit = new() { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
    private readonly TreeView _modTree = new() { Dock = DockStyle.Fill, ShowNodeToolTips = true, CheckBoxes = false };
    private readonly Panel _columnHeader = new() { Dock = DockStyle.Top };
    private readonly Panel _detailPanel = new() { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle };
    private readonly FlowLayoutPanel _detailLayout = new()
    {
        Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
        Padding = new Padding(8), AutoSize = false
    };
    private readonly Panel _logPanel = new() { Dock = DockStyle.Fill };
    private readonly FlowLayoutPanel _logHeader = new()
    {
        Dock = DockStyle.Top, Padding = new Padding(4, 2, 4, 2),
        WrapContents = true, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink
    };
    private readonly Label _logLabel = new() { AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(3, 6, 8, 3) };
    private readonly Label _logLevelLabel = new() { AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(3, 7, 3, 3) };
    private readonly ComboBox _logLevelCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 100, Margin = new Padding(3, 4, 3, 3) };
    private readonly Button _copyLogButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Button _clearLogButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Button _dumpDiagButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Button _openLogButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly RichTextBox _logBox = new() { Dock = DockStyle.Fill, ReadOnly = true };

    // Detail controls. Buttons carry a fixed caption only; the mod name lives in
    // _detailStats so a long name wraps instead of stretching a button off-panel.
    private readonly Label _detailTitle = new() { AutoSize = true };
    private readonly Label _detailStats = new() { AutoSize = true, ForeColor = Color.Gray };
    private readonly Button _fixModButton = new() { AutoSize = true, Margin = new Padding(0, 0, 0, 4) };
    private readonly Button _ignoreModButton = new() { AutoSize = true, Margin = new Padding(0, 0, 0, 4) };
    private readonly Button _restoreModButton = new() { AutoSize = true, Margin = new Padding(0, 0, 0, 4) };
    private readonly Button _fixSelfButton = new() { AutoSize = true, Margin = new Padding(0, 0, 0, 4) };
    private readonly Button _fixOpponentButton = new() { AutoSize = true, Margin = new Padding(0, 0, 0, 4) };
    private readonly Button _ignoreConflictButton = new() { AutoSize = true, Margin = new Padding(0, 0, 0, 4) };
    private readonly Button _restoreButton = new() { AutoSize = true, Margin = new Padding(0, 0, 0, 4) };

    // ============ Context menu ============
    private readonly ContextMenuStrip _treeContextMenu = new();

    // ============ State ============
    private readonly ScanEngine _scanEngine = new();
    private readonly RepairEngine _repairEngine = new();
    private ScanResult? _currentResult;
    private Dictionary<string, List<ConflictDetail>>? _conflictMap;
    private string _inventoryPath = string.Empty;
    private UiLanguage _currentLang = UiLanguage.ZhCn;
    private bool _suppressSortEvent;

    // Log buffering: the scan produces one line per file, far faster than a text box can render
    private const int LogBufferLimit = 5000;
    private const int LogBoxLineLimit = 4000;
    private readonly List<string> _logBuffer = new();
    private readonly System.Windows.Forms.Timer _logTimer = new() { Interval = 200 };

    // Remembers the last mods folder so it does not have to be picked every launch
    private static readonly string s_settingsPath =
        Path.Combine(AppContext.BaseDirectory, "divascanner.settings");

    // Cached counts so a checkbox click does not rescan the whole tree
    private int _checkedCount;
    private int _lastProgressPercent = -1;

    // Tracks the background ignore-list save so shutdown can wait for it to land
    private Task _pendingSave = Task.CompletedTask;

    // Mods disabled via config.toml; shown greyed out with a [Disabled] tag
    private HashSet<string> _disabledMods = new(StringComparer.OrdinalIgnoreCase);

    // Multi-select support: Ctrl+click to toggle, Shift+click to range select
    private readonly List<TreeNode> _selectedRows = new();
    private TreeNode? _anchorRow;

    // Column data cache for high-performance drawing
    private readonly Dictionary<string, RowStats> _rowStats = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Mod list ordering; index matches the entries of _sortCombo.</summary>
    private enum SortMode
    {
        Name = 0,
        ConflictIdCount = 1,
        OpponentModCount = 2
    }

    /// <summary>Combo entry that renders a language as "简体中文 (zh-CN)".</summary>
    private sealed class LangItem
    {
        public LangItem(UiLanguage lang) => Lang = lang;
        public UiLanguage Lang { get; }
        public override string ToString() => L.DisplayName(Lang);
    }

    /// <summary>
    /// Per-row column values, computed once when the tree is built: the paint path
    /// must not walk the conflict list for performance.
    /// </summary>
    private sealed class RowStats
    {
        public int[] TypeCounts = new int[5];    // One count per DbIdType (0-4)
        public int Total;
        public bool HitsBaseGame;
        public bool Ignored;
    }

    // Tag helpers
    private static string[] ParseNodeTag(TreeNode node) =>
        (node.Tag as string)?.Split('|') ?? Array.Empty<string>();
    private static string IgnoredModKey(string modName) => $"Mod|{modName}|*";
    private static string IgnoredConflictKey(string modName, string type, int id) => $"Conflict|{modName}|{type}|{id}";

    /// <summary>Selection key for a conflict node, or null if the tag is not a conflict.</summary>
    private static (string, DbIdType, int)? ConflictKeyOf(TreeNode node)
    {
        var t = ParseNodeTag(node);
        if (t.Length < 4 || t[0] != TagConflict) return null;
        if (!Enum.TryParse<DbIdType>(t[2], out var type)) return null;
        if (!int.TryParse(t[3], out var id)) return null;
        return (t[1], type, id);
    }

    /// <summary>Check if a conflict node's key is in the checked set.</summary>
    private bool IsKeyChecked(TreeNode node)
    {
        var key = ConflictKeyOf(node);
        return key != null && _checkedKeys.Contains(key.Value);
    }

    public MainForm()
    {
        StartPosition = FormStartPosition.CenterScreen;
        WindowState = FormWindowState.Normal;
        Text = L.T(_currentLang, "AppTitle");
        Width = 1200; Height = 800;
        MinimumSize = new Size(900, 600);
        // Follows the system UI font, so it scales with DPI and has CJK glyphs
        Font = SystemFonts.MessageBoxFont ?? Font;

        // ============ Top toolbar ============
        _toolbar.Controls.Add(_pathLabel);
        _toolbar.Controls.Add(_modsPathTextBox);
        _toolbar.Controls.Add(_selectButton);
        _toolbar.Controls.Add(_scanButton);
        _toolbar.Controls.Add(_reportButton);
        _toolbar.Controls.Add(_langLabel);
        _toolbar.Controls.Add(_langCombo);

        // ============ Progress panel ============
        _progressPanel.Controls.Add(_progressBar);
        _progressPanel.Controls.Add(_progressLabel);

        // ============ Batch toolbar ============
        _batchToolbar.Controls.Add(_batchLabel);
        _batchToolbar.Controls.Add(_batchFixButton);
        _batchToolbar.Controls.Add(_batchIgnoreButton);
        _batchToolbar.Controls.Add(_batchRestoreButton);
        _batchToolbar.Controls.Add(_expandAllButton);
        _batchToolbar.Controls.Add(_collapseAllButton);
        _batchToolbar.Controls.Add(_viewLabel);
        _batchToolbar.Controls.Add(_viewByModRadio);
        _batchToolbar.Controls.Add(_viewByIdRadio);
        _batchToolbar.Controls.Add(_sortLabel);
        _batchToolbar.Controls.Add(_sortCombo);
        _batchToolbar.Controls.Add(_includeDisabledCheck);
        _batchToolbar.Controls.Add(_showIgnoredCheck);

        // ============ TreeView ============
        _modTree.AfterSelect += ModTree_AfterSelect;
        _modTree.MouseDown += ModTree_MouseDown;
        _modTree.KeyDown += ModTree_KeyDown;
        _modTree.BeforeExpand += ModTree_BeforeExpand;
        _modTree.DrawMode = TreeViewDrawMode.OwnerDrawText;
        _modTree.DrawNode += ModTree_DrawNode;
        BuildStateImages();
        _modTree.ContextMenuStrip = _treeContextMenu;
        _treeContextMenu.Opening += TreeContextMenu_Opening;
        BuildContextMenu();

        // ============ Detail panel ============
        _detailPanel.Padding = new Padding(4);
        _detailTitle.Font = new Font(Font, FontStyle.Bold);
        _detailTitle.Margin = new Padding(0, 0, 0, 6);
        _detailStats.Margin = new Padding(0, 0, 0, 10);
        _detailPanel.SizeChanged += (_, _) => ApplyDetailLabelWidth();
        _detailLayout.Controls.Add(_detailTitle);
        _detailLayout.Controls.Add(_detailStats);
        _detailLayout.Controls.Add(_fixModButton);
        _detailLayout.Controls.Add(_ignoreModButton);
        _detailLayout.Controls.Add(_restoreModButton);
        _detailLayout.Controls.Add(_fixSelfButton);
        _detailLayout.Controls.Add(_fixOpponentButton);
        _detailLayout.Controls.Add(_ignoreConflictButton);
        _detailLayout.Controls.Add(_restoreButton);
        _detailPanel.Controls.Add(_detailLayout);

        // ============ Splits ============
        // Dock space is handed out in reverse order of addition, so the Fill tree
        // goes in first and the Top header then claims its band above it. This is
        // the same order the working log pane uses.
        _treeSplit.Panel1.Controls.Add(_modTree);
        _treeSplit.Panel1.Controls.Add(_columnHeader);
        _columnHeader.Paint += ColumnHeader_Paint;
        _modTree.Resize += (_, _) => _columnHeader.Invalidate();
        _treeSplit.Panel2.Controls.Add(_detailPanel);
        _mainSplit.Panel1.Controls.Add(_treeSplit);

        // Add log controls in the header
        _logHeader.Controls.Add(_logLabel);
        _logHeader.Controls.Add(_logLevelLabel);
        _logHeader.Controls.Add(_logLevelCombo);
        _logHeader.Controls.Add(_copyLogButton);
        _logHeader.Controls.Add(_clearLogButton);
        _logHeader.Controls.Add(_dumpDiagButton);
        _logHeader.Controls.Add(_openLogButton);
        _logPanel.Controls.Add(_logBox);
        _logPanel.Controls.Add(_logHeader);
        _mainSplit.Panel2.Controls.Add(_logPanel);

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
        _batchRestoreButton.Click += BatchRestoreButton_Click;
        _expandAllButton.Click += ExpandAllButton_Click;
        _collapseAllButton.Click += CollapseAllButton_Click;
        _fixModButton.Click += FixModButton_Click;
        _ignoreModButton.Click += IgnoreModButton_Click;
        _restoreModButton.Click += RestoreModButton_Click;
        _fixSelfButton.Click += FixSelfButton_Click;
        _fixOpponentButton.Click += FixOpponentButton_Click;
        _ignoreConflictButton.Click += IgnoreConflictButton_Click;
        _restoreButton.Click += RestoreButton_Click;
        _logLevelCombo.SelectedIndexChanged += LogLevelCombo_SelectedIndexChanged;
        _copyLogButton.Click += CopyLogButton_Click;
        _clearLogButton.Click += ClearLogButton_Click;
        _dumpDiagButton.Click += DumpDiagButton_Click;
        _openLogButton.Click += OpenLogButton_Click;

        // No global handlers - keep constructor minimal

        // Init detail state
        ClearDetailPanel();

        // Init language combo (LangItem renders as "简体中文 (zh-CN)")
        foreach (var lang in Enum.GetValues<UiLanguage>())
            _langCombo.Items.Add(new LangItem(lang));
        SelectLangItem(_currentLang);

        // Init sort combo; items are re-filled on every language switch
        _sortCombo.SelectedIndexChanged += SortCombo_SelectedIndexChanged;
        _viewByModRadio.CheckedChanged += ViewRadio_CheckedChanged;

        _logTimer.Tick += (_, _) => { FlushLog(); };
        _logTimer.Start();

        UpdateUILanguage();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.Cancel) return;

        _logTimer.Stop();

        // Let an in-flight ignore-list save finish, or the last change is lost
        try { _pendingSave.Wait(TimeSpan.FromSeconds(5)); } catch { }
        FlushLog();

        // Tearing down a large tree costs one delete message per node, which is what
        // makes closing crawl. Everything worth keeping is already on disk, so hide
        // the window and end the process rather than pay for a discarded teardown.
        Hide();
        Environment.Exit(0);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        LoadSettings();
        ApplySplitterLayout();
        ApplyDetailLabelWidth();

        // Initialize strikeout font for ignored rows
        _strikeoutFont = new Font(_modTree.Font, FontStyle.Strikeout);

        // Ensure column header is visible with proper background
        _columnHeader.BackColor = SystemColors.Control;
        // Match the log pane's header, which auto-sizes to its buttons and so already
        // follows the display scaling. A fixed height left this bar too short to read.
        _columnHeader.Height = Math.Max(_logHeader.Height, Font.Height + 10);
        MeasureColumns();

        // Initialize log level combo
        foreach (var level in Enum.GetValues<LogLevel>())
            _logLevelCombo.Items.Add(level);
        _logLevelCombo.SelectedItem = LogLevel.Info;

        // Wire up Log.UiSink to render lines in real-time as they're written
        // (AppendLog will queue them for batch rendering to avoid UI spam)
        Log.UiSink = (line) =>
        {
            lock (_logBuffer)
            {
                if (_logBuffer.Count >= LogBufferLimit) _logBuffer.RemoveAt(0);
                _logBuffer.Add(line);
            }
        };

        // Record initial diagnostics at Debug level (won't show unless Debug is enabled)
        DumpDiagnostics();
    }

    /// <summary>
    /// _mainSplit is vertical (left content | right log) so its distance is a width;
    /// _treeSplit is horizontal (tree over detail) so its distance is a height.
    /// </summary>
    private void ApplySplitterLayout()
    {
        try
        {
            _mainSplit.Panel1MinSize = 320;
            _mainSplit.Panel2MinSize = 160;
            _treeSplit.Panel1MinSize = 120;
            _treeSplit.Panel2MinSize = 90;

            var mainDistance = (int)(_mainSplit.Width * 0.7);
            if (mainDistance > _mainSplit.Panel1MinSize && _mainSplit.Width - mainDistance > _mainSplit.Panel2MinSize)
                _mainSplit.SplitterDistance = mainDistance;

            // Detail pane takes roughly the bottom quarter so the tree shows more rows
            var treeDistance = (int)(_treeSplit.Height * 0.75);
            if (treeDistance > _treeSplit.Panel1MinSize && _treeSplit.Height - treeDistance > _treeSplit.Panel2MinSize)
                _treeSplit.SplitterDistance = treeDistance;
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] ApplySplitterLayout: {ex.Message}");
        }
    }

    /// <summary>
    /// Cap the detail labels to the panel width so long mod names wrap instead of clipping.
    /// </summary>
    private void ApplyDetailLabelWidth()
    {
        var width = _detailPanel.ClientSize.Width - 24;
        if (width <= 0) return;
        _detailTitle.MaximumSize = new Size(width, 0);
        _detailStats.MaximumSize = new Size(width, 0);
    }

    /// <summary>
    /// Restore the previously selected mods folder from settings file.
    /// </summary>
    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(s_settingsPath)) return;
            var path = File.ReadAllText(s_settingsPath).Trim();
            if (Directory.Exists(path)) _modsPathTextBox.Text = path;
        }
        catch { /* a missing or unreadable setting is not an error */ }
    }

    /// <summary>
    /// Save the current mods folder path to settings file.
    /// </summary>
    private void SaveSettings()
    {
        try { File.WriteAllText(s_settingsPath, _modsPathTextBox.Text); }
        catch { }
    }

    // ==================== Button handlers ====================

    private void SelectButton_Click(object? sender, EventArgs e)
    {
        using var dlg = new FolderBrowserDialog();
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            _modsPathTextBox.Text = dlg.SelectedPath;
            SaveSettings();
        }
    }

    private async void ScanButton_Click(object? sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_modsPathTextBox.Text) || !Directory.Exists(_modsPathTextBox.Text))
        {
            MessageBox.Show(this, L.T(_currentLang, "InvalidFolder"));
            return;
        }

        // A pending ignore-list save must land before rescanning: the scan reads the
        // ignore set back from disk, and would otherwise revert unsaved changes.
        try { await _pendingSave; } catch { }

        SetBusy(true, L.T(_currentLang, "Scanning"));
        _modTree.Nodes.Clear();
        _checkedKeys.Clear();
        ClearDetailPanel();
        _logBox.Clear();
        // The log file is deliberately NOT truncated here. A repair triggers a rescan,
        // so wiping it would erase the very repair a user is trying to report. Log.cs
        // already rolls the file at 5 MB.
        Log.Info("Scan", "===== scan start =====");

        // These keep the previous graph reachable for the whole scan, so both
        // generations of data coexist and the peak roughly doubles. On a machine near
        // its commit limit that peak is what stalls the desktop, not this process.
        _currentResult = null;
        _conflictMap = null;
        _rowStats.Clear();
        _selectedRows.Clear();
        _anchorRow = null;

        try
        {
            var includeDisabled = _includeDisabledCheck.Checked;

            // The conflict map is O(N^2), so it is built off the UI thread together with the scan
            var result = await TimedAsync("Scan", () => Task.Run(() =>
                _scanEngine.Scan(_modsPathTextBox.Text, ScanLog, UpdateProgress, null, includeDisabled)));
            var map = await TimedAsync("BuildConflictMap", () => Task.Run(() => result.BuildConflictMap()));

            _currentResult = result;
            _conflictMap = map;
            _inventoryPath = Path.Combine(_modsPathTextBox.Text, "mod_inventory.json");
            RebuildDisabledMods();

            _progressLabel.Text = L.T(_currentLang, "BuildingTree");
            Timed("PopulateConflictTree", PopulateConflictTree);
            _progressBar.Style = ProgressBarStyle.Continuous;
            _progressBar.Value = _progressBar.Maximum;
            if (_disabledMods.Count > 0)
                _progressLabel.Text = string.Format(L.T(_currentLang, "ScanDoneWithDisabled"), result.Conflicts.Count, _disabledMods.Count);
            else
                _progressLabel.Text = string.Format(L.T(_currentLang, "ScanDoneStatus"), result.Conflicts.Count);
            AppendLog($"[DONE] 扫描完成，冲突数: {result.Conflicts.Count}");
            CompactMemory("post-scan");
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] 扫描失败: {ex.Message}");
            MessageBox.Show(this, ex.ToString(), L.T(_currentLang, "ScanFailed"));
            _progressLabel.Text = L.T(_currentLang, "ScanFailed");
        }
        finally
        {
            SetBusy(false);
            FlushLog();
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
                _rowStats.Clear();
                _selectedRows.Clear();
                _anchorRow = null;

                if (_viewByIdRadio.Checked)
                    PopulateByIdView();
                else
                    PopulateByModView();

                RecountChecked();
            }
            finally
            {
                _modTree.EndUpdate();
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] PopulateConflictTree: {ex.Message}");
            MessageBox.Show(this, ex.ToString(), "PopulateConflictTree");
        }
    }

    /// <summary>
    /// Mod-centric tree: each mod lists the conflicts it takes part in.
    /// Only creates top-level nodes and placeholders; child nodes are created on-demand in BeforeExpand.
    /// </summary>
    private void PopulateByModView()
    {
        if (_currentResult == null) return;

        var showIgnored = _showIgnoredCheck.Checked;
        var ignoredSet = _currentResult.Inventory.IgnoredConflicts;
        var map = _conflictMap ?? new Dictionary<string, List<ConflictDetail>>();
        var built = new List<TreeNode>(map.Count);

        foreach (var kvp in SortMods(map, ignoredSet, showIgnored))
        {
            var modName = kvp.Name;
            var conflicts = kvp.Details;
            var modIgnored = ignoredSet.Contains(IgnoredModKey(modName));

            // An ignored mod stays listed, marked by the orange bar. Hiding it would
            // remove the only way to select it, and with it the only way to restore it.
            if (conflicts.Count == 0) continue;

            var idCount = kvp.IdCount;
            var oppCount = kvp.OpponentCount;
            var modDisabled = _disabledMods.Contains(modName);

            var prefix = "";
            if (modIgnored) prefix += $"{L.T(_currentLang, "IgnoredTag")} ";
            if (modDisabled) prefix += $"{L.T(_currentLang, "DisabledTag")} ";

            // Break the count down per type, so a collapsed row still says what
            // kind of IDs are involved rather than just how many.
            var typeCounts = conflicts
                .GroupBy(d => d.Type)
                .OrderByDescending(g => g.Select(d => d.Id).Distinct().Count())
                .Select(g => $"{g.Key} {g.Select(d => d.Id).Distinct().Count()}");
            var breakdown = string.Join(", ", typeCounts);

            // Whether every visible conflict here is ignored, worked out once now:
            // the draw handler runs on every repaint and must stay cheap.
            var allIgnored = modIgnored;
            if (!allIgnored && ignoredSet.Count > 0)
            {
                int ign = 0, vis = 0;
                foreach (var d in conflicts)
                {
                    var isIgn = ignoredSet.Contains(IgnoredConflictKey(modName, d.Type.ToString(), d.Id));
                    if (isIgn && !showIgnored) continue;
                    vis++;
                    if (isIgn) ign++;
                }
                allIgnored = vis > 0 && vis == ign;
            }

            var modNode = new TreeNode(
                $"{modName}  {prefix}({breakdown} / {oppCount} {L.T(_currentLang, "OpponentCountSuffix")})");
            modNode.Tag = $"Mod|{modName}|{idCount}|{(allIgnored ? "1" : "0")}";
            if (modDisabled) modNode.ForeColor = Color.Gray;

            // Ignored rows are struck through; grey is reserved for disabled mods
            if (allIgnored && _strikeoutFont != null)
                modNode.NodeFont = _strikeoutFont;

            // Add a placeholder node so the expand arrow is visible
            modNode.Nodes.Add(new TreeNode("...") { Tag = TagPlaceholder });

            // Compute initial parent state from the checked keys
            int checkedCount = 0, totalCount = 0;
            var seen = new HashSet<(DbIdType, int)>();
            foreach (var detail in conflicts)
            {
                var ci = modIgnored || (ignoredSet.Count > 0
                    && ignoredSet.Contains(IgnoredConflictKey(modName, detail.Type.ToString(), detail.Id)));
                if (ci && !showIgnored) continue;

                if (seen.Add((detail.Type, detail.Id)))
                {
                    totalCount++;
                    if (!ci && _checkedKeys.Contains((modName, detail.Type, detail.Id)))
                        checkedCount++;
                }
            }

            if (totalCount == 0)
                modNode.StateImageIndex = StateUnchecked;
            else if (checkedCount == 0)
                modNode.StateImageIndex = StateUnchecked;
            else if (checkedCount == totalCount)
                modNode.StateImageIndex = StateChecked;
            else
                modNode.StateImageIndex = StateMixed;

            // Cache per-type conflict counts for high-performance drawing.
            // This must be done once per mod so ModTree_DrawNode doesn't have to walk conflict lists.
            var stats = new RowStats { Ignored = modIgnored };
            var baseGameIds = _currentResult.Inventory.BaseGameIds;
            var countedIds = new HashSet<(DbIdType, int)>();

            foreach (var detail in conflicts)
            {
                var isIgnored = modIgnored || ignoredSet.Contains(IgnoredConflictKey(modName, detail.Type.ToString(), detail.Id));
                if (isIgnored && !showIgnored) continue;

                // Count each unique (Type, Id) pair only once
                if (countedIds.Add((detail.Type, detail.Id)))
                {
                    int typeIndex = (int)detail.Type;
                    if (typeIndex >= 0 && typeIndex < stats.TypeCounts.Length)
                        stats.TypeCounts[typeIndex]++;

                    if (baseGameIds.TryGetValue(detail.Type, out var baseIds) && baseIds.Contains(detail.Id))
                        stats.HitsBaseGame = true;
                }
            }

            // Compute total from type counts
            for (int i = 0; i < stats.TypeCounts.Length; i++)
                stats.Total += stats.TypeCounts[i];

            _rowStats[modName] = stats;

            if (modNode.Nodes.Count > 0)
                built.Add(modNode);
        }

        AddTopLevelNodes(built);
    }

    /// <summary>
    /// Build child nodes for a Mod node when it is expanded.
    /// </summary>
    private void BuildModChildren(TreeNode modNode, List<ConflictDetail> conflicts)
    {
        try
        {
            var tags = ParseNodeTag(modNode);
            if (tags.Length < 2 || tags[0] != TagMod) return;
            var modName = tags[1];

            var showIgnored = _showIgnoredCheck.Checked;
            var ignoredSet = _currentResult?.Inventory.IgnoredConflicts ?? new();
            var kids = new List<TreeNode>(conflicts.Count);
            var ignoredTag = L.T(_currentLang, "IgnoredTag") + " ";

            foreach (var detail in conflicts)
            {
                var ci = ignoredSet.Contains(IgnoredModKey(modName))
                    || (ignoredSet.Count > 0
                        && ignoredSet.Contains(IgnoredConflictKey(modName, detail.Type.ToString(), detail.Id)));
                if (ci && !showIgnored) continue;

                var opp = detail.OpponentModName;
                var oppText = detail.Opponents.Count <= 3
                    ? string.Join(", ", detail.Opponents.Select(o => o.ModName))
                    : string.Join(", ", detail.Opponents.Take(3).Select(o => o.ModName))
                      + $" +{detail.Opponents.Count - 3}";

                // The type must be shown: the same number means different things
                // for a texture and an object set.
                var kid = new TreeNode(
                    $"{detail.Type} #{detail.Id}  ⇄  {oppText}");
                kid.Tag = $"Conflict|{modName}|{detail.Type}|{detail.Id}|{opp}|{detail.OpponentModPath}|{(ci ? "1" : "0")}";
                kid.StateImageIndex = IsKeyChecked(kid) ? StateChecked : StateUnchecked;

                // Ignored rows are struck through; grey is reserved for disabled mods
                if (ci && _strikeoutFont != null)
                    kid.NodeFont = _strikeoutFont;

                kids.Add(kid);
            }

            modNode.Nodes.Clear();
            if (kids.Count > 0)
            {
                modNode.Nodes.AddRange(kids.ToArray());
            }
            else
            {
                // Everything here is hidden by the ignore filter. Leave a row saying so:
                // clearing to nothing would drop the expander and strand the node closed.
                modNode.Nodes.Add(new TreeNode(L.T(_currentLang, "AllIgnoredHere"))
                {
                    Tag = TagPlaceholder,
                    ForeColor = SystemColors.GrayText
                });
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] BuildModChildren: {ex.Message}");
        }
    }

    /// <summary>
    /// Collect mods marked disabled in config.toml, keyed by the mod folder name.
    /// </summary>
    private void RebuildDisabledMods()
    {
        _disabledMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_currentResult == null) return;

        foreach (var entry in _currentResult.Inventory.Entries)
        {
            if (entry.IsEnabled) continue;
            var path = entry.RelativePath;
            var idx = path.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
            _disabledMods.Add(idx < 0 ? path : path[..idx]);
        }
    }

    /// <summary>
    /// Insert the top-level rows in one call; thousands of individual Add calls
    /// would be far slower.
    /// </summary>
    private void AddTopLevelNodes(List<TreeNode> built)
    {
        _modTree.Nodes.AddRange(built.ToArray());
    }

    /// <summary>
    /// ID-centric tree: each conflict lists every mod that claims the ID.
    /// A base-game party is shown but never selectable, since its files must not change.
    /// Only creates top-level nodes and placeholders; child nodes are created on-demand in BeforeExpand.
    /// </summary>
    private void PopulateByIdView()
    {
        if (_currentResult == null) return;

        var showIgnored = _showIgnoredCheck.Checked;
        var ignoredSet = _currentResult.Inventory.IgnoredConflicts;
        var built = new List<TreeNode>(_currentResult.Conflicts.Count);

        foreach (var conflict in SortConflicts(_currentResult.Conflicts))
        {
            var idNode = new TreeNode(
                $"{conflict.Type} #{conflict.Id}  ({conflict.Parties.Count} {L.T(_currentLang, "ModCountSuffix")})");
            idNode.Tag = $"{TagConflictGroup}|{conflict.Type}|{conflict.Id}";

            // Add a placeholder node so the expand arrow is visible
            idNode.Nodes.Add(new TreeNode("...") { Tag = TagPlaceholder });

            // Compute initial parent state from the checked keys
            int checkedCount = 0, selectableCount = 0;
            foreach (var party in conflict.Parties)
            {
                var isBase = string.Equals(party.ModName, ScanEngine.BaseGameName, StringComparison.Ordinal);
                var ignored = ignoredSet.Contains(IgnoredModKey(party.ModName))
                    || ignoredSet.Contains(IgnoredConflictKey(party.ModName, conflict.Type.ToString(), conflict.Id));
                if (ignored && !showIgnored) continue;

                if (!isBase)
                {
                    selectableCount++;
                    if (!ignored && _checkedKeys.Contains((party.ModName, conflict.Type, conflict.Id)))
                        checkedCount++;
                }
            }

            if (selectableCount == 0)
                idNode.StateImageIndex = StateUnchecked;
            else if (checkedCount == 0)
                idNode.StateImageIndex = StateUnchecked;
            else if (checkedCount == selectableCount)
                idNode.StateImageIndex = StateChecked;
            else
                idNode.StateImageIndex = StateMixed;

            if (idNode.Nodes.Count > 0)
                built.Add(idNode);
        }

        AddTopLevelNodes(built);
    }

    /// <summary>
    /// Build child nodes for an ID node when it is expanded.
    /// </summary>
    private void BuildIdChildren(TreeNode idNode, ConflictItem conflict)
    {
        try
        {
            var showIgnored = _showIgnoredCheck.Checked;
            var ignoredSet = _currentResult?.Inventory.IgnoredConflicts ?? new();
            var kids = new List<TreeNode>(conflict.Parties.Count);

            foreach (var party in conflict.Parties)
            {
                var isBase = string.Equals(party.ModName, ScanEngine.BaseGameName, StringComparison.Ordinal);
                var ignored = ignoredSet.Contains(IgnoredModKey(party.ModName))
                    || ignoredSet.Contains(IgnoredConflictKey(party.ModName, conflict.Type.ToString(), conflict.Id));
                if (ignored && !showIgnored) continue;

                var label = isBase
                    ? $"{L.T(_currentLang, "BaseGameParty")}  ({L.T(_currentLang, "BaseGameNotRepairable")})"
                    : $"{(ignored ? L.T(_currentLang, "IgnoredTag") + " " : "")}{party.ModName}";

                // The opponent field must name a real other party: "repair opponent"
                // resolves its target from it, and hardcoding the base game here
                // pointed every row at vanilla data.
                var opponent = conflict.Parties.FirstOrDefault(p =>
                    !string.Equals(p.ModName, party.ModName, StringComparison.OrdinalIgnoreCase));

                var kid = new TreeNode(label);
                kid.Tag = $"{TagConflict}|{party.ModName}|{conflict.Type}|{conflict.Id}|{opponent?.ModName ?? ""}|{opponent?.RelativePath ?? ""}|{(ignored ? "1" : "0")}";
                if (isBase) kid.ForeColor = Color.Gray;

                // Ignored rows are struck through; grey is reserved for disabled mods
                if (ignored && !isBase && _strikeoutFont != null)
                    kid.NodeFont = _strikeoutFont;

                kid.StateImageIndex = IsKeyChecked(kid) ? StateChecked : StateUnchecked;
                kids.Add(kid);
            }

            idNode.Nodes.Clear();
            if (kids.Count > 0) idNode.Nodes.AddRange(kids.ToArray());
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] BuildIdChildren: {ex.Message}");
        }
    }

    /// <summary>Order conflicts for the ID view: most contested first, then by type and ID.</summary>
    private List<ConflictItem> SortConflicts(List<ConflictItem> conflicts)
    {
        var list = new List<ConflictItem>(conflicts);
        var mode = (SortMode)Math.Max(0, _sortCombo.SelectedIndex);

        if (mode == SortMode.Name)
        {
            list.Sort((a, b) =>
            {
                int cmp = a.Type.CompareTo(b.Type);
                return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
            });
        }
        else
        {
            list.Sort((a, b) =>
            {
                int cmp = b.Parties.Count.CompareTo(a.Parties.Count);
                if (cmp != 0) return cmp;
                cmp = a.Type.CompareTo(b.Type);
                return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
            });
        }

        return list;
    }

    /// <summary>
    /// Order mods by the selected sort mode. Counts use the same visibility rules as the tree.
    /// </summary>
    /// <summary>A mod plus its pre-computed counts, so sorting never recomputes them.</summary>
    private readonly record struct ModStats(
        string Name, List<ConflictDetail> Details, int IdCount, int OpponentCount);

    /// <summary>
    /// Order mods by the selected sort mode. The counts are worked out once per mod
    /// up front: computing them inside the comparer would repeat the work for every
    /// one of the O(n log n) comparisons.
    /// </summary>
    private List<ModStats> SortMods(
        Dictionary<string, List<ConflictDetail>> map, HashSet<string> ignoredSet, bool showIgnored)
    {
        var list = new List<ModStats>(map.Count);
        foreach (var kvp in map)
        {
            var visible = VisibleDetails(kvp.Key, kvp.Value, ignoredSet, showIgnored);
            list.Add(new ModStats(kvp.Key, kvp.Value,
                CountDistinctIds(visible), CountDistinctOpponents(visible)));
        }

        var mode = (SortMode)Math.Max(0, _sortCombo.SelectedIndex);
        switch (mode)
        {
            // Each count sort falls back to the other count before the name, so mods
            // tied on the primary figure are still ordered most-contested first
            case SortMode.ConflictIdCount:
                list.Sort((a, b) =>
                {
                    int cmp = b.IdCount.CompareTo(a.IdCount);
                    if (cmp != 0) return cmp;
                    cmp = b.OpponentCount.CompareTo(a.OpponentCount);
                    return cmp != 0 ? cmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                });
                break;
            case SortMode.OpponentModCount:
                list.Sort((a, b) =>
                {
                    int cmp = b.OpponentCount.CompareTo(a.OpponentCount);
                    if (cmp != 0) return cmp;
                    cmp = b.IdCount.CompareTo(a.IdCount);
                    return cmp != 0 ? cmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                });
                break;
            default:
                list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
                break;
        }

        // Ignored mods sink to the bottom: still reachable for restoring, but out
        // of the way of the conflicts that still need attention.
        var ignoredRank = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in list)
            ignoredRank[m.Name] = ignoredSet.Contains(IgnoredModKey(m.Name));

        var ordered = new List<ModStats>(list.Count);
        foreach (var m in list) if (!ignoredRank[m.Name]) ordered.Add(m);
        foreach (var m in list) if (ignoredRank[m.Name]) ordered.Add(m);
        return ordered;
    }

    private static List<ConflictDetail> VisibleDetails(string modName, List<ConflictDetail> details,
        HashSet<string> ignoredSet, bool showIgnored)
    {
        if (showIgnored) return details;
        // Nothing is ignored, so every detail is visible and no keys need building
        if (ignoredSet.Count == 0) return details;
        if (ignoredSet.Contains(IgnoredModKey(modName))) return new List<ConflictDetail>();

        var visible = new List<ConflictDetail>(details.Count);
        foreach (var d in details)
            if (!ignoredSet.Contains(IgnoredConflictKey(modName, d.Type.ToString(), d.Id)))
                visible.Add(d);
        return visible;
    }

    private static int CountDistinctIds(List<ConflictDetail> details)
    {
        var seen = new HashSet<(DbIdType, int)>();
        foreach (var d in details) seen.Add((d.Type, d.Id));
        return seen.Count;
    }

    private static int CountDistinctOpponents(List<ConflictDetail> details)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in details)
            foreach (var o in d.Opponents)
                seen.Add(o.ModName);
        return seen.Count;
    }

    private void SortCombo_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_suppressSortEvent) return;
        Timed("PopulateConflictTree", PopulateConflictTree);
    }

    // Only the mod radio is wired: the pair raises two events per switch, so one is enough
    private void ViewRadio_CheckedChanged(object? sender, EventArgs e)
    {
        if (_currentResult != null) Timed("PopulateConflictTree", PopulateConflictTree);
    }

    /// <summary>
    /// Build the 3-state checkbox images: unchecked / checked / mixed.
    /// </summary>
    private void BuildStateImages()
    {
        var size = (int)Math.Round(16 * DeviceDpi / 96.0);
        var list = new ImageList { ImageSize = new Size(size, size), ColorDepth = ColorDepth.Depth32Bit };
        var states = new[]
        {
            CheckBoxState.UncheckedNormal,
            CheckBoxState.CheckedNormal,
            CheckBoxState.MixedNormal
        };
        foreach (var state in states)
        {
            var bmp = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bmp))
                CheckBoxRenderer.DrawCheckBox(g, new Point(0, 0), state);
            list.Images.Add(bmp);
        }
        _modTree.StateImageList = list;
    }

    /// <summary>
    /// Check if a node should be marked as ignored: either the whole mod is ignored,
    /// or all conflicts visible in that node are individually ignored.
    /// Placeholder nodes are never ignored.
    /// </summary>
    /// <summary>
    /// Whether a row should carry the ignored marker. Both node kinds cache the
    /// answer in their tag, so this stays cheap enough for the paint path.
    /// </summary>
    private static bool IsNodeIgnored(TreeNode node)
    {
        var tags = ParseNodeTag(node);
        if (tags.Length == 0 || tags[0] == TagPlaceholder) return false;

        if (tags[0] == TagMod) return tags.Length > 3 && tags[3] == "1";
        if (tags[0] == TagConflict) return tags.Length > 6 && tags[6] == "1";
        return false;
    }

    /// <summary>
    /// Custom drawing for all rows: background, checkbox, expand arrow, text, and columns.
    /// Must not walk conflict lists (performance critical).
    /// </summary>
    /// <summary>
    /// Column captions for the tree below. Uses the same geometry as ModTree_DrawNode
    /// so the headings stay above their columns as the window is resized.
    /// </summary>
    /// <summary>
    /// Widens the columns to whatever the headings and counts actually need at the
    /// current font, instead of trusting a pixel constant that ignores display scaling.
    /// </summary>
    private void MeasureColumns()
    {
        try
        {
            using var headerFont = new Font(Font.FontFamily, Font.Size - 0.5f, FontStyle.Bold);
            int widest = 0;
            foreach (var t in ColumnTypes)
                widest = Math.Max(widest, TextRenderer.MeasureText(t.ToString(), headerFont).Width);

            // Room for the heading, a five-digit count, and breathing space either side
            int digits = TextRenderer.MeasureText("88888", Font).Width;
            ColWidth = Math.Max(widest, digits) + 20;

            var totalText = L.T(_currentLang, "ColTotal");
            TotalColWidth = Math.Max(
                TextRenderer.MeasureText(totalText, headerFont).Width,
                TextRenderer.MeasureText("888888", Font).Width) + 20;
        }
        catch { /* keep the defaults if measuring fails */ }
    }

    private void ColumnHeader_Paint(object? sender, PaintEventArgs e)
    {
        try
        {
            e.Graphics.Clear(SystemColors.Control);

            int colsWidth = ColumnTypes.Length * ColWidth + TotalColWidth;
            int colX = Math.Max(120, _modTree.Width - colsWidth - 8);
            int textH = Font.Height;
            int y = Math.Max(0, (_columnHeader.Height - textH) / 2);

            using var headerFont = new Font(Font.FontFamily, Font.Size - 0.5f, FontStyle.Bold);
            TextRenderer.DrawText(e.Graphics, L.T(_currentLang, "ColModName"), headerFont,
                new Rectangle(4, y, colX - 8, textH), SystemColors.ControlText,
                TextFormatFlags.Left | TextFormatFlags.EndEllipsis);

            for (int i = 0; i < ColumnTypes.Length; i++)
            {
                int colLeft = colX + (ColumnTypes.Length - 1 - i) * ColWidth;
                if (colLeft < 0 || colLeft > _columnHeader.Width) continue;

                TextRenderer.DrawText(e.Graphics, ColumnTypes[i].ToString(), headerFont,
                    new Rectangle(colLeft, y, ColWidth - 2, textH), SystemColors.ControlText,
                    TextFormatFlags.Right | TextFormatFlags.EndEllipsis);
            }

            int totalLeft = colX + ColumnTypes.Length * ColWidth;
            if (totalLeft < _columnHeader.Width)
            {
                TextRenderer.DrawText(e.Graphics, L.T(_currentLang, "ColTotal"), headerFont,
                    new Rectangle(totalLeft, y, TotalColWidth - 2, textH), SystemColors.ControlText,
                    TextFormatFlags.Right | TextFormatFlags.EndEllipsis);
            }

            using var pen = new Pen(SystemColors.ControlDark);
            e.Graphics.DrawLine(pen, 0, _columnHeader.Height - 1, _columnHeader.Width, _columnHeader.Height - 1);
        }
        catch { /* drawing must never throw */ }
    }

    private void ModTree_DrawNode(object? sender, DrawTreeNodeEventArgs e)
    {
        try
        {
            if (e.Node == null) return;

            // Multi-select rows need custom background since DrawDefault is drawn after our code
            if (_selectedRows.Contains(e.Node) && e.Node != _modTree.SelectedNode)
            {
                e.DrawDefault = false;
                using var bg = new SolidBrush(SystemColors.Highlight);
                e.Graphics.FillRectangle(bg, e.Bounds);
                TextRenderer.DrawText(e.Graphics, e.Node.Text, _modTree.Font, e.Bounds,
                    SystemColors.HighlightText, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            }
            else
            {
                // The system draws the row itself; only the column strip on the right
                // is ours. Hand-drawing the triangle and checkbox made them overlap.
                e.DrawDefault = true;
            }

            if (e.Node == null) return;
            var tags = ParseNodeTag(e.Node);
            if (tags.Length == 0 || tags[0] != TagMod) return;   // columns only on mod rows

            DrawModColumns(e, tags[1]);
        }
        catch { /* drawing must never throw */ }
    }

    /// <summary>
    /// Draw the column strip on the right side of a Mod row. The system already drew
    /// the row, so we only add the colored number columns at the right.
    /// OwnerDrawText mode: e.Bounds covers only text area, but e.Graphics clips are not
    /// limited to it, so we can draw in the full row area using e.Node.Bounds.
    /// </summary>
    private void DrawModColumns(DrawTreeNodeEventArgs e, string modName)
    {
        try
        {
            if (e.Node?.Bounds == null) return;

            int colsWidth = ColumnTypes.Length * ColWidth + TotalColWidth;
            int colX = Math.Max(120, _modTree.Width - colsWidth - 8);

            // Get cached stats, or use empty defaults if not found
            var stats = _rowStats.TryGetValue(modName, out var cached)
                ? cached
                : new RowStats { Ignored = IsNodeIgnored(e.Node) };

            // Draw type columns
            for (int i = 0; i < ColumnTypes.Length; i++)
            {
                int colNum = stats.TypeCounts[i];
                int colLeft = colX + (ColumnTypes.Length - 1 - i) * ColWidth;

                // Skip if column is outside visible area
                if (colLeft < 0 || colLeft > _modTree.Width) continue;

                // Draw background for this column
                if (colNum > 0)
                {
                    var colColor = TypeColorOf(ColumnTypes[i]);
                    using var colBrush = new SolidBrush(colColor);
                    e.Graphics.FillRectangle(colBrush, colLeft, e.Node.Bounds.Top, ColWidth - 2, e.Node.Bounds.Height);
                }

                // Draw the number or dash
                string numText = colNum > 0 ? colNum.ToString() : "-";
                var numColor = colNum > 0 ? SystemColors.WindowText : Color.Gray;
                using var numBrush = new SolidBrush(numColor);
                e.Graphics.DrawString(numText, _modTree.Font, numBrush, colLeft + 4, e.Node.Bounds.Top + 2);
            }

            // Draw total column
            int totalLeft = colX + ColumnTypes.Length * ColWidth;
            if (totalLeft >= 0 && totalLeft <= _modTree.Width)
            {
                if (stats.Total > 0)
                {
                    var totalColor = SeverityColorOf(stats.HitsBaseGame, stats.Total);
                    if (totalColor != Color.Transparent)
                    {
                        using var totalBrush = new SolidBrush(totalColor);
                        e.Graphics.FillRectangle(totalBrush, totalLeft, e.Node.Bounds.Top, TotalColWidth - 2, e.Node.Bounds.Height);
                    }
                }

                using var brush = new SolidBrush(SystemColors.WindowText);
                e.Graphics.DrawString(stats.Total.ToString(), _modTree.Font, brush, totalLeft + 8, e.Node.Bounds.Top + 2);
            }
        }
        catch { /* drawing must never throw */ }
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
                case TagConflictGroup: ShowConflictGroupDetail(e.Node, tags); break;
                default: ClearDetailPanel(); break;
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] AfterSelect: {ex.Message}");
            ClearDetailPanel();
        }
    }

    private void ModTree_MouseDown(object? sender, MouseEventArgs e)
    {
        try
        {
            // Get the node at the click position
            var node = _modTree.GetNodeAt(e.Location);

            // GetNodeAt matches on the row's Y alone, so a click to the right of the
            // label still resolves to that row. Treat anything past the label as empty
            // space -- but measure the label with the node's own font: Bounds is computed
            // with the tree's font and under-reports rows that carry a NodeFont.
            if (node != null)
            {
                var rowFont = node.NodeFont ?? _modTree.Font;
                var labelRight = node.Bounds.Left +
                    TextRenderer.MeasureText(node.Text, rowFont).Width;
                if (e.X > Math.Max(node.Bounds.Right, labelRight))
                    node = null;
            }

            if (node == null)
            {
                // Clicked on empty space: clear the selection entirely
                _selectedRows.Clear();
                _anchorRow = null;
                _modTree.SelectedNode = null;
                _modTree.Invalidate();
                return;
            }

            // Check if click is on the state image (checkbox)
            var iconWidth = _modTree.StateImageList?.ImageSize.Width ?? 16;
            var strip = new Rectangle(node.Bounds.Left - iconWidth, node.Bounds.Top, iconWidth, node.Bounds.Height);
            var hitTest = _modTree.HitTest(e.X, e.Y);
            var onStateImage = hitTest.Location == TreeViewHitTestLocations.StateImage
                || strip.Contains(e.X, e.Y);

            if (onStateImage)
            {
                // Checkbox area: toggle the node's checked state
                ToggleNode(node);
            }
            else
            {
                // Node area (text or columns): handle multi-select
                _modTree.SelectedNode = node;   // Trigger AfterSelect
                var mods = Control.ModifierKeys;
                if ((mods & Keys.Control) != 0)
                {
                    // Ctrl+click: toggle this row in selection
                    if (_selectedRows.Contains(node))
                        _selectedRows.Remove(node);
                    else
                        _selectedRows.Add(node);
                    _anchorRow = node;
                }
                else if ((mods & Keys.Shift) != 0 && _anchorRow != null)
                {
                    // Shift+click: select from anchor to current (all visible rows between)
                    _selectedRows.Clear();

                    // Walk visible nodes to find the range
                    var allNodes = new List<TreeNode>();
                    CollectVisibleNodes(_modTree.Nodes, allNodes);

                    int startIdx = -1, endIdx = -1;
                    for (int i = 0; i < allNodes.Count; i++)
                    {
                        if (allNodes[i] == _anchorRow) startIdx = i;
                        if (allNodes[i] == node) endIdx = i;
                    }

                    if (startIdx >= 0 && endIdx >= 0)
                    {
                        int min = Math.Min(startIdx, endIdx);
                        int max = Math.Max(startIdx, endIdx);
                        for (int i = min; i <= max; i++)
                            _selectedRows.Add(allNodes[i]);
                    }
                }
                else
                {
                    // No modifier: select only this row
                    _selectedRows.Clear();
                    _selectedRows.Add(node);
                    _anchorRow = node;
                }

                _modTree.Invalidate();
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] MouseDown: {ex.Message}");
        }
    }

    /// <summary>Collect all currently visible nodes in tree order for range selection.</summary>
    private static void CollectVisibleNodes(TreeNodeCollection nodes, List<TreeNode> result)
    {
        foreach (TreeNode node in nodes)
        {
            result.Add(node);
            if (node.IsExpanded)
                CollectVisibleNodes(node.Nodes, result);
        }
    }

    private void ModTree_KeyDown(object? sender, KeyEventArgs e)
    {
        try
        {
            if (e.KeyCode != Keys.Space) return;

            // If multiple rows are selected, toggle all of them together
            if (_selectedRows.Count > 1)
            {
                // Determine target state from the first selected row
                var firstNode = _selectedRows[0];
                var firstTags = ParseNodeTag(firstNode);
                bool targetState = true;   // Default to checked

                // Determine what the target state should be (toggle first row's state)
                if (firstTags.Length > 0)
                {
                    if (firstTags[0] == TagMod)
                    {
                        // For mod rows, check if all visible conflicts are already checked
                        var modName = firstTags[1];
                        if (_conflictMap != null && _conflictMap.TryGetValue(modName, out var conflicts))
                        {
                            var showIgnored = _showIgnoredCheck.Checked;
                            var ignoredSet = _currentResult?.Inventory.IgnoredConflicts ?? new();
                            var seen = new HashSet<(DbIdType, int)>();
                            int checkedCount = 0, totalCount = 0;
                            foreach (var detail in conflicts)
                            {
                                var ci = ignoredSet.Contains(IgnoredModKey(modName))
                                    || ignoredSet.Contains(IgnoredConflictKey(modName, detail.Type.ToString(), detail.Id));
                                if (ci && !showIgnored) continue;
                                if (seen.Add((detail.Type, detail.Id)))
                                {
                                    totalCount++;
                                    if (_checkedKeys.Contains((modName, detail.Type, detail.Id)))
                                        checkedCount++;
                                }
                            }
                            targetState = !(checkedCount == totalCount && totalCount > 0);
                        }
                    }
                    else if (firstTags[0] == TagConflict)
                    {
                        targetState = !IsKeyChecked(firstNode);
                    }
                }

                // Toggle all selected rows to the target state
                foreach (var node in _selectedRows)
                {
                    var tags = ParseNodeTag(node);
                    if (tags.Length == 0) continue;

                    if (tags[0] == TagMod)
                    {
                        // For mod rows, set all visible conflicts to targetState
                        var modName = tags[1];
                        if (_conflictMap == null || tags.Length < 2) continue;
                        if (!_conflictMap.TryGetValue(modName, out var conflicts)) continue;

                        var showIgnored = _showIgnoredCheck.Checked;
                        var ignoredSet = _currentResult?.Inventory.IgnoredConflicts ?? new();
                        var seen = new HashSet<(DbIdType, int)>();

                        foreach (var detail in conflicts)
                        {
                            var ci = ignoredSet.Contains(IgnoredModKey(modName))
                                || ignoredSet.Contains(IgnoredConflictKey(modName, detail.Type.ToString(), detail.Id));
                            if (ci && !showIgnored) continue;

                            if (seen.Add((detail.Type, detail.Id)))
                            {
                                var key = (modName, detail.Type, detail.Id);
                                if (targetState)
                                    _checkedKeys.Add(key);
                                else
                                    _checkedKeys.Remove(key);
                            }
                        }

                        // Update all created child nodes to reflect new state
                        foreach (TreeNode child in node.Nodes)
                        {
                            var ctags = ParseNodeTag(child);
                            if (ctags.FirstOrDefault() == TagPlaceholder) continue;
                            if (ctags.Length >= 4 && ctags[0] == TagConflict)
                            {
                                child.StateImageIndex = IsKeyChecked(child) ? StateChecked : StateUnchecked;
                            }
                        }

                        RefreshParentState(node);
                    }
                    else if (tags[0] == TagConflict && tags.Length >= 4 && node.Parent != null)
                    {
                        if (IsBaseGameNode(node)) continue;

                        var key = ConflictKeyOf(node);
                        if (key == null) continue;

                        // Set to target state
                        if (targetState)
                            _checkedKeys.Add(key.Value);
                        else
                            _checkedKeys.Remove(key.Value);

                        node.StateImageIndex = IsKeyChecked(node) ? StateChecked : StateUnchecked;

                        // Keep sibling nodes with same (type, id) in sync
                        var type = tags[2];
                        var id = tags[3];
                        foreach (TreeNode sibling in node.Parent.Nodes)
                        {
                            if (ReferenceEquals(sibling, node) || IsBaseGameNode(sibling)) continue;
                            var ct = ParseNodeTag(sibling);
                            if (ct.Length >= 4 && ct[0] == TagConflict && ct[2] == type && ct[3] == id)
                            {
                                var sibKey = ConflictKeyOf(sibling);
                                if (sibKey != null)
                                {
                                    if (targetState)
                                        _checkedKeys.Add(sibKey.Value);
                                    else
                                        _checkedKeys.Remove(sibKey.Value);
                                    sibling.StateImageIndex = IsKeyChecked(sibling) ? StateChecked : StateUnchecked;
                                }
                            }
                        }

                        RefreshParentState(node.Parent);
                    }
                }

                _modTree.Invalidate();
                RecountChecked();
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
            else if (_modTree.SelectedNode is not null)
            {
                // Single select: toggle as before
                ToggleNode(_modTree.SelectedNode);
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] KeyDown: {ex.Message}");
        }
    }

    private void ModTree_BeforeExpand(object? sender, TreeViewCancelEventArgs e)
    {
        try
        {
            var node = e.Node;
            if (node == null || node.Nodes.Count != 1) return;
            if (ParseNodeTag(node.Nodes[0]).FirstOrDefault() != TagPlaceholder) return;

            _modTree.BeginUpdate();
            try
            {
                var tags = ParseNodeTag(node);
                if (tags.Length < 2) return;

                // Determine node type and build children accordingly
                if (tags[0] == TagMod)
                {
                    var modName = tags[1];
                    if (_conflictMap != null && _conflictMap.TryGetValue(modName, out var conflicts))
                        BuildModChildren(node, conflicts);
                }
                else if (tags[0] == TagConflictGroup && tags.Length >= 3)
                {
                    if (!Enum.TryParse<DbIdType>(tags[1], out var type) || !int.TryParse(tags[2], out var id))
                        return;
                    var conflict = _currentResult?.Conflicts.FirstOrDefault(c => c.Type == type && c.Id == id);
                    if (conflict != null)
                        BuildIdChildren(node, conflict);
                }
            }
            finally { _modTree.EndUpdate(); }
        }
        catch (Exception ex) { AppendLog($"[ERROR] BeforeExpand: {ex.Message}"); }
    }

    private void ToggleNode(TreeNode node)
    {
        var tags = ParseNodeTag(node);
        if (tags.Length < 2) return;

        _modTree.BeginUpdate();
        try
        {
            if (tags[0] == TagMod)
            {
                // Parent: select all visible non-ignored conflicts when not fully selected, otherwise clear all.
                // Toggle keys for this mod in the _checkedKeys set.
                if (_conflictMap == null || tags.Length < 2) return;
                var modName = tags[1];
                if (!_conflictMap.TryGetValue(modName, out var conflicts)) return;

                var showIgnored = _showIgnoredCheck.Checked;
                var ignoredSet = _currentResult?.Inventory.IgnoredConflicts ?? new();

                // Determine current state from _checkedKeys, only counting visible conflicts
                var seen = new HashSet<(DbIdType, int)>();
                int checkedCount = 0, totalCount = 0;
                foreach (var detail in conflicts)
                {
                    var ci = ignoredSet.Contains(IgnoredModKey(modName))
                        || ignoredSet.Contains(IgnoredConflictKey(modName, detail.Type.ToString(), detail.Id));
                    if (ci && !showIgnored) continue;

                    if (seen.Add((detail.Type, detail.Id)))
                    {
                        totalCount++;
                        if (_checkedKeys.Contains((modName, detail.Type, detail.Id)))
                            checkedCount++;
                    }
                }

                // Toggle: if everything is checked, uncheck all; otherwise check all
                bool shouldCheck = !(checkedCount == totalCount);
                seen.Clear();
                foreach (var detail in conflicts)
                {
                    var ci = ignoredSet.Contains(IgnoredModKey(modName))
                        || ignoredSet.Contains(IgnoredConflictKey(modName, detail.Type.ToString(), detail.Id));
                    if (ci && !showIgnored) continue;

                    if (seen.Add((detail.Type, detail.Id)))
                    {
                        var key = (modName, detail.Type, detail.Id);
                        if (shouldCheck)
                            _checkedKeys.Add(key);
                        else
                            _checkedKeys.Remove(key);
                    }
                }

                // Update all created child nodes to reflect new state
                foreach (TreeNode child in node.Nodes)
                {
                    var ctags = ParseNodeTag(child);
                    if (ctags.FirstOrDefault() == TagPlaceholder) continue;
                    if (ctags.Length >= 4 && ctags[0] == TagConflict)
                    {
                        child.StateImageIndex = IsKeyChecked(child) ? StateChecked : StateUnchecked;
                    }
                }

                // Update parent node state
                RefreshParentState(node);
            }
            else if (tags[0] == TagConflictGroup)
            {
                SelectConflictGroup(node);
            }
            else if (tags[0] == TagConflict && tags.Length >= 4 && node.Parent != null)
            {
                if (IsBaseGameNode(node)) return;

                var key = ConflictKeyOf(node);
                if (key == null) return;

                // Toggle this key
                if (_checkedKeys.Contains(key.Value))
                    _checkedKeys.Remove(key.Value);
                else
                    _checkedKeys.Add(key.Value);

                node.StateImageIndex = IsKeyChecked(node) ? StateChecked : StateUnchecked;

                // Keep sibling nodes with same (type, id) in sync within the same parent
                var type = tags[2];
                var id = tags[3];
                foreach (TreeNode sibling in node.Parent.Nodes)
                {
                    if (ReferenceEquals(sibling, node) || IsBaseGameNode(sibling)) continue;
                    var ct = ParseNodeTag(sibling);
                    if (ct.Length >= 4 && ct[0] == TagConflict && ct[2] == type && ct[3] == id)
                    {
                        var sibKey = ConflictKeyOf(sibling);
                        if (sibKey != null)
                        {
                            if (_checkedKeys.Contains(key.Value))
                                _checkedKeys.Add(sibKey.Value);
                            else
                                _checkedKeys.Remove(sibKey.Value);
                            sibling.StateImageIndex = IsKeyChecked(sibling) ? StateChecked : StateUnchecked;
                        }
                    }
                }

                RefreshParentState(node.Parent);
            }
        }
        finally
        {
            _modTree.EndUpdate();
        }

        RecountChecked();
    }

    /// <summary>
    /// Selecting a whole conflict. When the base game owns the ID every mod has to move,
    /// so all of them are selected; otherwise the first mod keeps the ID and the rest are
    /// selected, which resolves the clash with the fewest edits.
    /// </summary>
    private void SelectConflictGroup(TreeNode groupNode)
    {
        var selectable = new List<TreeNode>();
        var hasBaseGame = false;

        foreach (TreeNode child in groupNode.Nodes)
        {
            var ctags = ParseNodeTag(child);
            if (ctags.FirstOrDefault() == TagPlaceholder) continue;
            if (IsBaseGameNode(child)) { hasBaseGame = true; continue; }
            selectable.Add(child);
        }
        if (selectable.Count == 0) return;

        // Clear when everything selectable is already selected
        var allSelected = selectable.TrueForAll(IsKeyChecked);
        var keepFirst = !hasBaseGame && selectable.Count > 1;

        for (int i = 0; i < selectable.Count; i++)
        {
            var key = ConflictKeyOf(selectable[i]);
            if (key == null) continue;
            var selected = !allSelected && !(keepFirst && i == 0);
            if (selected)
                _checkedKeys.Add(key.Value);
            else
                _checkedKeys.Remove(key.Value);
            selectable[i].StateImageIndex = selected ? StateChecked : StateUnchecked;
        }

        RefreshParentState(groupNode);
    }

    /// <summary>The base game is a conflict party but its files are never repair targets.</summary>
    private static bool IsBaseGameNode(TreeNode node)
    {
        var tags = ParseNodeTag(node);
        return tags.Length >= 2 && tags[0] == TagConflict
            && string.Equals(tags[1], ScanEngine.BaseGameName, StringComparison.Ordinal);
    }

    /// <summary>
    /// Re-derive a parent node's state from its children or from the checked keys if children
    /// are not yet created (only a placeholder exists).
    /// </summary>
    private void RefreshParentState(TreeNode parent)
    {
        if (parent.Nodes.Count == 0) return;

        var tags = ParseNodeTag(parent);
        if (tags.Length < 2) return;

        int checkedCount = 0, selectableCount = 0;

        // If children are not created (only placeholder), compute from _checkedKeys
        if (parent.Nodes.Count == 1 && ParseNodeTag(parent.Nodes[0]).FirstOrDefault() == TagPlaceholder)
        {
            if (tags[0] == TagMod)
            {
                var modName = tags[1];
                if (_conflictMap != null && _conflictMap.TryGetValue(modName, out var conflicts))
                {
                    var seen = new HashSet<(DbIdType, int)>();
                    var showIgnored = _showIgnoredCheck.Checked;
                    var ignoredSet = _currentResult?.Inventory.IgnoredConflicts ?? new();
                    foreach (var detail in conflicts)
                    {
                        var ci = ignoredSet.Contains(IgnoredModKey(modName))
                            || ignoredSet.Contains(IgnoredConflictKey(modName, detail.Type.ToString(), detail.Id));
                        if (ci && !showIgnored) continue;
                        if (seen.Add((detail.Type, detail.Id)))
                        {
                            selectableCount++;
                            if (!ci && _checkedKeys.Contains((modName, detail.Type, detail.Id)))
                                checkedCount++;
                        }
                    }
                }
            }
            else if (tags[0] == TagConflictGroup && tags.Length >= 3)
            {
                if (Enum.TryParse<DbIdType>(tags[1], out var type) && int.TryParse(tags[2], out var id))
                {
                    var conflict = _currentResult?.Conflicts.FirstOrDefault(c => c.Type == type && c.Id == id);
                    if (conflict != null)
                    {
                        var showIgnored = _showIgnoredCheck.Checked;
                        var ignoredSet = _currentResult?.Inventory.IgnoredConflicts ?? new();
                        foreach (var party in conflict.Parties)
                        {
                            var isBase = string.Equals(party.ModName, ScanEngine.BaseGameName, StringComparison.Ordinal);
                            var ignored = ignoredSet.Contains(IgnoredModKey(party.ModName))
                                || ignoredSet.Contains(IgnoredConflictKey(party.ModName, conflict.Type.ToString(), conflict.Id));
                            if (ignored && !showIgnored) continue;
                            if (!isBase)
                            {
                                selectableCount++;
                                if (!ignored && _checkedKeys.Contains((party.ModName, conflict.Type, conflict.Id)))
                                    checkedCount++;
                            }
                        }
                    }
                }
            }
        }
        else
        {
            // Children are created: count them
            foreach (TreeNode child in parent.Nodes)
            {
                var ctags = ParseNodeTag(child);
                if (ctags.FirstOrDefault() == TagPlaceholder) continue;
                if (IsBaseGameNode(child)) continue;
                selectableCount++;
                if (IsChecked(child)) checkedCount++;
            }
        }

        if (selectableCount == 0) { parent.StateImageIndex = StateUnchecked; return; }

        parent.StateImageIndex = checkedCount == 0 ? StateUnchecked
            : checkedCount == selectableCount ? StateChecked
            : StateMixed;
    }

    private void ShowModDetail(string[] tags)
    {
        try
        {
            var mn = tags.Length > 1 ? tags[1] : "";
            var cc = tags.Length > 2 ? tags[2] : "0";
            var ignored = (_currentResult?.Inventory.IgnoredConflicts ?? new()).Contains(IgnoredModKey(mn));

            _detailTitle.Text = $"[Mod] {mn}";
            _detailStats.Text = string.Format(L.T(_currentLang, "DetailModStats"), cc);
            _fixModButton.Text = L.T(_currentLang, "FixThisMod");
            _fixModButton.Visible = true; _fixModButton.Enabled = !ignored;
            _ignoreModButton.Text = L.T(_currentLang, "IgnoreThisMod");
            _ignoreModButton.Visible = !ignored; _ignoreModButton.Enabled = !ignored;
            _restoreModButton.Text = L.T(_currentLang, "Restore");
            _restoreModButton.Visible = ignored; _restoreModButton.Enabled = ignored;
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

    /// <summary>Detail for an ID-view group node: who claims this ID.</summary>
    private void ShowConflictGroupDetail(TreeNode node, string[] tags)
    {
        try
        {
            if (tags.Length < 3) { ClearDetailPanel(); return; }

            var names = new List<string>();
            var hasBaseGame = false;
            foreach (TreeNode child in node.Nodes)
            {
                if (IsBaseGameNode(child)) { hasBaseGame = true; continue; }
                var ct = ParseNodeTag(child);
                if (ct.Length >= 2) names.Add(ct[1]);
            }

            _detailTitle.Text = $"[{L.T(_currentLang, "ConflictTag")}] {tags[1]} #{tags[2]}";
            _detailStats.Text = hasBaseGame
                ? $"{L.T(_currentLang, "BaseGameClash")}\r\n{string.Join(", ", names)}"
                : string.Join(", ", names);

            _fixModButton.Visible = false;
            _ignoreModButton.Visible = false;
            _fixSelfButton.Visible = false;
            _fixOpponentButton.Visible = false;
            _ignoreConflictButton.Visible = false;
            _restoreButton.Visible = false;
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] ShowConflictGroupDetail: {ex.Message}");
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

            _detailTitle.Text = $"[{L.T(_currentLang, "ConflictTag")}] {typ} #{id}";
            _detailStats.Text = string.Format(L.T(_currentLang, "DetailConflictStats"), mn, opp);
            _fixModButton.Visible = false;
            _ignoreModButton.Visible = false;
            _restoreModButton.Visible = false;
            _fixSelfButton.Text = L.T(_currentLang, "FixSelf");
            _fixSelfButton.Visible = true; _fixSelfButton.Enabled = !ignored;
            _fixOpponentButton.Text = L.T(_currentLang, "FixOpponent");
            _fixOpponentButton.Visible = true; _fixOpponentButton.Enabled = !ignored;
            _ignoreConflictButton.Text = L.T(_currentLang, "IgnoreConflict");
            _ignoreConflictButton.Visible = !ignored; _ignoreConflictButton.Enabled = !ignored;
            _restoreButton.Text = L.T(_currentLang, "Restore");
            _restoreButton.Visible = ignored; _restoreButton.Enabled = ignored;
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] ShowConflictDetail: {ex.Message}");
            ClearDetailPanel();
        }
    }

    private void ClearDetailPanel()
    {
        _detailTitle.Text = L.T(_currentLang, "SelectNodeHint");
        _detailStats.Text = "";
        _fixModButton.Visible = false;
        _ignoreModButton.Visible = false;
        _restoreModButton.Visible = false;
        _fixSelfButton.Visible = false;
        _fixOpponentButton.Visible = false;
        _ignoreConflictButton.Visible = false;
        _restoreButton.Visible = false;
    }

    // ==================== Context Menu ====================

    /// <summary>
    /// Rebuilds the menu captions; called again on every language switch, so the
    /// Opening handler is wired separately in the constructor to avoid stacking up.
    /// </summary>
    private void BuildContextMenu()
    {
        _treeContextMenu.Items.Clear();
        _treeContextMenu.Items.Add(L.T(_currentLang, "FixSelf"), null, (_, _) => FixSelfButton_Click(this, EventArgs.Empty));
        _treeContextMenu.Items.Add(L.T(_currentLang, "FixOpponent"), null, (_, _) => FixOpponentButton_Click(this, EventArgs.Empty));
        _treeContextMenu.Items.Add(new ToolStripSeparator());
        _treeContextMenu.Items.Add(L.T(_currentLang, "IgnoreConflict"), null, (_, _) => IgnoreConflictButton_Click(this, EventArgs.Empty));
        _treeContextMenu.Items.Add(L.T(_currentLang, "Restore"), null, (_, _) => RestoreButton_Click(this, EventArgs.Empty));
    }

    private void TreeContextMenu_Opening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        var node = _modTree.SelectedNode;
        if (node == null || _treeContextMenu.Items.Count < 5) { e.Cancel = true; return; }
        var tags = ParseNodeTag(node);
        bool isConflict = tags.Length > 0 && tags[0] == TagConflict;
        bool ignored = tags.Length > 6 && tags[6] == "1";
        _treeContextMenu.Items[0].Visible = isConflict;
        _treeContextMenu.Items[1].Visible = isConflict;
        _treeContextMenu.Items[3].Visible = isConflict && !ignored;
        _treeContextMenu.Items[4].Visible = isConflict && ignored;
        if (!isConflict) e.Cancel = true;
    }

    // ==================== Actions ====================

    private async void FixModButton_Click(object? sender, EventArgs e)
    {
        if (_modTree.SelectedNode == null || _currentResult == null) return;
        var tags = ParseNodeTag(_modTree.SelectedNode);
        if (tags[0] != TagMod) return;
        var mn = tags[1];
        if (_conflictMap == null || !_conflictMap.TryGetValue(mn, out var list)) return;

        SetBusy(true, string.Format(L.T(_currentLang, "RepairingMod"), mn));
        try
        {
            var root = _modsPathTextBox.Text;
            var inventory = _currentResult.Inventory;
            // await rather than ContinueWith, so a failure surfaces instead of
            // being swallowed and reported as success
            var records = await TimedAsync("RepairModConflicts", () => Task.Run(
                () => _repairEngine.RepairModConflicts(root, mn, list, inventory)));

            AppendLog($"[REPAIR] Mod '{mn}' 全部冲突已修复");
            _progressLabel.Text = L.T(_currentLang, "RepairDone");
            ShowRepairSummary(records);
            ScanButton_Click(null, EventArgs.Empty);
        }
        catch (Exception ex) { AppendLog($"[ERROR] {ex.Message}"); MessageBox.Show(this, ex.ToString(), L.T(_currentLang, "RepairFailed")); }
        finally { SetBusy(false); }
    }

    /// <summary>
    /// Persist ignore changes and refresh the view. The conflict data itself is
    /// unchanged, so the expensive map rebuild is skipped and only the tree is redrawn.
    /// </summary>
    private void ApplyIgnoreChange(IEnumerable<string> keys, bool ignored)
    {
        if (_currentResult == null) return;
        var list = keys as IList<string> ?? keys.ToList();

        // Update the in-memory set and redraw at once: the inventory is already
        // loaded, so there is no reason to make the user wait on the disk
        var set = _currentResult.Inventory.IgnoredConflicts;
        foreach (var key in list)
            if (ignored) set.Add(key); else set.Remove(key);

        Timed("PopulateConflictTree", PopulateConflictTree);

        // Persist in the background; the file only records what is already true in memory
        var path = _inventoryPath;
        var snapshot = new HashSet<string>(set);
        _pendingSave = Task.Run(() =>
        {
            try { InventoryStore.SaveIgnoredConflicts(path, snapshot); }
            catch (Exception ex) { AppendLog($"[ERROR] 保存忽略列表失败: {ex.Message}"); }
        });
    }

    private void IgnoreModButton_Click(object? sender, EventArgs e)
    {
        if (_modTree.SelectedNode == null) return;
        var tags = ParseNodeTag(_modTree.SelectedNode);
        if (tags[0] != TagMod) return;
        var mn = tags[1];
        AppendLog($"[IGNORE] Mod '{mn}'");
        ApplyIgnoreChange(new[] { IgnoredModKey(mn) }, true);
    }

    private void RestoreModButton_Click(object? sender, EventArgs e)
    {
        if (_modTree.SelectedNode == null) return;
        var tags = ParseNodeTag(_modTree.SelectedNode);
        if (tags[0] != TagMod) return;
        var mn = tags[1];
        AppendLog($"[RESTORE] Mod '{mn}'");
        ApplyIgnoreChange(new[] { IgnoredModKey(mn) }, false);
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
            var record = await TimedAsync("Repair", () => Task.Run(
                () => _repairEngine.Repair(_modsPathTextBox.Text, conflict, tgt, _currentResult.Inventory)));
            AppendLog($"[REPAIR] {typ}#{id} in {tgtMod}");
            ShowRepairSummary(new[] { record });
            ScanButton_Click(null, EventArgs.Empty);
        }
        catch (Exception ex) { AppendLog($"[ERROR] {ex.Message}"); MessageBox.Show(this, ex.ToString(), L.T(_currentLang, "RepairFailed")); }
    }

    private void IgnoreConflictButton_Click(object? sender, EventArgs e)
    {
        if (_modTree.SelectedNode == null) return;
        var t = ParseNodeTag(_modTree.SelectedNode);
        if (t[0] != TagConflict || t.Length < 7) return;
        AppendLog($"[IGNORE] {t[2]}#{t[3]}");
        ApplyIgnoreChange(new[] { IgnoredConflictKey(t[1], t[2], int.Parse(t[3])) }, true);
    }

    private void RestoreButton_Click(object? sender, EventArgs e)
    {
        if (_modTree.SelectedNode == null) return;
        var t = ParseNodeTag(_modTree.SelectedNode);
        if (t[0] != TagConflict || t.Length < 7) return;
        AppendLog($"[RESTORE] {t[2]}#{t[3]}");
        ApplyIgnoreChange(new[] { IgnoredConflictKey(t[1], t[2], int.Parse(t[3])) }, false);
    }

    /// <summary>
    /// Shows what a repair actually changed. Without this the only trace is a log
    /// line in a scrolling pane, which reads as "nothing happened".
    /// </summary>
    private void ShowRepairSummary(IReadOnlyList<RepairRecord> records)
    {
        if (records.Count == 0)
        {
            MessageBox.Show(this, L.T(_currentLang, "RepairNothingDone"),
                L.T(_currentLang, "RepairSummaryTitle"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        const int maxLines = 20;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(string.Format(L.T(_currentLang, "RepairSummaryHeader"), records.Count));
        sb.AppendLine();

        foreach (var r in records.Take(maxLines))
        {
            sb.AppendLine($"{r.ModName}");
            sb.AppendLine($"    {r.Type} #{r.OldId} → #{r.NewId}");
            sb.AppendLine($"    {r.RelativePath}");
        }

        if (records.Count > maxLines)
            sb.AppendLine(string.Format(L.T(_currentLang, "RepairSummaryMore"), records.Count - maxLines));

        sb.AppendLine();
        sb.AppendLine(L.T(_currentLang, "RepairSummaryBackup"));

        MessageBox.Show(this, sb.ToString(), L.T(_currentLang, "RepairSummaryTitle"),
            MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    // ==================== Batch operations ====================

    private void UpdateBatchButtonText()
    {
        _batchFixButton.Text = $"{L.T(_currentLang, "BatchFix")} ({_checkedCount})";
        _batchIgnoreButton.Text = $"{L.T(_currentLang, "BatchIgnore")} ({_checkedCount})";
        _batchRestoreButton.Text = L.T(_currentLang, "BatchRestore");

        if (_checkedCount == 0)
        {
            // No selections: disable both ignore/restore
            _batchFixButton.Enabled = false;
            _batchIgnoreButton.Enabled = false;
            _batchRestoreButton.Enabled = false;
            return;
        }

        // Count how many checked conflicts are ignored vs not ignored
        var ignoredSet = _currentResult?.Inventory.IgnoredConflicts ?? new();
        int ignoredCount = 0, notIgnoredCount = 0;

        foreach (var (modName, type, id) in _checkedKeys)
        {
            if (string.Equals(modName, ScanEngine.BaseGameName, StringComparison.Ordinal))
                continue;

            var key = IgnoredConflictKey(modName, type.ToString(), id);
            if (ignoredSet.Contains(key))
                ignoredCount++;
            else
                notIgnoredCount++;
        }

        // Enable/disable buttons based on selection state
        _batchFixButton.Enabled = _checkedCount > 0;
        _batchIgnoreButton.Enabled = notIgnoredCount > 0;
        _batchRestoreButton.Enabled = ignoredCount > 0;
    }

    private int CountCheckedConflicts()
    {
        // Count all keys in _checkedKeys that are not base game conflicts
        int count = 0;
        foreach (var (modName, _, _) in _checkedKeys)
        {
            if (!string.Equals(modName, ScanEngine.BaseGameName, StringComparison.Ordinal))
                count++;
        }
        return count;
    }

    /// <summary>
    /// Recount and refresh the batch buttons. Called after a toggle or a rebuild;
    /// the count is cached so the buttons themselves never trigger a tree walk.
    /// </summary>
    private void RecountChecked()
    {
        _checkedCount = CountCheckedConflicts();
        UpdateBatchButtonText();
    }

    private List<(string modName, DbIdType type, int id)> GetCheckedConflicts()
    {
        var list = new List<(string, DbIdType, int)>();
        foreach (var (modName, type, id) in _checkedKeys)
        {
            if (!string.Equals(modName, ScanEngine.BaseGameName, StringComparison.Ordinal))
                list.Add((modName, type, id));
        }
        return list;
    }

    private async void BatchFixButton_Click(object? sender, EventArgs e)
    {
        var conflicts = GetCheckedConflicts();
        if (conflicts.Count == 0) return;

        // Declared outside the try so a mid-batch failure can still report what landed
        var records = new List<RepairRecord>();

        SetBusy(true, string.Format(L.T(_currentLang, "BatchRepairing"), conflicts.Count));
        try
        {
            var root = _modsPathTextBox.Text;
            var inventory = _currentResult!.Inventory;
            var all = _currentResult.Conflicts;

            // The whole batch runs as one background task rather than one per item
            await TimedAsync("BatchRepair", () => Task.Run(() =>
            {
                for (int i = 0; i < conflicts.Count; i++)
                {
                    var (modName, type, id) = conflicts[i];
                    var conflict = all.FirstOrDefault(c => c.Type == type && c.Id == id);
                    var tgt = conflict?.Parties.FirstOrDefault(p => string.Equals(p.ModName, modName, StringComparison.OrdinalIgnoreCase));
                    if (conflict == null || tgt == null) continue;

                    var record = _repairEngine.Repair(root, conflict, tgt, inventory);
                    records.Add(record);
                    AppendLog($"[REPAIR] {type}#{id} in {modName}");
                    UpdateProgress(i + 1, conflicts.Count);
                }
            }));

            ShowRepairSummary(records);
            ScanButton_Click(null, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] {ex.Message}");
            MessageBox.Show(this, ex.ToString(), L.T(_currentLang, "BatchRepairFailed"));

            // Files repaired before the failure are already changed on disk;
            // report them rather than leaving the user thinking nothing happened.
            if (records.Count > 0)
            {
                ShowRepairSummary(records);
                ScanButton_Click(null, EventArgs.Empty);
            }
        }
        finally { SetBusy(false); }
    }

    private void BatchIgnoreButton_Click(object? sender, EventArgs e)
    {
        var conflicts = GetCheckedConflicts();
        if (conflicts.Count == 0) return;

        // One load/save for the whole batch rather than a file round trip per conflict
        var keys = new List<string>(conflicts.Count);
        foreach (var (modName, type, id) in conflicts)
        {
            keys.Add(IgnoredConflictKey(modName, type.ToString(), id));
            AppendLog($"[IGNORE] {type}#{id} in {modName}");
        }

        ApplyIgnoreChange(keys, true);
    }

    private void BatchRestoreButton_Click(object? sender, EventArgs e)
    {
        var conflicts = GetCheckedConflicts();
        if (conflicts.Count == 0) return;

        // One load/save for the whole batch rather than a file round trip per conflict
        var keys = new List<string>(conflicts.Count);
        foreach (var (modName, type, id) in conflicts)
        {
            keys.Add(IgnoredConflictKey(modName, type.ToString(), id));
            AppendLog($"[RESTORE] {type}#{id} in {modName}");
        }

        ApplyIgnoreChange(keys, false);
    }

    private void ExpandAllButton_Click(object? sender, EventArgs e)
    {
        // Warn if there are many top-level nodes, as expanding all can be slow
        if (_modTree.Nodes.Count > 200)
        {
            var msg = string.Format(
                L.T(_currentLang, "ExpandAllWarning") ?? $"展开全部 {_modTree.Nodes.Count} 个节点可能需要较长时间，是否继续？",
                _modTree.Nodes.Count);
            if (MessageBox.Show(this, msg, L.T(_currentLang, "ExpandAll"), MessageBoxButtons.YesNo, MessageBoxIcon.Question)
                != DialogResult.Yes)
                return;
        }

        _modTree.BeginUpdate();
        foreach (TreeNode node in _modTree.Nodes) node.ExpandAll();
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
        // This is a scan-time filter: disabled mods are left out of the inventory
        // altogether, so re-enabling them means scanning again to get them back.
        if (_currentResult != null && !_isRefreshing)
            ScanButton_Click(null, EventArgs.Empty);
    }

    private void ShowIgnoredCheck_Changed(object? sender, EventArgs e)
    {
        // Pure display filter: the ignore set is already in memory, so just rebuild the tree
        if (_currentResult != null) Timed("PopulateConflictTree", PopulateConflictTree);
    }

    // ==================== Refresh (UI only) ====================

    private bool _isRefreshing;
    private async void RefreshTreeFromMemory()
    {
        if (_currentResult == null || _isRefreshing) return;
        _isRefreshing = true;
        SetBusy(true, L.T(_currentLang, "Refreshing"));

        try
        {
            // The in-memory ignore set is the source of truth, so the file is not re-read here
            await TimedAsync("BuildConflictMap(refresh)", () => Task.Run(
                () => _conflictMap = _currentResult!.BuildConflictMap()));

            // Already back on the UI thread after await, so no Invoke needed
            Timed("PopulateConflictTree", PopulateConflictTree);
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] RefreshTreeFromMemory: {ex.Message}");
        }
        finally
        {
            _isRefreshing = false;
            SetBusy(false);
        }
    }

    // ==================== Log / Progress ====================

    /// <summary>
    /// Shows that work is in progress and blocks input that would start more of it,
    /// so the window stays responsive instead of appearing frozen.
    /// </summary>
    /// <summary>
    /// Times an operation and logs it when it is slow enough for the user to notice,
    /// so a freeze can be traced to the step that caused it.
    /// </summary>
    private readonly record struct PerfSnapshot(int Gen0, int Gen1, int Gen2, int Handles, uint Gdi, uint User);

    private PerfSnapshot TakePerfSnapshot(System.Diagnostics.Process proc) =>
        new(GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
            proc.HandleCount,
            GetGuiResources(proc.Handle, GuiResourcesGdiObjects),
            GetGuiResources(proc.Handle, GuiResourcesUserObjects));

    /// <summary>
    /// Shared by <see cref="Timed"/> and <see cref="TimedAsync"/>. The field list and the
    /// 100 ms threshold are deliberately unchanged: existing logs are compared against it.
    /// </summary>
    private void EmitPerf(string label, long elapsedMs, System.Diagnostics.Process proc, PerfSnapshot before)
    {
        if (elapsedMs < 100) return;

        proc.Refresh();
        // A slow rebuild alone does not stall the whole desktop; GDI/USER
        // handles and gen2 collections are what starve the window manager.
        var gdi = GetGuiResources(proc.Handle, GuiResourcesGdiObjects);
        var user = GetGuiResources(proc.Handle, GuiResourcesUserObjects);
        AppendLog(
            $"[PERF] {label}: {elapsedMs} ms | " +
            $"GC {GC.CollectionCount(0) - before.Gen0}/{GC.CollectionCount(1) - before.Gen1}/{GC.CollectionCount(2) - before.Gen2} | " +
            $"heap {GC.GetTotalMemory(false) / 1048576} MB | " +
            $"ws {proc.WorkingSet64 / 1048576} MB | " +
            $"handles {proc.HandleCount} (+{proc.HandleCount - before.Handles}) | " +
            $"gdi {gdi} (+{gdi - before.Gdi}) | " +
            $"user {user} (+{user - before.User})");
    }

    private void Timed(string label, Action action)
    {
        var proc = System.Diagnostics.Process.GetCurrentProcess();
        var before = TakePerfSnapshot(proc);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { action(); }
        finally { sw.Stop(); EmitPerf(label, sw.ElapsedMilliseconds, proc, before); }
    }

    /// <summary>Same measurement for the awaited background phases: scan, map build, repair.</summary>
    private async Task<T> TimedAsync<T>(string label, Func<Task<T>> action)
    {
        var proc = System.Diagnostics.Process.GetCurrentProcess();
        var before = TakePerfSnapshot(proc);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { return await action(); }
        finally { sw.Stop(); EmitPerf(label, sw.ElapsedMilliseconds, proc, before); }
    }

    /// <summary>Overload for phases that produce no value, such as the batch repair loop.</summary>
    private async Task TimedAsync(string label, Func<Task> action)
    {
        var proc = System.Diagnostics.Process.GetCurrentProcess();
        var before = TakePerfSnapshot(proc);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { await action(); }
        finally { sw.Stop(); EmitPerf(label, sw.ElapsedMilliseconds, proc, before); }
    }

    /// <summary>
    /// One full compaction after a batch. Parsing every database file leaves a large
    /// amount of transient garbage that no gen2 collection ever reclaims on its own
    /// (a field report showed GC 16/3/0 with heap 351 MB but a 1537 MB working set),
    /// so the peak stays committed and stalls a machine already low on headroom.
    /// </summary>
    private void CompactMemory(string label)
    {
        var proc = System.Diagnostics.Process.GetCurrentProcess();
        proc.Refresh();
        var wsBefore = proc.WorkingSet64 / 1048576;
        var heapBefore = GC.GetTotalMemory(false) / 1048576;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
            System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        sw.Stop();

        proc.Refresh();
        AppendLog(
            $"[PERF] compact ({label}): {sw.ElapsedMilliseconds} ms | " +
            $"heap {heapBefore} -> {GC.GetTotalMemory(false) / 1048576} MB | " +
            $"ws {wsBefore} -> {proc.WorkingSet64 / 1048576} MB");
    }

    /// <summary>
    /// Records a resource high-water mark. Windows caps GDI and USER objects at
    /// 10000 per process by default, and nearing that limit slows the whole desktop
    /// (including the cursor), not just this window.
    /// </summary>
    // P/Invoke for GUI resource monitoring used by DumpDiagnostics
    private const uint GuiResourcesGdiObjects = 0;
    private const uint GuiResourcesUserObjects = 1;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

    private void SetBusy(bool busy, string? status = null)
    {
        if (InvokeRequired) { BeginInvoke(() => SetBusy(busy, status)); return; }

        UseWaitCursor = busy;
        _scanButton.Enabled = !busy;
        _batchFixButton.Enabled = !busy && _checkedCount > 0;
        _batchIgnoreButton.Enabled = !busy && _checkedCount > 0;
        _batchRestoreButton.Enabled = !busy && _checkedCount > 0;
        _sortCombo.Enabled = !busy;
        _viewByModRadio.Enabled = !busy;
        _viewByIdRadio.Enabled = !busy;
        _includeDisabledCheck.Enabled = !busy;
        _showIgnoredCheck.Enabled = !busy;

        if (busy) { _progressBar.Style = ProgressBarStyle.Marquee; _lastProgressPercent = -1; }
        else _progressBar.Style = ProgressBarStyle.Continuous;
        if (status != null) _progressLabel.Text = status;
    }

    /// <summary>
    /// Queue a log line to the central Log system. This entry point is kept for backwards
    /// compatibility with 33 existing call sites; internally it routes to Log.Info("UI", msg).
    /// Lines are buffered and flushed on a timer to avoid serializing background scans.
    /// </summary>
    /// <summary>
    /// Scan chatter: one line per file is useful when diagnosing, useless otherwise,
    /// so only the notable lines stay at Info.
    /// </summary>
    private void ScanLog(string msg)
    {
        if (msg.StartsWith("[SKIP]") || msg.StartsWith("[DEBUG]") || msg.StartsWith("[PARSE]"))
            Log.Debug("Scan", msg);
        else
            Log.Info("Scan", msg);
    }

    private void AppendLog(string msg)
    {
        // Only hand the line to Log: its UiSink is what fills the display buffer,
        // so buffering here as well would print everything twice.
        Log.Info("UI", msg);
    }

    /// <summary>
    /// Render queued log lines to the text box. Called by a timer to batch updates.
    /// </summary>
    private void FlushLog()
    {
        string[] pending;
        lock (_logBuffer)
        {
            if (_logBuffer.Count == 0) return;
            pending = _logBuffer.ToArray();
            _logBuffer.Clear();
        }

        var text = string.Join(Environment.NewLine, pending) + Environment.NewLine;

        // Keep the box bounded; a full scan can emit far more lines than anyone reads
        if (_logBox.Lines.Length > LogBoxLineLimit) _logBox.Clear();
        _logBox.AppendText(text);
    }

    private void OpenLogButton_Click(object? sender, EventArgs e)
    {
        try
        {
            FlushLog();
            var logPath = Log.LogPath;
            if (!File.Exists(logPath)) File.WriteAllText(logPath, string.Empty);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(logPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            var logPath = Log.LogPath;
            MessageBox.Show(this, logPath + Environment.NewLine + Environment.NewLine + ex.Message,
                L.T(_currentLang, "LogLabel"));
        }
    }

    private void LogLevelCombo_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_logLevelCombo.SelectedItem is LogLevel level)
            Log.MinLevel = level;
    }

    private void CopyLogButton_Click(object? sender, EventArgs e)
    {
        try
        {
            var text = _logBox.Text;
            if (!string.IsNullOrEmpty(text))
                Clipboard.SetText(text);
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] Copy failed: {ex.Message}");
        }
    }

    private void ClearLogButton_Click(object? sender, EventArgs e)
    {
        _logBox.Clear();
        AppendLog("[INFO] Log cleared by user");
    }

    private void DumpDiagButton_Click(object? sender, EventArgs e)
    {
        DumpDiagnostics();
    }

    /// <summary>
    /// Capture a complete snapshot of runtime state for debugging.
    /// Writes at Debug level so it can be toggled on/off via the log level combo.
    /// Called automatically on startup and when the user clicks the dump button.
    /// </summary>
    private void DumpDiagnostics()
    {
        try
        {
            Log.Debug("Diag", "===== Diagnostics Dump =====");

            // Process info
            var proc = System.Diagnostics.Process.GetCurrentProcess();
            proc.Refresh();
            var gdi = GetGuiResources(proc.Handle, GuiResourcesGdiObjects);
            var user = GetGuiResources(proc.Handle, GuiResourcesUserObjects);
            Log.Debug("Diag", $"Process: WS={proc.WorkingSet64 / 1048576} MB, " +
                $"PrivateMem={proc.PrivateMemorySize64 / 1048576} MB, " +
                $"Handles={proc.HandleCount}, GDI={gdi}, USER={user}, Threads={proc.Threads.Count}");

            // UI layout
            Log.Debug("Diag", $"MainSplit: Panel1={_mainSplit.Panel1.Bounds}, Panel2={_mainSplit.Panel2.Bounds}");
            Log.Debug("Diag", $"TreeSplit: Panel1={_treeSplit.Panel1.Bounds}, Panel2={_treeSplit.Panel2.Bounds}");
            Log.Debug("Diag", $"ColumnHeader: {_columnHeader.Bounds}, Visible={_columnHeader.Visible}");
            Log.Debug("Diag", $"ModTree: {_modTree.Bounds}, Dock={_modTree.Dock}");
            Log.Debug("Diag", $"Toolbar: {_toolbar.Bounds}, Batch: {_batchToolbar.Bounds}");

            // Data scale
            var conflictCount = _currentResult?.Conflicts.Count ?? 0;
            var invCount = 0;
            if (_currentResult?.Inventory.Entries != null)
                invCount = _currentResult.Inventory.Entries.Count;
            Log.Debug("Diag", $"Data: Conflicts={conflictCount}, InventoryEntries={invCount}, " +
                $"ConflictMap={_conflictMap?.Count ?? 0}, CheckedKeys={_checkedKeys.Count}, TreeNodes={_modTree.Nodes.Count}");

            // Config
            Log.Debug("Diag", $"Config: Language={_currentLang}, " +
                $"IncludeDisabled={_includeDisabledCheck.Checked}, ShowIgnored={_showIgnoredCheck.Checked}");
        }
        catch (Exception ex)
        {
            Log.Error("Diag", ex);
        }
    }

    /// <summary>
    /// Called once per file from the scan thread. Uses BeginInvoke so the scan never
    /// waits on the UI, and only repaints on change so it does not flood the queue.
    /// </summary>
    private void UpdateProgress(int done, int total)
    {
        if (InvokeRequired)
        {
            var percent = total > 0 ? done * 100 / total : -1;
            if (percent == _lastProgressPercent && done != total) return;
            _lastProgressPercent = percent;
            BeginInvoke(() => UpdateProgress(done, total));
            return;
        }

        if (total < 0)
        {
            _progressBar.Style = ProgressBarStyle.Marquee;
            _progressLabel.Text = L.T(_currentLang, "Scanning");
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
        if (_langCombo.SelectedItem is LangItem item)
        { _currentLang = item.Lang; UpdateUILanguage(); }
    }

    private void SelectLangItem(UiLanguage lang)
    {
        foreach (var item in _langCombo.Items)
            if (item is LangItem li && li.Lang == lang) { _langCombo.SelectedItem = item; return; }
    }

    private void UpdateUILanguage()
    {
        Text = L.T(_currentLang, "AppTitle");
        _pathLabel.Text = L.T(_currentLang, "PathLabel");
        _selectButton.Text = L.T(_currentLang, "SelectModsDir");
        _scanButton.Text = L.T(_currentLang, "StartScan");
        _reportButton.Text = L.T(_currentLang, "ExportReport");
        _langLabel.Text = L.T(_currentLang, "LanguageLabel");
        _includeDisabledCheck.Text = L.T(_currentLang, "IncludeDisabledMods");
        _showIgnoredCheck.Text = L.T(_currentLang, "ShowIgnoredConflicts");
        _batchLabel.Text = L.T(_currentLang, "BatchLabel");
        _expandAllButton.Text = L.T(_currentLang, "ExpandAll");
        _collapseAllButton.Text = L.T(_currentLang, "CollapseAll");
        _sortLabel.Text = L.T(_currentLang, "SortLabel");
        _logLabel.Text = L.T(_currentLang, "LogLabel");
        _logLevelLabel.Text = L.T(_currentLang, "LogLevelLabel");
        _copyLogButton.Text = L.T(_currentLang, "CopyAll");
        _clearLogButton.Text = L.T(_currentLang, "ClearLog");
        _dumpDiagButton.Text = L.T(_currentLang, "DumpDiag");
        _openLogButton.Text = L.T(_currentLang, "OpenLogFile");
        _viewLabel.Text = L.T(_currentLang, "ViewLabel");
        _viewByModRadio.Text = L.T(_currentLang, "ViewByMod");
        _viewByIdRadio.Text = L.T(_currentLang, "ViewById");
        _fixModButton.Text = L.T(_currentLang, "FixThisMod");
        _ignoreModButton.Text = L.T(_currentLang, "IgnoreThisMod");
        _restoreModButton.Text = L.T(_currentLang, "Restore");
        _fixSelfButton.Text = L.T(_currentLang, "FixSelf");
        _fixOpponentButton.Text = L.T(_currentLang, "FixOpponent");
        _ignoreConflictButton.Text = L.T(_currentLang, "IgnoreConflict");
        _restoreButton.Text = L.T(_currentLang, "Restore");

        // Keeps the current selection and the live checked count
        RefillSortCombo();
        UpdateBatchButtonText();
        BuildContextMenu();

        // Node captions are composed in PopulateConflictTree, so the tree has to be
        // rebuilt for the localized suffixes to take effect
        if (_currentResult != null) PopulateConflictTree();

        if (_modTree.SelectedNode != null)
            ModTree_AfterSelect(null, new TreeViewEventArgs(_modTree.SelectedNode));
        else
            ClearDetailPanel();
    }

    private void RefillSortCombo()
    {
        var previous = Math.Max(0, _sortCombo.SelectedIndex);
        _suppressSortEvent = true;
        try
        {
            _sortCombo.Items.Clear();
            _sortCombo.Items.Add(L.T(_currentLang, "SortByName"));
            _sortCombo.Items.Add(L.T(_currentLang, "SortByIdCount"));
            _sortCombo.Items.Add(L.T(_currentLang, "SortByModCount"));
            _sortCombo.SelectedIndex = Math.Min(previous, _sortCombo.Items.Count - 1);
        }
        finally
        {
            _suppressSortEvent = false;
        }
    }
}
