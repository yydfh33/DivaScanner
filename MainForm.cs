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
    /// <summary>One of the other mods claiming a conflict's ID. Read-only: it carries no
    /// checkbox, because the tickable unit stays "this mod gives up the ID".</summary>
    private const string TagOpponent = "Opponent";
    private const string TagPlaceholder = "Placeholder";
    private const string TagVanillaRoot = "VanillaRoot";
    private const string TagVanillaFile = "VanillaFile";
    private const string TagOverlapRoot = "OverlapRoot";
    private const string TagOverlapFile = "OverlapFile";
    private const string TagFoundFile = "FoundFile";
    private const string TagOverlapVersion = "OverlapVersion";
    private const string TagOverlapGroup = "OverlapGroup";
    private const string TagOverlapModSet = "OverlapModSet";
    private const string TagOverlapLostMod = "OverlapLostMod";
    private const string TagOverlapModFiles = "OverlapModFiles";
    private const string TagVanillaMod = "VanillaMod";
    private const string TagMissingRoot = "MissingRoot";
    private const string TagMissingMod = "MissingMod";
    /// <summary>A mod whose modules stop resolving somewhere; see ModuleChainBreak.</summary>
    private const string TagChainMod = "ChainMod";
    /// <summary>A mod whose sprite entries name pictures nothing ships.</summary>
    private const string TagSpriteMod = "SpriteMod";
    /// <summary>A mod whose sprite sets are read from an archive another mod ships.</summary>
    private const string TagSprSetMod = "SprSetMod";
    /// <summary>One file under a mod in that section: group index, then the row's place in it.</summary>
    private const string TagSprSetFile = "SprSetFile";
    /// <summary>
    /// A heading inside the file page's merged node. Its siblings are in a deliberate order --
    /// what costs the most first -- so the row sort must not reorder them.
    /// </summary>
    private const string TagFileSection = "FileSection";

    /// <summary>One entry under a file row: the mod holding it, then the database declaring it.</summary>
    private const string TagMissingEntry = "MissingEntry";

    /// <summary>One Module, or one break in it, under a file row: the mod it belongs to.</summary>
    private const string TagChainEntry = "ChainEntry";
    /// <summary>A mod the name search found that has no conflict row of its own.</summary>
    private const string TagSearchHit = "SearchHit";
    /// <summary>The one row saying the name search found nothing.</summary>
    private const string TagSearchEmpty = "SearchEmpty";

    private const int StateUnchecked = 0;
    private const int StateChecked = 1;
    /// <summary>A clash between two mods that may be one mod twice over: not open to repair
    /// until the review window has settled which they are.</summary>
    private const int StateLocked = 3;
    private const int StateMixed = 2;

    private static bool IsChecked(TreeNode node) => node.StateImageIndex == StateChecked;

    // Strikeout font for ignored rows (grey is reserved for disabled mods)
    private Font? _strikeoutFont;

    // Muted tints so the row stays readable; each conflict type gets its own.
    private static Color TypeColorOf(DbIdType type) => IdTypes.ColumnOf(type) switch
    {
        DbIdType.ObjectSet   => Color.FromArgb(232, 240, 254),   // blue
        DbIdType.Texture     => Color.FromArgb(232, 245, 233),   // green
        DbIdType.Sprite      => Color.FromArgb(243, 235, 250),   // purple
        DbIdType.SpriteImage => Color.FromArgb(252, 238, 226),   // orange
        DbIdType.ItemMiku    => Color.FromArgb(250, 246, 220),   // yellow: every character's items
        DbIdType.CostumeMiku => Color.FromArgb(247, 240, 228),   // sand: every character's costumes
        DbIdType.Module      => Color.FromArgb(226, 244, 246),   // teal
        DbIdType.Customize   => Color.FromArgb(236, 242, 228),   // olive: accessories
        DbIdType.ObjectSetName => Color.FromArgb(226, 235, 250), // deeper blue than ObjectSet
        _ => Color.Transparent
    };

    // Column layout, measured from the right edge so the tree can be resized.
    // Sized from the actual header text at load time: fixed pixel widths were far
    // too narrow once the display scaling enlarged the font.
    private int ColWidth = 62;
    /// <summary>
    /// The file page's columns, in order. They are not number kinds, so they are named by their
    /// heading: what a row stands for, and how many versions of it there are.
    /// </summary>
    private static readonly string[] FileColumnKeys = { "ColFiles", "ColMods", "ColVersions" };

    private static readonly DbIdType[] ColumnTypes = new[]
    {
        // One column per kind, left to right in this order -- the order the type filter lists them,
        // so a filtered row's number sits under the heading the filter named. ItemMiku stands for
        // all ten characters' item numbers, Module for the module, accessory and costume tables
        // (IdTypes.ColumnOf).
        DbIdType.ObjectSet, DbIdType.ObjectSetName, DbIdType.Texture, DbIdType.Sprite, DbIdType.SpriteImage,
        DbIdType.ItemMiku, DbIdType.CostumeMiku, DbIdType.Module, DbIdType.Customize
    };

    /// <summary>
    /// Selection state lives here rather than on TreeNode.StateImageIndex, which would
    /// vanish when a branch is collapsed under lazy loading. Keys are (ModName, Type, Id).
    /// The set itself is inside TickBoard, where nothing reaches it except through the gate.
    /// </summary>
    private readonly TickBoard _ticks;
    private readonly Dictionary<(DbIdType Type, int Id), ModRelationGate> _gateCache = new();

    // ============ Top toolbar ============
    // Wrapping panels: controls spill onto a second row instead of being clipped.
    // Three columns: the work on the left, an empty middle that takes up the slack, and what
    // you reach for afterwards pinned to the right. A plain Panel cannot do this -- it measures
    // nothing when its children are docked, and the whole window collapsed to a title bar.
    private readonly TableLayoutPanel _toolbar = new()
    {
        Dock = DockStyle.Top, Padding = new Padding(4), AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 3, RowCount = 1
    };
    // The left side stretches with the window and wraps onto a second row when there is not
    // enough of it; the right side keeps its own width. Sized the other way round, the path box
    // alone is 300 pixels and pushed the right-hand buttons off the edge of a narrow window.
    // Anchored left and sized to its contents, but never wider than AdjustToolbarForWidth
    // allows: an AutoSize panel ignores its anchors, so without that cap it grew past its own
    // column and drew over the buttons on the right.
    private readonly FlowLayoutPanel _toolbarLeft = new()
    {
        Anchor = AnchorStyles.Left, WrapContents = true, AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0)
    };
    private readonly FlowLayoutPanel _toolbarRight = new()
    {
        Anchor = AnchorStyles.Right, WrapContents = true, AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0)
    };

    private readonly Label _pathLabel = new() { AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(3, 7, 3, 3) };
    /// <summary>How wide the path box is when there is room, and the least it will shrink to.</summary>
    private const int PathBoxWide = 300, PathBoxNarrow = 120;

    private readonly TextBox _modsPathTextBox = new()
    {
        ReadOnly = true, Width = PathBoxWide, MinimumSize = new Size(PathBoxNarrow, 0),
        Margin = new Padding(3, 4, 3, 3)
    };
    private readonly Button _selectButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Button _scanButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Button _reportButton = new() { AutoSize = true, Margin = new Padding(3) };

    /// <summary>
    /// The report always goes to the same file, so where it is should be on screen rather than
    /// said once and lost. Shows its size and time whenever it exists, and opens it when clicked.
    /// </summary>
    private readonly LinkLabel _reportFileLink = new()
    {
        AutoSize = true, Visible = false, Margin = new Padding(0, 7, 6, 3)
    };
    private readonly Label _langLabel = new() { AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(3, 7, 3, 3) };
    private readonly ComboBox _langCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170, Margin = new Padding(3, 4, 3, 3) };
    private readonly CheckBox _includeDisabledCheck = new() { AutoSize = true, Checked = true, Margin = new Padding(3, 7, 3, 3) };
    private readonly CheckBox _showIgnoredCheck = new() { AutoSize = true, Margin = new Padding(3, 7, 3, 3) };

    // ============ Progress area ============
    /// <summary>
    /// The progress row sizes itself to what is in it. It was a fixed 30 pixels, and at the display
    /// scaling in use the stop button and the progress text were taller than that and got cut off.
    /// </summary>
    private readonly TableLayoutPanel _progressPanel = new()
    {
        Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        ColumnCount = 3, RowCount = 1, Padding = new Padding(4, 2, 4, 2),
        // Nothing has run yet, so there is nothing to report; it appears with the first scan.
        Visible = false
    };
    private readonly ProgressBar _progressBar = new() { Dock = DockStyle.Fill, Height = 20, Style = ProgressBarStyle.Continuous };
    private readonly Label _progressLabel = new() { AutoSize = true, Anchor = AnchorStyles.Left, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(6, 3, 6, 3) };
    /// <summary>Stops a running restore or batch repair after the item it is on. Only visible while one runs.</summary>
    private readonly Button _stopButton = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Anchor = AnchorStyles.Right, Visible = false };
    private CancellationTokenSource? _stopCancel;

    /// <summary>
    /// The two kinds of finding, which is a different question from how to arrange either of them.
    /// Both pages show the same tree: the selected one gets it, so the window keeps one list.
    /// </summary>
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private readonly TabPage _tabConflicts = new();
    private readonly TabPage _tabFiles = new();

    /// <summary>Which arrangement each page was left on, so switching back does not reset it.</summary>
    private bool _conflictByIdArrangement;
    private bool _fileByFileArrangement;

    /// <summary>
    /// The arrangement the file page's rows on screen were actually built with. Rows whose
    /// children are built when the user opens them are built long after PopulateConflictTree has
    /// returned, and so cannot be handed the value as a parameter; they read this instead of the
    /// switch above, so a row can never be read one way and drawn the other.
    /// </summary>
    private FileRowArrangement _rowsBuiltAs;

    private bool _switchingTabs;

    /// <summary>Opens and closes the log, which is worth a third of the window only while reading it.</summary>
    private readonly Button _logToggleButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly ToolTip _scanTip = new() { AutoPopDelay = 12000, InitialDelay = 400, ReshowDelay = 100 };

    // ============ Batch action toolbar ============
    /// <summary>
    /// What acts on the rows that are ticked, directly below the list they are ticked in, rather
    /// than in a strip of its own above everything else.
    /// </summary>
    private readonly FlowLayoutPanel _batchToolbar = new()
    {
        Dock = DockStyle.Bottom, Padding = new Padding(4, 2, 4, 2),
        WrapContents = true, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink
    };

    /// <summary>
    /// What is shown, sitting directly above what it shows. Twenty-two controls in one row
    /// read as one undifferentiated strip; the ones that only change the view belong next to
    /// the list, not next to the buttons that rewrite files.
    /// </summary>
    private readonly FlowLayoutPanel _viewToolbar = new()
    {
        Dock = DockStyle.Top, Padding = new Padding(4, 2, 4, 2),
        WrapContents = true, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink
    };
    private readonly Label _batchLabel = new() { AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(3, 7, 3, 3) };
    private readonly Button _batchFixButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Button _batchIgnoreButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Button _batchRestoreButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Button _expandAllButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Button _collapseAllButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Button _selectAllButton = new() { AutoSize = true, Margin = new Padding(3) };

    /// <summary>
    /// Clears only what the filters leave on screen. Select all and invert have always worked on
    /// the visible rows, so a clear that swept away hidden ticks as well was the odd one out:
    /// narrowing to one mod, clearing, and finding every other mod's ticks gone with it.
    /// </summary>
    private readonly Button _clearVisibleButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Button _invertSelectionButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Button _clearSelectionButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Button _smartSelectButton = new() { AutoSize = true, Margin = new Padding(3) };
    /// <summary>How many ticked rows the current filter or search is hiding; blank when none are.</summary>
    private readonly Label _hiddenTicksLabel = new()
    {
        AutoSize = true, Visible = false, Margin = new Padding(8, 7, 3, 3), ForeColor = TagIgnoredColor
    };
    private readonly Button _restoreBackupsButton = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly CheckBox _hideVanillaCopiesCheck = new() { AutoSize = true, Checked = true, Margin = new Padding(3, 7, 3, 3) };

    // A scan is a snapshot. Deleting a mod in DivaModManager leaves the list showing numbers that
    // no longer exist, with nothing to say so. These watch for that and put a line above the list;
    // they never rescan by themselves, because a scan takes fifteen seconds and mods are switched
    // about in runs of five or six.
    private readonly Panel _staleBanner = new()
    {
        Dock = DockStyle.Top, AutoSize = true, Visible = false,
        BackColor = Color.FromArgb(0xFF, 0xF4, 0xCE), Padding = new Padding(8, 5, 8, 5)
    };
    private readonly Label _staleLabel = new() { AutoSize = true, Margin = new Padding(0, 5, 10, 0) };
    private readonly Button _staleRescanButton = new() { AutoSize = true, Margin = new Padding(0, 0, 6, 0) };
    private readonly Button _staleDismissButton = new() { AutoSize = true, Text = "✕", Margin = new Padding(0) };
    // The log panel starts collapsed, so everything the tool said went nowhere: clicking
    // "generate report" looked like nothing happened, though the report was written every time.
    // One line along the bottom carries the latest thing worth reading, and opens the log.
    private readonly TableLayoutPanel _messageStrip = new()
    {
        Dock = DockStyle.Bottom, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        ColumnCount = 3, RowCount = 1, Padding = new Padding(8, 3, 8, 3), Cursor = Cursors.Hand
    };
    private readonly Label _messageLabel = new() { AutoSize = true, Anchor = AnchorStyles.Left, Cursor = Cursors.Hand };
    private readonly Label _messageMore = new() { AutoSize = true, Anchor = AnchorStyles.Right, Cursor = Cursors.Hand, ForeColor = SystemColors.GrayText };
    private int _unreadMessages;

    /// <summary>A scan is under way. Guards against a second one being started on top of it.</summary>
    private bool _scanRunning;

    private FileSystemWatcher? _modsWatcher, _configWatcher;
    private readonly System.Windows.Forms.Timer _staleTimer = new() { Interval = 1500 };
    private HashSet<string> _scannedModFolders = new(StringComparer.OrdinalIgnoreCase);
    private string? _scannedConfigHash;
    private DateTime _scannedAt;
    private readonly Button _relationButton = new() { AutoSize = true, Margin = new Padding(3) };
    private RelationReviewForm? _relationForm;
    private readonly Label _sortLabel = new() { AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(3, 7, 3, 3) };
    private readonly ComboBox _sortCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150, Margin = new Padding(3, 4, 3, 3) };
    private readonly Label _viewLabel = new() { AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(3, 7, 3, 3) };
    private readonly RadioButton _viewByModRadio = new() { AutoSize = true, Checked = true, Margin = new Padding(3, 7, 3, 3) };
    private readonly RadioButton _viewByIdRadio = new() { AutoSize = true, Margin = new Padding(3, 7, 3, 3) };
    private readonly Label _filterLabel = new() { AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(3, 7, 3, 3) };
    private readonly ComboBox _typeFilterCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 100, Margin = new Padding(3, 4, 3, 3) };
    private readonly ComboBox _categoryFilterCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120, Margin = new Padding(3, 4, 3, 3) };
    private bool _suppressFilterEvent;
    private readonly TextBox _nameSearchBox = new() { Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(2, 3, 3, 3) };
    private readonly Button _nameSearchClear = new()
    {
        AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlatStyle = FlatStyle.Flat,
        Text = "✕", Margin = new Padding(0, 2, 3, 2), Visible = false, TabStop = false
    };
    /// <summary>How many mods the search found, next to the box as search fields everywhere show it.</summary>
    private readonly Label _nameSearchStatus = new() { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 3, 3, 3) };
    /// <summary>For each mod the search found, the module and accessory names that matched.</summary>
    private Dictionary<string, List<string>> _nameHits = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Color SearchHighlightBack = Color.FromArgb(0xFF, 0xE0, 0x6E);
    private static readonly Color SearchNoteColor = Color.FromArgb(0x5A, 0x5A, 0x5A);
    /// <summary>
    /// Holds the search box as a full-width row on top of the list it filters. It sizes itself to
    /// the text box rather than to a fixed height, which cut the box off at higher DPI.
    /// </summary>
    private readonly TableLayoutPanel _nameSearchBar = new()
    {
        Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        ColumnCount = 4, RowCount = 1, Padding = new Padding(4, 2, 4, 2)
    };
    private readonly Label _nameSearchIcon = new()
    {
        AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 3, 0, 3),
        // U+E721, the magnifier glyph of Windows' own icon font, present on Windows 10 and 11.
        Text = "", Font = new Font("Segoe MDL2 Assets", 11F), ForeColor = SystemColors.GrayText
    };

    // The file page's own search. Two boxes rather than one box remembering two texts: the pages
    // search different things, and a single control carried the other page's term across every
    // time the tab changed.
    private readonly TextBox _fileSearchBox = new() { Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(2, 3, 3, 3) };
    private readonly Button _fileSearchClear = new()
    {
        AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlatStyle = FlatStyle.Flat,
        Text = "✕", Margin = new Padding(0, 2, 3, 2), Visible = false, TabStop = false
    };
    private readonly Label _fileSearchStatus = new() { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 3, 3, 3) };
    private readonly TableLayoutPanel _fileSearchBar = new()
    {
        Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        ColumnCount = 4, RowCount = 1, Padding = new Padding(4, 2, 4, 2), Visible = false
    };
    private readonly Label _fileSearchIcon = new()
    {
        AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 3, 0, 3),
        Text = "", Font = new Font("Segoe MDL2 Assets", 11F), ForeColor = SystemColors.GrayText
    };

    /// <summary>The search controls of whichever page is in front.</summary>
    private TextBox SearchBox => FilesTabActive ? _fileSearchBox : _nameSearchBox;
    private Button SearchClear => FilesTabActive ? _fileSearchClear : _nameSearchClear;
    private Label SearchStatus => FilesTabActive ? _fileSearchStatus : _nameSearchStatus;
    /// <summary>Waits for typing to pause, so the tree is not rebuilt on every keystroke.</summary>
    private readonly System.Windows.Forms.Timer _nameSearchTimer = new() { Interval = 350 };
    /// <summary>Module and accessory names per mod, read after each scan.</summary>
    private Dictionary<string, List<string>> _moduleNames = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Explains the one control whose name cannot say what it does on its own.</summary>
    private readonly ToolTip _tips = new() { AutoPopDelay = 20000, InitialDelay = 400, ReshowDelay = 200 };
    // null means "all". Read only through IsRowVisible.
    private DbIdType? _typeFilter;
    private ModCategory? _categoryFilter;
    private HashSet<string>? _nameFilter;

    // ============ Content area ============
    private readonly SplitContainer _mainSplit = new() { Dock = DockStyle.Fill, Orientation = Orientation.Vertical };
    private readonly SplitContainer _treeSplit = new() { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
    private readonly TreeView _modTree = new() { Dock = DockStyle.Fill, ShowNodeToolTips = true, CheckBoxes = false };
    private readonly Panel _columnHeader = new() { Dock = DockStyle.Top };
    private readonly Panel _detailPanel = new() { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle };
    private readonly FlowLayoutPanel _detailLayout = new()
    {
        Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
        Padding = new Padding(8), AutoSize = false,
        // A file held by two dozen mods does not fit the panel; without this the rest was
        // simply not reachable. WrapContents would answer a long list with a second column.
        AutoScroll = true, WrapContents = false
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
    private readonly Label _detailStats = new() { AutoSize = true };

    // ============ Context menu ============
    private readonly ContextMenuStrip _treeContextMenu = new();

    // ============ State ============
    private readonly ScanEngine _scanEngine = new();
    private readonly RepairEngine _repairEngine = new();
    private ScanResult? _currentResult;
    private Dictionary<string, List<ConflictDetail>>? _conflictMap;
    // Expanding a node in the ID view looked its conflict up by scanning the whole list,
    // so expanding everything cost one pass per node -- 61 million comparisons here.
    private Dictionary<(DbIdType Type, int Id), ConflictItem>? _conflictById;
    private string _inventoryPath = string.Empty;
    private UiLanguage _currentLang = UiLanguage.EnUs;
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
    // Rows of the vanilla-copy warning, in the order they were put on the tree, so a node's
    // tag only has to carry its index.
    private List<VanillaReplacement> _vanillaRows = new();
    private List<FileOverlap> _overlapRows = new();
    private List<IGrouping<string, MissingFile>> _missingRows = new();
    private List<IGrouping<string, MissingFile>> _spriteRows = new();
    private List<IGrouping<string, ModuleChainBreak>> _chainRows = new();
    private List<IGrouping<string, SpriteSetMismatch>> _mismatchRows = new();
    /// <summary>File rows under one folder of one mod's losses, for the node that stands for it.</summary>
    private readonly List<List<int>> _overlapModSets = new();
    /// <summary>
    /// The two numbers a row of the file page puts in the columns: how many files it stands for,
    /// and how many different versions of one file there are. A row fills the one that applies to
    /// it and leaves the other blank, so both columns mean one thing all the way down.
    /// </summary>
    private readonly Dictionary<TreeNode, (int? Files, int? Mods, int? Versions)> _fileRowNumbers = new();

    /// <summary>Per mod: the overlaps where its file is the one the loader passes over.</summary>
    private readonly List<(string Mod, List<(int Overlap, string Winner)> Files)> _overlapLosses = new();

    /// <summary>
    /// Per mod, under 按Mod: the overlaps listed under it in 已由 … 拆开 or 无内容损失. Both
    /// headings hold a mod's own files under the mod, and the rows share one tag.
    /// </summary>
    private readonly List<(string Mod, List<int> Files)> _overlapModFiles = new();

    /// <summary>The mods ⚠ 重复游戏本体数据的数据库 lists under 按Mod, in the order shown.</summary>
    private readonly List<string> _vanillaMods = new();

    /// <summary>
    /// Every row put directly under a heading of the file page, with what it stands for. See
    /// FileLayoutCheck: a row missing from here was put there without saying, and is reported.
    /// </summary>
    private readonly Dictionary<TreeNode, FileRowKind> _firstLevelRows = new();

    /// <summary>The one way a section puts a row directly under one of its headings.</summary>
    private void AddFirstLevelRow(TreeNode heading, TreeNode row, FileRowKind kind)
    {
        _firstLevelRows[row] = kind;
        heading.Nodes.Add(row);
    }

    /// <summary>
    /// Say in the log, as an error, every heading whose rows are not what the arrangement asked
    /// for. It runs after every rebuild of the page, so a section that lays its rows out its own
    /// way shows up the first time the page is opened rather than when the user spots it.
    /// </summary>
    private void CheckFileLayout(FileRowArrangement arrangement)
    {
        var expected = arrangement == FileRowArrangement.ByMod ? FileRowKind.Mod : FileRowKind.File;
        IEnumerable<(string Row, FileRowKind? Kind)> Under(TreeNode heading) =>
            heading.Nodes.Cast<TreeNode>()
                .SelectMany(n => (n.Tag as string) == TagFileSection ? n.Nodes.Cast<TreeNode>() : new[] { n })
                .Where(n => (n.Tag as string) != TagPlaceholder)
                .Select(n => (n.Text, _firstLevelRows.TryGetValue(n, out var k) ? k : (FileRowKind?)null));
        var headings = _modTree.Nodes.Cast<TreeNode>().Select(h => (h.Text, Under(h)));
        foreach (var where in FileLayoutCheck.Violations(headings, expected))
            AppendLog(expected == FileRowKind.Mod
                ? $"[ERROR] [LAYOUT] 选的是按Mod，{where}却不是 mod"
                : $"[ERROR] [LAYOUT] 选的是按文件，{where}却不是文件");
    }

    /// <summary>Mod list ordering; index matches the entries of _sortCombo.</summary>
    private enum SortMode
    {
        Name = 0,
        ConflictIdCount = 1,
        OpponentModCount = 2,
        ReleaseDateNewest = 3,
        ReleaseDateOldest = 4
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
        public int[] TypeCounts = new int[Enum.GetValues<DbIdType>().Length];    // indexed by (int)IdTypes.ColumnOf(type)
        public bool Ignored;
    }

    // Tag helpers
    private static string[] ParseNodeTag(TreeNode node) =>
        (node.Tag as string)?.Split('|') ?? Array.Empty<string>();
    /// <summary>
    /// The mods marked "do not touch". Empty until a scan has run, which is also when the
    /// set comes back from disk.
    /// </summary>
    private HashSet<string> ProtectedMods =>
        _currentResult?.Inventory.ProtectedMods ?? _emptyProtected;
    private static readonly HashSet<string> _emptyProtected = new(StringComparer.OrdinalIgnoreCase);

    private bool IsProtected(string modName) => ProtectedMods.Contains(modName);

    // ---- Row markers ----------------------------------------------------------------
    // Four different things can be true of a mod at once, and spelling each of them as one
    // more pair of brackets makes a row that has to be read word by word. Colour carries the
    // difference instead, and protection -- the one the user sets by hand -- is a filled chip
    // so it stands apart from the three that are merely observed.

    /// <summary>
    /// A fixed-width face for paths and numbers. Rows do not use it yet: the tree measures a row
    /// with the control's own font, so a wider face on a node clips its own text. It is here for
    /// the number columns, which are drawn by hand and can pick their own font.
    /// </summary>
    private Font? _monoFont;

    private Font MonoFont => _monoFont ??= new Font(
        new[] { "Consolas", "Courier New" }.Select(n => new FontFamily(n))
            .FirstOrDefault(f => f != null) ?? FontFamily.GenericMonospace,
        Font.Size, FontStyle.Regular);

    /// <summary>Per-node colouring, built where the node is. Cleared with the tree.</summary>
    private readonly Dictionary<TreeNode, List<RowSegment>> _rowSegments = new();

    private static readonly Color TagCategoryColor = Color.FromArgb(0x2E, 0x5F, 0x8A);
    private static readonly Color TagDisabledColor = Color.FromArgb(0x80, 0x80, 0x80);
    private static readonly Color TagIgnoredColor = Color.FromArgb(0xA0, 0x45, 0x2A);
    private static readonly Color TagProtectedBack = Color.FromArgb(0x1B, 0x6E, 0x2F);

    /// <summary>
    /// "&lt;markers&gt; &lt;mod name&gt;" as coloured pieces. The name itself goes grey when the game
    /// would not load the mod, which is the same signal a disabled mod row already carries.
    /// </summary>
    private List<RowSegment> ModSegments(string modName, DbIdType? type = null, int id = 0)
    {
        var segments = new List<RowSegment>();

        var category = CategoryOf(modName);
        if (category != ModCategory.Unknown)
            segments.Add(new RowSegment($"[{L.T(_currentLang, "Cat_" + category)}] ", TagCategoryColor));

        var disabled = _disabledMods.Contains(modName);
        if (disabled)
            segments.Add(new RowSegment(L.T(_currentLang, "DisabledTag") + " ", TagDisabledColor));

        if (IsProtected(modName))
        {
            segments.Add(new RowSegment(L.T(_currentLang, "ProtectedTag"), null, Chip: true));
            segments.Add(new RowSegment(" ", null));
        }

        if (type != null && GateOf(type.Value, id) == ModRelationGate.AwaitingReview)
            segments.Add(new RowSegment(L.T(_currentLang, "AwaitingReviewTag") + " ", TagDisabledColor));

        var ignoredSet = _currentResult?.Inventory.IgnoredConflicts;
        if (ignoredSet != null
            && (ignoredSet.Contains(IgnoredModKey(modName))
                || (type != null && ignoredSet.Contains(IgnoredConflictKey(modName, type.Value.ToString(), id)))))
            segments.Add(new RowSegment(L.T(_currentLang, "IgnoredTag") + " ", TagIgnoredColor));

        segments.AddRange(HighlightSearch(modName, disabled ? TagDisabledColor : null));

        // A side that declares the number but ships nothing for it loses nothing by losing the
        // number -- see ConflictParty.ShipsNamedFile.
        if (type != null && PartyOf(modName, type.Value, id) is { ShipsNamedFile: false } empty)
            segments.Add(new RowSegment("  " + ShipsNothingNote(empty), Color.Gray));

        return segments;
    }

    /// <summary>
    /// What to say about a side that does not ship the file its entry names. The two cases read
    /// differently and are fixed differently: a file another enabled mod provides is in the game,
    /// so only the number is in dispute; a file nobody provides is a record pointing at nothing,
    /// which is also listed under the file page's missing-entry section.
    /// </summary>
    private string ShipsNothingNote(ConflictParty party)
    {
        if (party.NamedFileFrom.Count == 0)
            return string.Format(L.T(_currentLang, "ShipsNothingNobodyDoes"), party.NamedFile);

        var from = party.NamedFileFrom.Count <= 2
            ? string.Join("、", party.NamedFileFrom)
            : $"{party.NamedFileFrom[0]} " + string.Format(L.T(_currentLang, "AndNMoreMods"),
                                                           party.NamedFileFrom.Count - 1);
        return string.Format(L.T(_currentLang, "ShipsNothingOtherDoes"), party.NamedFile, from);
    }

    /// <summary>This mod's side of the conflict on this ID, or null.</summary>
    private ConflictParty? PartyOf(string modName, DbIdType type, int id) =>
        _conflictById != null && _conflictById.TryGetValue((type, id), out var conflict)
            ? conflict.Parties.FirstOrDefault(
                  p => string.Equals(p.ModName, modName, StringComparison.OrdinalIgnoreCase))
            : null;

    private static string SegmentText(IEnumerable<RowSegment> segments) =>
        string.Concat(segments.Select(s => s.Text));

    private static string IgnoredModKey(string modName) => $"Mod|{modName}|*";
    private static string IgnoredConflictKey(string modName, string type, int id) => $"Conflict|{modName}|{type}|{id}";

    /// <summary>
    /// How a conflict reads on a row. A number for the kinds the game numbers; the name itself for
    /// an object set name clash, whose Id is only an index into this scan and would mean nothing
    /// to anyone reading it.
    /// </summary>
    private static string ConflictLabel(DbIdType type, int id, string? name) =>
        IdTypes.IsKeyedByName(type) && !string.IsNullOrEmpty(name)
            // "ObjectSetName MIKITM6350", not "ObjectSetName #12": the name is what clashes, and
            // the number would only be this scan's row order. Written "ObjectSet" for a while,
            // which read as the wrong kind of clash to anyone who had filtered to this one.
            ? $"{IdTypes.Label(type)} {name}"
            : $"{IdTypes.Label(type)} #{id}";

    /// <summary>Selection key for a conflict node, or null if the tag is not a conflict.</summary>
    private static (string, DbIdType, int)? ConflictKeyOf(TreeNode node)
    {
        var t = ParseNodeTag(node);
        if (t.Length < 4 || t[0] != TagConflict) return null;
        if (!Enum.TryParse<DbIdType>(t[2], out var type)) return null;
        if (!int.TryParse(t[3], out var id)) return null;
        return (t[1], type, id);
    }

    /// <summary>
    /// What may be done about this clash, given what the user has settled about the mods in it.
    /// Cached per number: the answer is the same for every row of one clash and is asked for on
    /// every repaint. Cleared by a scan and by a decision in the review window.
    /// </summary>
    private ModRelationGate GateOf(DbIdType type, int id)
    {
        if (_gateCache.TryGetValue((type, id), out var cached)) return cached;

        var gate = ModRelationGate.Free;
        if (_currentResult is { ModRelations.Count: > 0 }
            && _conflictById != null && _conflictById.TryGetValue((type, id), out var conflict))
        {
            var mods = conflict.Parties
                .Select(party => party.ModName)
                .Where(mod => !string.Equals(mod, ScanEngine.BaseGameName, StringComparison.Ordinal))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            gate = ModRelation.GateFor(_currentResult.ModRelations, mods);
        }
        return _gateCache[(type, id)] = gate;
    }

    /// <summary>Whether the clash on this number is free of the review window's hold.</summary>
    private bool CanTick(DbIdType type, int id) => GateOf(type, id) == ModRelationGate.Free;

    /// <summary>
    /// Whether this asker may tick this row. TickBoard asks it on every Add, and there is no
    /// other way to tick a row, so the row's own box, Space, select-all, invert, smart select
    /// and "move every other mod" cannot answer differently. The facts are the window's; the
    /// rule that weighs them is TickRules.GateFor.
    /// </summary>
    private TickGate TickGateFor((string ModName, DbIdType Type, int Id) key, TickSource source) =>
        TickRules.GateFor(
            isBaseGame: string.Equals(key.ModName, ScanEngine.BaseGameName, StringComparison.Ordinal),
            awaitingReview: !CanTick(key.Type, key.Id),
            ignored: IsIgnored(key.ModName, key.Type, key.Id),
            isProtected: IsProtected(key.ModName),
            visible: IsRowVisible(key.ModName, key.Type, key.Id),
            source);

    /// <summary>The image a conflict row shows: ticked, untouched, or locked pending review.</summary>
    private int StateImageFor(TreeNode node)
    {
        var key = ConflictKeyOf(node);
        if (key == null) return StateUnchecked;
        if (!CanTick(key.Value.Item2, key.Value.Item3)) return StateLocked;
        return _ticks.Contains(key.Value) ? StateChecked : StateUnchecked;
    }

    /// <summary>Check if a conflict node's key is in the checked set.</summary>
    private bool IsKeyChecked(TreeNode node)
    {
        var key = ConflictKeyOf(node);
        return key != null && _ticks.Contains(key.Value);
    }

    public MainForm()
    {
        _ticks = new TickBoard(TickGateFor);
        StartPosition = FormStartPosition.CenterScreen;
        WindowState = FormWindowState.Normal;
        Text = L.T(_currentLang, "AppTitle");
        Width = 1200; Height = 800;
        MinimumSize = new Size(900, 600);
        // Follows the system UI font, so it scales with DPI and has CJK glyphs
        Font = SystemFonts.MessageBoxFont ?? Font;

        // ============ Top toolbar ============
        // Where the mods are, what a scan reads, and the entries that do not depend on a scan.
        // The two check boxes live here because changing either starts a new scan.
        // Left to right on the left is the order of work: pick the folder, scan, set what the
        // scan counts. The right holds what you reach for afterwards, and the language. They used
        // to be one wrapping row, which left the whole right half empty and pushed the language
        // box onto a second line.
        _toolbarLeft.Controls.Add(_pathLabel);
        _toolbarLeft.Controls.Add(_modsPathTextBox);
        _toolbarLeft.Controls.Add(_selectButton);
        _toolbarLeft.Controls.Add(_scanButton);
        _toolbarLeft.Controls.Add(Separator());
        _toolbarLeft.Controls.Add(_includeDisabledCheck);
        _toolbarLeft.Controls.Add(_hideVanillaCopiesCheck);

        _toolbarRight.Controls.Add(_relationButton);
        _toolbarRight.Controls.Add(Separator());
        _toolbarRight.Controls.Add(_reportButton);
        _toolbarRight.Controls.Add(_reportFileLink);
        _toolbarRight.Controls.Add(_restoreBackupsButton);
        _toolbarRight.Controls.Add(Separator());
        _toolbarRight.Controls.Add(_logToggleButton);
        _toolbarRight.Controls.Add(_langLabel);
        _toolbarRight.Controls.Add(_langCombo);

        // Two columns, not three: the left one takes whatever is left over after the right one
        // has had its width, so the right one is never the part that goes missing.
        _toolbar.ColumnCount = 2;
        _toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        _toolbar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _toolbar.Controls.Add(_toolbarLeft, 0, 0);
        _toolbar.Controls.Add(_toolbarRight, 1, 0);
        _toolbar.Resize += (_, _) => AdjustToolbarForWidth("Resize");

        // ============ Progress panel ============
        _progressPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        _progressPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _progressPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _progressPanel.Controls.Add(_progressBar, 0, 0);
        _progressPanel.Controls.Add(_progressLabel, 1, 0);
        _progressPanel.Controls.Add(_stopButton, 2, 0);
        _stopButton.Click += (_, _) => { _stopCancel?.Cancel(); _stopButton.Enabled = false; };

        // ============ Batch toolbar ============
        // What is done to the ticked rows, then what changes which rows are ticked.
        _batchToolbar.Controls.Add(_batchLabel);
        _batchToolbar.Controls.Add(_batchFixButton);
        _batchToolbar.Controls.Add(_batchIgnoreButton);
        _batchToolbar.Controls.Add(_batchRestoreButton);
        _batchToolbar.Controls.Add(Separator());
        _batchToolbar.Controls.Add(_selectAllButton);
        _batchToolbar.Controls.Add(_invertSelectionButton);
        _batchToolbar.Controls.Add(_clearVisibleButton);
        _batchToolbar.Controls.Add(_clearSelectionButton);
        _batchToolbar.Controls.Add(_hiddenTicksLabel);
        _batchToolbar.Controls.Add(_smartSelectButton);

        // ============ View toolbar: everything that only changes what is shown ============
        // Only things that change what the list shows, in three segments: how it is arranged,
        // in what order, and what is left out of it.
        _viewToolbar.Controls.Add(_viewLabel);
        _viewToolbar.Controls.Add(_viewByModRadio);
        _viewToolbar.Controls.Add(_viewByIdRadio);
        _viewToolbar.Controls.Add(Separator());
        _viewToolbar.Controls.Add(_sortLabel);
        _viewToolbar.Controls.Add(_sortCombo);
        _viewToolbar.Controls.Add(Separator());
        _viewToolbar.Controls.Add(_filterLabel);
        _viewToolbar.Controls.Add(_typeFilterCombo);
        _viewToolbar.Controls.Add(_categoryFilterCombo);
        _viewToolbar.Controls.Add(_showIgnoredCheck);
        _viewToolbar.Controls.Add(Separator());
        _viewToolbar.Controls.Add(_expandAllButton);
        _viewToolbar.Controls.Add(_collapseAllButton);

        // The log is worth a third of the window while reading it and nothing the rest of the
        // time, so it starts closed and the task area has the switch.
        _mainSplit.Panel2Collapsed = true;

        // ============ TreeView ============
        _modTree.AfterSelect += ModTree_AfterSelect;
        _modTree.MouseDown += ModTree_MouseDown;
        _modTree.KeyDown += ModTree_KeyDown;
        // A row the whole-library search found is there to be opened, so the two ways of saying
        // "this one" both do it. Everything else on the tree already answers to double-click and
        // Enter in its own way, so only these rows are taken.
        _modTree.NodeMouseDoubleClick += (_, e) => OpenFoundFile(e.Node);
        _modTree.BeforeExpand += ModTree_BeforeExpand;
        // Which row the pointer is on, so a wide row with its numbers far to the right can be
        // followed across without counting lines.
        _modTree.MouseMove += (_, me) =>
        {
            var over = _modTree.GetNodeAt(me.X, me.Y);
            if (ReferenceEquals(over, _hoverNode)) return;
            var before = _hoverNode;
            _hoverNode = over;
            if (before != null) _modTree.Invalidate(before.Bounds with { Width = _modTree.ClientSize.Width });
            if (over != null) _modTree.Invalidate(over.Bounds with { Width = _modTree.ClientSize.Width });
        };
        _modTree.MouseLeave += (_, _) =>
        {
            var before = _hoverNode;
            _hoverNode = null;
            if (before != null) _modTree.Invalidate(before.Bounds with { Width = _modTree.ClientSize.Width });
        };
        _modTree.DrawMode = TreeViewDrawMode.OwnerDrawText;
        _modTree.ItemHeight = Font.Height + 6;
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
        _detailPanel.Controls.Add(_detailLayout);

        // ============ Splits ============
        // Dock space is handed out in reverse order of addition, so the Fill tree
        // goes in first and the Top header then claims its band above it. This is
        // the same order the working log pane uses.
        _treeSplit.Panel1.Controls.Add(_modTree);
        _treeSplit.Panel1.Controls.Add(_batchToolbar);
        _treeSplit.Panel1.Controls.Add(_columnHeader);
        _nameSearchBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _nameSearchBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        _nameSearchBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _nameSearchBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _nameSearchBar.Controls.Add(_nameSearchIcon, 0, 0);
        _nameSearchBar.Controls.Add(_nameSearchBox, 1, 0);
        _nameSearchBar.Controls.Add(_nameSearchClear, 2, 0);
        _nameSearchBar.Controls.Add(_nameSearchStatus, 3, 0);
        _nameSearchClear.FlatAppearance.BorderSize = 0;
        _nameSearchClear.Click += (_, _) => { _nameSearchBox.Clear(); _nameSearchBox.Focus(); };
        _nameSearchIcon.Click += (_, _) => _nameSearchBox.Focus();
        _treeSplit.Panel1.Controls.Add(_nameSearchBar);

        _fileSearchBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _fileSearchBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        _fileSearchBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _fileSearchBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _fileSearchBar.Controls.Add(_fileSearchIcon, 0, 0);
        _fileSearchBar.Controls.Add(_fileSearchBox, 1, 0);
        _fileSearchBar.Controls.Add(_fileSearchClear, 2, 0);
        _fileSearchBar.Controls.Add(_fileSearchStatus, 3, 0);
        _fileSearchClear.FlatAppearance.BorderSize = 0;
        _fileSearchClear.Click += (_, _) => { _fileSearchBox.Clear(); _fileSearchBox.Focus(); };
        _fileSearchIcon.Click += (_, _) => _fileSearchBox.Focus();
        _treeSplit.Panel1.Controls.Add(_fileSearchBar);
        // Added last, so it docks above the column header and sits right on top of the list.
        _treeSplit.Panel1.Controls.Add(_viewToolbar);
        _columnHeader.Paint += ColumnHeader_Paint;
        // The headings are what a list with columns is sorted by, so they behave like buttons:
        // the pointer changes over them and the one under it lights up.
        _columnHeader.MouseClick += ColumnHeader_Click;
        _columnHeader.MouseMove += (_, e) =>
        {
            var over = FilesTabActive ? FileColumnAt(e.X) : -2;
            if (over == _fileHeaderHot) return;
            _fileHeaderHot = over;
            _columnHeader.Cursor = over == -2 ? Cursors.Default : Cursors.Hand;
            _columnHeader.Invalidate();
        };
        _columnHeader.MouseLeave += (_, _) =>
        {
            if (_fileHeaderHot == -2) return;
            _fileHeaderHot = -2;
            _columnHeader.Cursor = Cursors.Default;
            _columnHeader.Invalidate();
        };
        // The rows carry the column strip, so they have to repaint too: invalidating
        // only the header left the numbers drawn at their old x position.
        _modTree.Resize += (_, _) => { _columnHeader.Invalidate(); _modTree.Invalidate(); };
        _treeSplit.Panel2.Controls.Add(_detailPanel);
        // The two pages hold one tree between them: the selected page takes it, so nothing is
        // built twice and the split between list and detail survives a switch.
        _tabs.TabPages.Add(_tabConflicts);
        _tabs.TabPages.Add(_tabFiles);
        // The tab names say what kind of fault; hovering says what the page actually holds.
        _tabs.ShowToolTips = true;
        _tabConflicts.Controls.Add(_treeSplit);
        _tabs.SelectedIndexChanged += Tabs_SelectedIndexChanged;
        _mainSplit.Panel1.Controls.Add(_tabs);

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
        var staleRow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        staleRow.Controls.Add(_staleLabel);
        staleRow.Controls.Add(_staleRescanButton);
        staleRow.Controls.Add(_staleDismissButton);
        _staleBanner.Controls.Add(staleRow);
        _staleRescanButton.Click += (_, _) => { _staleBanner.Visible = false; ScanButton_Click(this, EventArgs.Empty); };
        _staleDismissButton.Click += (_, _) => _staleBanner.Visible = false;
        _staleTimer.Tick += (_, _) => { _staleTimer.Stop(); CheckModsFolderChanged(); };
        Activated += (_, _) => CheckModsFolderChanged();

        _messageStrip.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _messageStrip.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        _messageStrip.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _messageStrip.Controls.Add(_messageLabel, 0, 0);
        _messageStrip.Controls.Add(_messageMore, 2, 0);
        foreach (Control part in new Control[] { _messageStrip, _messageLabel, _messageMore })
            part.Click += (_, _) => { ToggleLog(); _unreadMessages = 0; ShowMessage(null); };

        Controls.Add(_mainSplit);
        Controls.Add(_messageStrip);
        Controls.Add(_staleBanner);
        Controls.Add(_progressPanel);
        Controls.Add(_toolbar);

        // ============ Events ============
        _selectButton.Click += SelectButton_Click;
        _scanButton.Click += ScanButton_Click;
        _reportButton.Click += ReportButton_Click;
        _reportFileLink.LinkClicked += (_, _) => OpenReport();
        _langCombo.SelectedIndexChanged += LangCombo_SelectedIndexChanged;
        _includeDisabledCheck.CheckedChanged += IncludeDisabledCheck_Changed;
        _showIgnoredCheck.CheckedChanged += ShowIgnoredCheck_Changed;
        _hideVanillaCopiesCheck.CheckedChanged += HideVanillaCopiesCheck_Changed;
        _relationButton.Click += (_, _) => OpenRelationReview();
        _selectAllButton.Click += SelectAllButton_Click;
        _clearVisibleButton.Click += ClearVisibleButton_Click;
        _invertSelectionButton.Click += InvertSelectionButton_Click;
        _clearSelectionButton.Click += ClearSelectionButton_Click;
        _smartSelectButton.Click += SmartSelectButton_Click;
        _restoreBackupsButton.Click += RestoreBackupsButton_Click;
        _batchFixButton.Click += BatchFixButton_Click;
        _batchIgnoreButton.Click += BatchIgnoreButton_Click;
        _batchRestoreButton.Click += BatchRestoreButton_Click;
        _expandAllButton.Click += ExpandAllButton_Click;
        _collapseAllButton.Click += CollapseAllButton_Click;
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
        _typeFilterCombo.SelectedIndexChanged += FilterCombo_SelectedIndexChanged;
        _categoryFilterCombo.SelectedIndexChanged += FilterCombo_SelectedIndexChanged;
        foreach (var (box, clear) in new[] { (_nameSearchBox, _nameSearchClear), (_fileSearchBox, _fileSearchClear) })
        {
            var typed = box;
            var button = clear;
            typed.TextChanged += (_, _) =>
            {
                button.Visible = typed.TextLength > 0;
                _nameSearchTimer.Stop();
                _nameSearchTimer.Start();
            };
        }
        _nameSearchTimer.Tick += (_, _) => { _nameSearchTimer.Stop(); ApplyNameSearch(); };
        _fileSearchBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Escape) return;
            _fileSearchBox.Clear();
            e.SuppressKeyPress = true;
        };
        _nameSearchBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Escape) return;
            _nameSearchBox.Clear();
            e.SuppressKeyPress = true;
        };
        _viewByModRadio.CheckedChanged += ViewRadio_CheckedChanged;
        _logToggleButton.Click += (_, _) => ToggleLog();

        // The repair engine rewrites models inside archives; say so while it happens.
        _repairEngine.Log = AppendLog;

        _logTimer.Tick += (_, _) => { FlushLog(); };
        _logTimer.Start();

        UpdateUILanguage();

        // For checking the layout from a screenshot: DIVASCANNER_UI_PREVIEW=busy shows what the
        // window looks like while a restore or batch repair runs, without running one.
        // DIVASCANNER_UI_PREVIEW=scan starts a real scan as soon as the window is up, so a
        // screenshot shows the list with the mods folder's own results in it.
        // DIVASCANNER_UI_PREVIEW=restore opens the restore window straight away. It reads the
        // backups off the mods folder and needs no scan, so the window can be photographed in
        // seconds rather than after the six minutes a full scan takes.
        if (Environment.GetEnvironmentVariable("DIVASCANNER_UI_PREVIEW") == "restore")
            Shown += (_, _) => RestoreBackupsButton_Click(this, EventArgs.Empty);

        if (Environment.GetEnvironmentVariable("DIVASCANNER_UI_PREVIEW") == "scan")
            Shown += (_, _) =>
            {
                // The file findings live on their own page now, so the preview switches to it.
                // DIVASCANNER_UI_FIND=<text> keeps the conflict page instead and searches for
                // that text, which is how a row deep in a large list gets captured.
                // The two pages share one search box, so FILEFIND is the same thing typed
                // while the file page is in front.
                var fileFind = Environment.GetEnvironmentVariable("DIVASCANNER_UI_FILEFIND");
                var find = Environment.GetEnvironmentVariable("DIVASCANNER_UI_FIND") ?? fileFind;
                // With nothing else asked for, the preview stays on the conflict page, where the
                // tool opens by itself. This is also how the tool is started for the user to look
                // at, and landing on the file page had them asking twice why it no longer opened
                // where it should. FILEFIND names the file page; so do ARRANGE and ROW when no
                // conflict-page search is given.
                var onFilePage = !string.IsNullOrEmpty(fileFind)
                    || (string.IsNullOrEmpty(find)
                        && (Environment.GetEnvironmentVariable("DIVASCANNER_UI_ARRANGE") != null
                            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DIVASCANNER_UI_ROW"))));
                _tabs.SelectedTab = onFilePage ? _tabFiles : _tabConflicts;
                if (Environment.GetEnvironmentVariable("DIVASCANNER_UI_ARRANGE") == "byfile")
                {
                    _fileByFileArrangement = true;
                    _viewByIdRadio.Checked = true;
                }
                ScanButton_Click(this, EventArgs.Empty);
                // Open the file-overlap section once the scan has filled the tree, so a
                // screenshot shows its rows rather than a closed heading.
                var open = new System.Windows.Forms.Timer { Interval = 1000 };
                open.Tick += (_, _) =>
                {
                    if (!string.IsNullOrEmpty(find))
                    {
                        if (_currentResult == null) return;
                        open.Stop();
                        // DIVASCANNER_UI_SMART=1 ticks what smart select would first, which is
                        // the state the search then has to leave alone.
                        if (Environment.GetEnvironmentVariable("DIVASCANNER_UI_SMART") == "1")
                            SmartSelectButton_Click(this, EventArgs.Empty);
                        SearchBox.Text = find;
                        ApplyNameSearch();
                        // The search rebuilds the tree, so the rows to photograph exist only
                        // after it has: expanding in the same tick expands nodes it then drops.
                        var show = new System.Windows.Forms.Timer { Interval = 2500 };
                        show.Tick += (_, _) =>
                        {
                            show.Stop();
                            // Children are built on expand, so each level is opened in turn.
                            foreach (TreeNode top in _modTree.Nodes)
                            {
                                top.Expand();
                                foreach (TreeNode kid in top.Nodes)
                                {
                                    kid.Expand();
                                    foreach (TreeNode grandchild in kid.Nodes) grandchild.Expand();
                                }
                            }
                            // Land on the row DIVASCANNER_UI_ROW names, so a screenshot shows a
                            // section further down the page rather than whatever happens to be on
                            // top. The value is a node tag prefix, such as SprSetMod.
                            var wantRow = Environment.GetEnvironmentVariable("DIVASCANNER_UI_ROW");
                            TreeNode? Find(TreeNodeCollection nodes)
                            {
                                foreach (TreeNode one in nodes)
                                {
                                    if ((one.Tag as string)?.StartsWith(wantRow!, StringComparison.Ordinal) == true)
                                        return one;
                                    if (Find(one.Nodes) is { } deeper) return deeper;
                                }
                                return null;
                            }
                            var land = string.IsNullOrEmpty(wantRow) ? null : Find(_modTree.Nodes);
                            if (land != null)
                            {
                                land.EnsureVisible();
                                _modTree.SelectedNode = land;
                            }
                            else if (_modTree.Nodes.Count > 0) _modTree.SelectedNode = _modTree.Nodes[0];
                        };
                        show.Start();
                        return;
                    }
                    // DIVASCANNER_UI_RELATION=1 opens the review window on a pair whose two
                    // sides publish a module under the same name, which is the row the buttons
                    // there read differently on.
                    var wantRelation = Environment.GetEnvironmentVariable("DIVASCANNER_UI_RELATION");
                    if (!string.IsNullOrEmpty(wantRelation))
                    {
                        if (_currentResult == null) return;
                        open.Stop();
                        OpenRelationReview();
                        // Anything but "1" names the pair to land on.
                        if (wantRelation != "1") _relationForm?.SelectMatching(wantRelation);
                        // DIVASCANNER_UI_TELLAPART=1 opens the rename dialog on that pair, which
                        // is the only way to photograph it.
                        if (Environment.GetEnvironmentVariable("DIVASCANNER_UI_TELLAPART") is "1" or "lang"
                            && _currentResult.ModRelations.FirstOrDefault(x =>
                                   x.ModA.Contains(wantRelation, StringComparison.OrdinalIgnoreCase)
                                   || x.ModB.Contains(wantRelation, StringComparison.OrdinalIgnoreCase)) is { } pair)
                            BeginInvoke(new Action(() => TellModulesApart(pair)));
                        return;
                    }

                    // DIVASCANNER_UI_SWITCHVIEWS=1 flips the conflict page between its two
                    // arrangements, four times with no row selected and four times with one, so
                    // the log says what a selected row costs a rebuild. For measuring only.
                    if (Environment.GetEnvironmentVariable("DIVASCANNER_UI_SWITCHVIEWS") == "1")
                    {
                        if (_currentResult == null || _modTree.Nodes.Count == 0) return;
                        open.Stop();
                        _tabs.SelectedTab = _tabConflicts;
                        foreach (var select in new[] { false, true })
                            foreach (var byId in new[] { true, false, true, false })
                            {
                                _modTree.SelectedNode = select
                                    ? _modTree.Nodes[Math.Min(50, _modTree.Nodes.Count - 1)] : null;
                                if (byId) _viewByIdRadio.Checked = true; else _viewByModRadio.Checked = true;
                                Application.DoEvents();
                            }
                        AppendLog("[PREVIEW] 视图切换测量结束");
                        return;
                    }

                    // DIVASCANNER_UI_ROW works here too. It used to be read only on the branch a
                    // search term takes, so asking for a section further down the page without
                    // also searching landed on the file-overlap section and said nothing about it.
                    var wantRow = Environment.GetEnvironmentVariable("DIVASCANNER_UI_ROW");
                    if (!string.IsNullOrEmpty(wantRow))
                    {
                        // The scan hands back its result before the tree is drawn from it, so
                        // waiting on the result alone lands on a tree that has no rows yet.
                        if (_currentResult == null || _modTree.Nodes.Count == 0) return;
                        TreeNode? Land(TreeNodeCollection nodes)
                        {
                            foreach (TreeNode one in nodes)
                            {
                                if ((one.Tag as string)?.StartsWith(wantRow, StringComparison.Ordinal) == true)
                                    return one;
                                if (Land(one.Nodes) is { } deeper) return deeper;
                            }
                            return null;
                        }
                        // A section with no rows in this library has no node to land on. Say so
                        // and stop, rather than retrying every second and photographing the top
                        // of the page as though that were the section asked for.
                        open.Stop();
                        if (Land(_modTree.Nodes) is not { } landed)
                        {
                            AppendLog($"[PREVIEW] 树上没有以 {wantRow} 开头的行，停在页面顶部");
                            return;
                        }
                        landed.Expand();
                        foreach (TreeNode kid in landed.Nodes) kid.Expand();
                        // Opening rows pushes the one asked for off the top, so it is brought
                        // back into view after they are open rather than before.
                        landed.EnsureVisible();
                        _modTree.SelectedNode = landed;
                        // DIVASCANNER_UI_TREEMENU=1 opens the row's right-click menu where the
                        // landing stopped, so a screenshot shows what that row actually offers.
                        // Twice now a row was reported as having no menu at all and there was no
                        // way to photograph it. DIVASCANNER_UI_TREEMENU=child opens it on the
                        // first row underneath instead, which is where the entries sit.
                        var wantMenu = Environment.GetEnvironmentVariable("DIVASCANNER_UI_TREEMENU");
                        if (!string.IsNullOrEmpty(wantMenu))
                        {
                            var on = wantMenu == "child" && landed.Nodes.Count > 0 ? landed.Nodes[0] : landed;
                            _modTree.SelectedNode = on;
                            var spot = on.Bounds;
                            BeginInvoke(new Action(() =>
                                _treeContextMenu.Show(_modTree, new Point(spot.Left + 40, spot.Bottom))));
                        }
                        return;
                    }

                    // The file-overlap section is on the file page. On the conflict page there is
                    // nothing to open, and waiting for it would tick every second for good.
                    if (!onFilePage)
                    {
                        if (_currentResult != null) open.Stop();
                        return;
                    }
                    var node = _modTree.Nodes.Cast<TreeNode>()
                        .FirstOrDefault(t => (t.Tag as string)?.StartsWith(TagOverlapRoot) == true);
                    if (node == null || node.Nodes.Count == 0) return;
                    open.Stop();
                    node.Expand();
                    node.Nodes[0].Expand();
                    _modTree.SelectedNode = node.Nodes[0];
                };
                open.Start();
            };

        if (Environment.GetEnvironmentVariable("DIVASCANNER_UI_PREVIEW") == "busy")
            Shown += (_, _) =>
            {
                _stopButton.Text = L.T(_currentLang, "StopWork");
                _stopButton.Visible = true;
                _progressBar.Maximum = 237;
                _progressBar.Value = 23;
                _progressLabel.Text = string.Format(L.T(_currentLang, "RestoreProgress"), 23, 237);
            };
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
        // The mods folder only comes back here, and the report lives inside it, so the link to it
        // can only be worked out now -- the pass in the constructor had nothing to point at.
        UpdateReportLink();
        MeasureToolbar("Measure:OnLoad");
        ApplySplitterLayout();
        ApplyDetailLabelWidth();

        // Initialize strikeout font for ignored rows
        _strikeoutFont = new Font(_modTree.Font, FontStyle.Strikeout);

        // Ensure column header is visible with proper background
        _columnHeader.BackColor = SystemColors.Control;
        // Match the log pane's header, which auto-sizes to its buttons and so already
        // follows the display scaling. A fixed height left this bar too short to read.
        // Its own text decides its height. It used to follow the log's header so the two lined
        // up; once the log could be closed, that header wrapped its buttons into a tall stack
        // and dragged the column titles down with it.
        _columnHeader.Height = Font.Height + 10;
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
        var width = _detailPanel.ClientSize.Width - 24 - SystemInformation.VerticalScrollBarWidth;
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

    private async void ScanButton_Click(object? sender, EventArgs e) => await RunScanAsync();

    /// <summary>
    /// One scan at a time, and awaitable so whoever asks for one can wait for it to finish.
    ///
    /// A batch repair asks for a rescan when it is done. As an async void handler that returned at
    /// its first await, the repair's own finally then put the buttons back while the scan was only
    /// just starting -- the window looked idle, inviting a second scan on top of the first.
    /// </summary>
    private async Task RunScanAsync()
    {
        if (_scanRunning) { AppendLog("[SCAN] 已经在扫描了，忽略这次请求"); return; }

        if (string.IsNullOrWhiteSpace(_modsPathTextBox.Text) || !Directory.Exists(_modsPathTextBox.Text))
        {
            MessageBox.Show(this, L.T(_currentLang, "InvalidFolder"));
            return;
        }

        // A pending ignore-list save must land before rescanning: the scan reads the
        // ignore set back from disk, and would otherwise revert unsaved changes.
        try { await _pendingSave; } catch { }

        _scanRunning = true;
        SetBusy(true, L.T(_currentLang, "Scanning"));
        _modTree.Nodes.Clear();
        _ticks.Clear();
        _gateCache.Clear();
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
        _conflictById = null;
        _rowStats.Clear();
        _selectedRows.Clear();
        _anchorRow = null;

        try
        {
            var includeDisabled = _includeDisabledCheck.Checked;
            var hideVanillaCopies = _hideVanillaCopiesCheck.Checked;

            // The conflict map is O(N^2), so it is built off the UI thread together with the scan
            var result = await TimedAsync("Scan", () => Task.Run(() =>
                _scanEngine.Scan(_modsPathTextBox.Text, ScanLog, UpdateProgress, null, includeDisabled, hideVanillaCopies)));
            var map = await TimedAsync("BuildConflictMap", () => Task.Run(() => result.BuildConflictMap()));

            _currentResult = result;
            _conflictMap = map;
            // Renaming a contested object set has to land on a name nobody holds; the names now
            // travel with each repair call instead of being left on the engine.
            _conflictById = result.Conflicts.ToDictionary(c => (c.Type, c.Id));
            _inventoryPath = Path.Combine(_modsPathTextBox.Text, "mod_inventory.json");
            RebuildDisabledMods();

            var modsRoot = _modsPathTextBox.Text;
            _moduleNames = await TimedAsync("ModuleNames", () => Task.Run(() => TableIndex.NamesByMod(modsRoot, ScanLog)));
            _nameFilter = MatchNameSearch(SearchBox.Text);
            UpdateNameSearchStatus();

            _progressLabel.Text = L.T(_currentLang, "BuildingTree");
            Timed("PopulateConflictTree", PopulateConflictTree);
            _progressBar.Style = ProgressBarStyle.Continuous;
            _progressBar.Value = _progressBar.Maximum;
            if (_disabledMods.Count > 0)
                _progressLabel.Text = string.Format(L.T(_currentLang, "ScanDoneWithDisabled"), result.Conflicts.Count, _disabledMods.Count);
            else
                _progressLabel.Text = string.Format(L.T(_currentLang, "ScanDoneStatus"), result.Conflicts.Count);
            UpdateTabCounts();
            UpdateRelationButton();
            SnapshotModsFolder();
            WatchModsFolder();
            AppendLog($"[DONE] 扫描完成，冲突数: {result.Conflicts.Count}");
            // Sounded before anything that waits for an answer. Behind the prompt below -- which is
            // modal -- it only sounded once that was closed, long after the scan had finished.
            Chime.ScanFinished();
            ShowFillPicturesPrompt();
            ReportChainAfterRestore(result);
            // Settling these first is what makes the conflict list below trustworthy: two versions
            // of one mod clash on numbers that must not be moved apart.
            if (RelationReviewForm.Pending(result.ModRelations) > 0) OpenRelationReview();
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
            _scanRunning = false;
            SetBusy(false);
            FlushLog();
        }
    }

    private string ReportPath() => Path.Combine(_modsPathTextBox.Text, "mod_id_report.txt");

    /// <summary>
    /// Fit both halves of the toolbar into the window it actually has.
    ///
    /// Everything is measured rather than guessed at a pixel width, because the same window is a
    /// different number of pixels on a different display scaling. What gives, in order, is where
    /// the report file is (the button beside it still says so) and then the word "language" (the
    /// box under it reads as one by itself). The buttons never go.
    ///
    /// Then the left half is capped at whatever is left over. It sizes itself to its contents and
    /// so ignores its anchors; uncapped it grew past its own column and drew over the right half.
    /// </summary>
    /// <summary>
    /// Give each half of the toolbar a width to wrap inside, so neither can grow past its own
    /// column and draw over the other. Nothing is ever hidden: what does not fit on a row goes on
    /// the next one, on the right exactly as on the left.
    ///
    /// When both halves fit side by side, each takes what it needs. When they do not, the space
    /// is split in proportion to what each asked for, rather than the right half taking all it
    /// wants and the left half living on the remainder -- that left the path row alone on the
    /// first line and pushed the two check boxes onto a third and a fourth.
    ///
    /// The path box gives way first. It is the one control here that can be narrower without
    /// anything becoming unreachable, and keeping it at its full width is what made the main row
    /// -- path, choose, scan -- break across two lines in the first place.
    ///
    /// Everything is measured rather than judged by pixel width, because the same window is a
    /// different number of pixels at a different display scaling.
    /// </summary>
    /// <param name="why">
    /// What set this off, for the trace. Every fault this bar has had came from a pass running at
    /// a moment nobody had thought about, and the width alone never said which pass it was.
    /// </param>
    private void AdjustToolbarForWidth(string why)
    {
        // Nothing can be measured before the window exists, and re-entering during a layout pass
        // leaves the bar half sized.
        if (_adjustingToolbar || !IsHandleCreated) return;
        _adjustingToolbar = true;
        try
        {
            var total = _toolbar.ClientSize.Width - _toolbar.Padding.Horizontal;
            if (total <= 0) return;

            // What the left half needs for its main row: the label, a narrow path box and the two
            // buttons. Below this it wraps however the space is divided.
            var mainRow = _pathLabel.PreferredSize.Width + PathBoxNarrow
                          + _selectButton.PreferredSize.Width + _scanButton.PreferredSize.Width + 40;

            int leftRoom, rightRoom;
            if (_leftNaturalWidth + _rightNaturalWidth + 12 <= total)
            {
                leftRoom = _leftNaturalWidth;
                rightRoom = _rightNaturalWidth;
            }
            else
            {
                var share = _leftNaturalWidth + _rightNaturalWidth;
                rightRoom = share > 0 ? (total - 12) * _rightNaturalWidth / share : total / 2;
                rightRoom = Math.Min(rightRoom, Math.Max(0, total - mainRow - 12));
                leftRoom = Math.Max(mainRow, total - rightRoom - 12);
            }

            // Wide when there is room for it, narrow when the main row would otherwise break.
            var beside = _pathLabel.PreferredSize.Width + _selectButton.PreferredSize.Width
                         + _scanButton.PreferredSize.Width + 40;
            var wanted = Math.Clamp(leftRoom - beside, PathBoxNarrow, PathBoxWide);
            if (_modsPathTextBox.Width != wanted) _modsPathTextBox.Width = wanted;

            // Pinned to exactly that width, minimum and maximum together, rather than merely
            // capped. Sitting in a column that sizes itself to its contents, a wrapping panel left
            // free to choose picks its narrowest shape -- one button per row -- however much room
            // the window has. Given a width it has no choice but to fill, it wraps inside it, and
            // AutoSize still works out how many rows tall that comes to.
            _toolbarRight.MinimumSize = new Size(rightRoom, 0);
            _toolbarRight.MaximumSize = new Size(rightRoom, 0);
            _toolbarLeft.MaximumSize = new Size(leftRoom, 0);

            // Setting the caps re-wraps both halves immediately, but the bar they sit in keeps
            // the height it had until some later layout pass. Maximizing left both halves one row
            // tall with the bar still three rows high, and nothing came along to correct it until
            // a scan happened to run the layout again -- which is why it looked as though scanning
            // were what fixed the height.
            //
            // The second pass is queued rather than run here. Laying the bar out again from
            // inside a resize is what collapsed the window to its title bar twice before; by the
            // time a posted message runs, this pass has finished and there is nothing to re-enter.
            var settled = Math.Max(_toolbarLeft.Height, _toolbarRight.Height) + _toolbar.Padding.Vertical;
            if (!_settlingToolbar && _toolbar.Height > settled)
            {
                _settlingToolbar = true;
                BeginInvoke(new Action(() =>
                {
                    try { _toolbar.PerformLayout(); } catch { /* laying out must never throw */ }
                    _settlingToolbar = false;
                    if (Environment.GetEnvironmentVariable("DIVASCANNER_UI_TOOLBAR") == "1")
                        AppendLog($"[TOOLBAR]   收尾后 toolbar={_toolbar.Width}x{_toolbar.Height}");
                }));
            }

            // DIVASCANNER_UI_TOOLBAR=1 writes what this worked from and what came of it. Both
            // halves are needed: a pass can take the right widths and still leave the bar the
            // height it had, and the numbers alone would say everything was fine.
            if (Environment.GetEnvironmentVariable("DIVASCANNER_UI_TOOLBAR") == "1")
                TraceToolbar(why, total, leftRoom, rightRoom, mainRow, wanted);
        }
        catch { /* laying out must never throw */ }
        finally { _adjustingToolbar = false; }
    }

    private bool _adjustingToolbar;

    /// <summary>A follow-up layout pass is already queued; see AdjustToolbarForWidth.</summary>
    private bool _settlingToolbar;

    /// <summary>
    /// What one layout pass worked from and what came of it. Written only when asked for, and
    /// read back alongside a screenshot -- the widths say what was decided, the heights say what
    /// the window actually shows.
    /// </summary>
    private void TraceToolbar(string why, int total, int leftRoom, int rightRoom, int mainRow, int box)
    {
        try
        {
            // How many rows each half wrapped into, taken from its height rather than from a
            // guess at where the breaks fell.
            var rowHeight = Math.Max(1, _scanButton.PreferredSize.Height + _scanButton.Margin.Vertical);
            var leftRows = (_toolbarLeft.Height + rowHeight - 1) / rowHeight;
            var rightRows = (_toolbarRight.Height + rowHeight - 1) / rowHeight;

            AppendLog($"[TOOLBAR] {why} total={total} leftNat={_leftNaturalWidth} rightNat={_rightNaturalWidth} " +
                      $"leftRoom={leftRoom} rightRoom={rightRoom} mainRow={mainRow} box={box}");
            AppendLog($"[TOOLBAR]   之后 toolbar={_toolbar.Width}x{_toolbar.Height} " +
                      $"左={_toolbarLeft.Width}x{_toolbarLeft.Height}({leftRows}行) " +
                      $"右={_toolbarRight.Width}x{_toolbarRight.Height}({rightRows}行) 行高={rowHeight}");
            AppendLog($"[TOOLBAR]   其他横条 进度条 visible={_progressPanel.Visible} h={_progressPanel.Height} " +
                      $"变动横幅 visible={_staleBanner.Visible} h={_staleBanner.Height}");
            AppendLog("[TOOLBAR]   右栏 " + string.Join("  ", _toolbarRight.Controls.Cast<Control>()
                .Select(c => $"{(c.Text.Length > 0 ? c.Text : c.GetType().Name)}={(c.Visible ? "显示" : "隐藏")}")));
        }
        catch { /* tracing must never throw */ }
    }

    /// <summary>
    /// What the right-hand group needs to sit on one row, measured with no cap on it.
    ///
    /// Measuring is kept away from resizing. A wrapping panel's preferred width is bounded by its
    /// own MaximumSize, so it has to be cleared to measure -- and clearing it while a resize is
    /// being handled starts another layout pass inside that one, which left the window collapsed
    /// to its title bar. So the measurement happens only when the buttons themselves change.
    /// </summary>
    private int _rightNaturalWidth, _leftNaturalWidth;

    /// <summary>
    /// What a wrapping panel's visible children add up to on one row.
    ///
    /// PreferredSize rather than GetPreferredSize(Size.Empty): asked with nothing proposed, a
    /// label that can wrap answers with its wrapped width, which reported the report link as a
    /// third of its length and left the right-hand group two rows deep in a 2400 pixel window.
    ///
    /// What the control currently measures is deliberately not taken into account. Letting the
    /// live width raise the answer makes each pass ask for a little more than the last, and the
    /// bar grows until the window is nothing but its title.
    /// </summary>
    private static int NaturalWidth(FlowLayoutPanel panel)
    {
        var width = panel.Padding.Horizontal;
        foreach (Control child in panel.Controls)
        {
            if (!child.Visible) continue;
            // A text box reports AutoSize too, but there it governs the height alone: its
            // preferred width is however long the text inside happens to be, and for a box
            // holding a full mods path that came to 1014 pixels against its actual 300, which
            // made the left half claim twice the room it needs and squeezed the right one.
            var own = child.AutoSize && child is not TextBoxBase and not ComboBox
                ? child.PreferredSize.Width
                : child.Width;
            width += own + child.Margin.Horizontal;
        }
        return width;
    }

    private void MeasureToolbar(string why = "Measure")
    {
        if (!IsHandleCreated) return;
        try
        {
            // Added up here rather than asked of the panel: a wrapping panel answers
            // GetPreferredSize with its narrowest shape, one control per row, whatever width is
            // proposed to it. That is how this group ended up four rows high in a 2400px window.
            _rightNaturalWidth = NaturalWidth(_toolbarRight);
            // The path box is measured at the width it would like, not the width it happens to
            // have been squeezed to, or every resize would shrink what it asks for next time.
            _leftNaturalWidth = NaturalWidth(_toolbarLeft)
                                - _modsPathTextBox.Width + PathBoxWide;
            AdjustToolbarForWidth(why);
        }
        catch { /* laying out must never throw */ }
    }

    /// <summary>Whether the review button belongs on the bar at all.</summary>
    private bool _relationWanted;

    /// <summary>
    /// The report lists every mod's databases and how many numbers of each kind they hold, the
    /// whole repair history, and the file findings. It is there to be read outside this window --
    /// searched, compared with last time, handed to someone else -- so writing it opens it.
    /// </summary>
    private void ReportButton_Click(object? sender, EventArgs e)
    {
        if (_currentResult?.Inventory is null || string.IsNullOrWhiteSpace(_modsPathTextBox.Text))
        {
            AppendLog("[REPORT] " + L.T(_currentLang, "ReportNeedsScan"));
            return;
        }

        _repairEngine.WriteReport(_modsPathTextBox.Text, _currentResult.Inventory, _currentResult);
        UpdateReportLink();
        AppendLog("[REPORT] 已生成 " + ReportPath());
        OpenReport();
    }

    private void OpenReport()
    {
        var path = ReportPath();
        if (!File.Exists(path)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] 打开报告失败: {ex.Message}");
        }
    }

    private void UpdateReportLink()
    {
        try
        {
            var path = ReportPath();
            if (string.IsNullOrWhiteSpace(_modsPathTextBox.Text) || !File.Exists(path))
            {
                _reportFileLink.Visible = false;
                MeasureToolbar("Measure:ReportLink:无");
                return;
            }
            var info = new FileInfo(path);
            _reportFileLink.Text = string.Format(L.T(_currentLang, "ReportFile"),
                info.Name, $"{info.Length / 1024.0 / 1024.0:0.#} MB", info.LastWriteTime.ToString("HH:mm"));
            // Showing it is the whole point of knowing the file is there. A separate flag held
            // that knowledge and nothing acted on it, so the link stayed hidden after a report
            // was written.
            _reportFileLink.Visible = true;
            MeasureToolbar("Measure:ReportLink:有");
        }
        catch { _reportFileLink.Visible = false; }
    }

    // ==================== TreeView ====================

    /// <summary>
    /// How the 文件覆盖与缺失 page groups its rows: one row per mod, or one row per path. Every
    /// method that builds one of that page's sections takes this, so a new section that forgets
    /// to ask does not compile. Three of the four used to ignore the switch entirely.
    /// </summary>
    private enum FileRowArrangement { ByMod, ByFile }

    /// <summary>
    /// Which list the tree is showing: the page, its arrangement, the search, and the scan. Two
    /// rebuilds with the same answer are the same list, and the second keeps the first one's
    /// open rows; see PopulateConflictTree.
    /// </summary>
    private (bool Files, bool OtherArrangement, string Search, ScanResult? Scan) ListIdentity() =>
        (FilesTabActive, FilesTabActive ? _fileByFileArrangement : _viewByIdRadio.Checked,
         SearchBox.Text.Trim(), _currentResult);

    private (bool Files, bool OtherArrangement, string Search, ScanResult? Scan)? _builtIdentity;

    /// <summary>
    /// What a row stands for, for finding it again after a rebuild: its tag, less the fields that
    /// change without the row becoming another one -- a mod row's counts, and whether a conflict
    /// row is ignored.
    /// </summary>
    private static string RowKey(TreeNode node)
    {
        var tags = ParseNodeTag(node);
        if (tags.Length == 0) return node.Text;
        return tags[0] switch
        {
            TagMod => string.Join("|", tags.Take(2)),
            TagConflict or TagOpponent => string.Join("|", tags.Take(4)),
            _ => string.Join("|", tags)
        };
    }

    private void PopulateConflictTree()
    {
        try
        {
            if (_currentResult == null) return;

            // What a rebuild cost and what it was working on, in one line. The total alone said
            // six seconds without saying which page, which arrangement, or whether the time
            // went on emptying the old list or on filling the new one.
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var rowsBefore = _modTree.GetNodeCount(true);
            var hadSelection = _modTree.SelectedNode != null;
            long clearedAt = 0, builtAt = 0, restoredAt = 0;

            // The same list rebuilt -- after protecting a mod, ignoring a row, ticking in bulk, a
            // filter -- comes back the way it was left: the same rows open, the same row selected,
            // the same row at the top. A different list -- another page or arrangement, another
            // search, another scan -- starts from the top, because nothing in it was open yet.
            var identity = ListIdentity();
            var keep = identity == _builtIdentity
                ? TreeViewState.Capture(_modTree, RowKey, _selectedRows)
                : null;
            _builtIdentity = identity;
            (List<TreeNode> Selected, TreeNode? Focused, TreeNode? Top)? back = null;

            _modTree.BeginUpdate();
            try
            {
                _modTree.Nodes.Clear();
                clearedAt = clock.ElapsedMilliseconds;
                _rowStats.Clear();
                _rowSegments.Clear();
                _firstLevelRows.Clear();
                _selectedRows.Clear();
                _anchorRow = null;

                if (FilesTabActive)
                {
                    var arrangement = _fileByFileArrangement
                        ? FileRowArrangement.ByFile
                        : FileRowArrangement.ByMod;
                    _rowsBuiltAs = arrangement;
                    // Each section hands back what it put on the page -- mod names under 按Mod,
                    // paths under 按文件 -- and the line beside the search box counts them all.
                    // It is a return value rather than something each section remembers to
                    // report, because twice a section showed rows and reported none, and the
                    // line said 没有结果 above them.
                    var hits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    hits.UnionWith(AddFileOverlapWarning(arrangement));
                    hits.UnionWith(AddMissingFileWarning(arrangement));
                    foreach (TreeNode section in _modTree.Nodes) SortFileRows(section.Nodes);
                    hits.UnionWith(AddVanillaCopyWarning(arrangement));
                    CheckFileLayout(arrangement);
                    // Setting a row aside or bringing it back changes what the warnings hold.
                    UpdateTabCounts();
                    // AddWholeLibrarySearch writes its own line and only runs when the page came
                    // out empty, so it goes after this one rather than before it.
                    UpdateFileSearchStatus(arrangement, hits.Count);
                    AddWholeLibrarySearch(arrangement, hits.Count);
                }
                else
                {
                    if (_viewByIdRadio.Checked)
                        PopulateByIdView();
                    else
                        PopulateByModView();
                    // This page's search only reads mod names and module/accessory names, so a
                    // file name finds nothing here -- the same dead end the file page had, with
                    // the same answer: say where that file actually is.
                    AddWholeLibrarySearch(FileRowArrangement.ByMod, _modTree.Nodes.Count);
                    AddSearchResultRows();
                }

                RecountChecked();
                builtAt = clock.ElapsedMilliseconds;
                if (keep != null) back = keep.Restore(_modTree, RowKey);
                restoredAt = clock.ElapsedMilliseconds;
            }
            finally
            {
                _modTree.EndUpdate();
            }

            if (back is { } kept)
            {
                _selectedRows.AddRange(kept.Selected);
                _anchorRow = kept.Focused ?? kept.Selected.FirstOrDefault();
                if (kept.Focused != null) _modTree.SelectedNode = kept.Focused;
                // After the selection, which scrolls the list to show the selected row.
                if (kept.Top != null) _modTree.TopNode = kept.Top;
            }

            var page = L.T(_currentLang, FilesTabActive ? "TabFiles" : "TabConflicts");
            var arranged = L.T(_currentLang,
                FilesTabActive ? (_fileByFileArrangement ? "ViewByFile" : "ViewByMod")
                               : (_viewByIdRadio.Checked ? "ViewById" : "ViewByMod"));
            AppendLog($"[PERF] 重建列表：{page}，{arranged}。"
                      + $"清空 {rowsBefore} 行用 {clearedAt} ms（清空前{(hadSelection ? "有" : "没有")}选中的行），"
                      + $"建 {_modTree.GetNodeCount(true)} 行用 {builtAt - clearedAt} ms，"
                      + (keep != null ? $"重新展开 {keep.ExpandedCount} 行用 {restoredAt - builtAt} ms，" : "")
                      + $"显示用 {clock.ElapsedMilliseconds - restoredAt} ms。");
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

            var idCount = kvp.IdCount;

            // A mod with nothing visible left is hidden the same way its conflicts are,
            // whether the whole mod was ignored or its conflicts were ignored one by one.
            // Tick "show ignored" to bring the row back; that is also the only way to
            // select it and restore it. The row goes on the next tree rebuild, not the
            // instant the last conflict is ignored.
            if (idCount == 0) continue;
            if (conflicts.Count == 0) continue;

            var oppCount = kvp.OpponentCount;
            var modDisabled = _disabledMods.Contains(modName);

            var prefix = "";
            if (modIgnored) prefix += $"{L.T(_currentLang, "IgnoredTag")} ";
            if (modDisabled) prefix += $"{L.T(_currentLang, "DisabledTag")} ";
            if (IsProtected(modName)) prefix += $"{L.T(_currentLang, "ProtectedTag")} ";

            // Break the count down per type, so a collapsed row still says what
            // kind of IDs are involved rather than just how many.
            var visible = kvp.Visible;
            var typeCounts = visible
                .GroupBy(d => d.Type)
                .OrderByDescending(g => g.Select(d => d.Id).Distinct().Count())
                .Select(g => $"{IdTypes.Label(g.Key)} {g.Select(d => d.Id).Distinct().Count()}");
            var breakdown = string.Join(", ", typeCounts);

            // Whether every visible conflict here is ignored, worked out once now:
            // the draw handler runs on every repaint and must stay cheap.
            var allIgnored = modIgnored;
            if (!allIgnored && ignoredSet.Count > 0 && visible.Count > 0)
                allIgnored = visible.All(d => ignoredSet.Contains(IgnoredConflictKey(modName, d.Type.ToString(), d.Id)));

            var modSegments = ModSegments(modName);
            modSegments.AddRange(NameHitSegments(modName));
            modSegments.Add(new RowSegment(
                $"  ({breakdown} / {oppCount} {L.T(_currentLang, "OpponentCountSuffix")})", null));
            var modNode = new TreeNode(SegmentText(modSegments));
            _rowSegments[modNode] = modSegments;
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
            foreach (var detail in visible)
            {
                if (seen.Add((detail.Type, detail.Id)))
                {
                    totalCount++;
                    if (_ticks.Contains((modName, detail.Type, detail.Id)))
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
            var countedIds = new HashSet<(DbIdType, int)>();

            foreach (var detail in visible)
            {
                // Count each unique (Type, Id) pair only once
                if (countedIds.Add((detail.Type, detail.Id)))
                {
                    int typeIndex = (int)IdTypes.ColumnOf(detail.Type);
                    if (typeIndex >= 0 && typeIndex < stats.TypeCounts.Length)
                        stats.TypeCounts[typeIndex]++;
                }
            }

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
                if (!IsRowVisible(modName, detail.Type, detail.Id)) continue;

                var opp = detail.OpponentModName;

                // One opponent is named outright; several are counted, because their states
                // differ and cramming them into one label can show none of that. Each gets a
                // row of its own once the conflict is expanded.
                // The type must be shown: the same number means different things
                // for a texture and an object set.
                var kidSegments = new List<RowSegment>
                {
                    new(ConflictLabel(detail.Type, detail.Id, detail.Name), null)
                };

                // This mod's own note goes to the left of the arrow and the opponent's to the
                // right, because both sides can be missing their file at once -- object set 5004
                // is one -- and two notes in a row after one mod's name said nothing about which
                // of them it was about.
                if (PartyOf(modName, detail.Type, detail.Id) is { ShipsNamedFile: false } bare)
                    kidSegments.Add(new RowSegment("  " + ShipsNothingNote(bare), Color.Gray));

                kidSegments.Add(new RowSegment("  ⇄  ", null));

                if (detail.Opponents.Count == 1)
                    kidSegments.AddRange(ModSegments(opp, detail.Type, detail.Id));
                else
                    kidSegments.Add(new RowSegment(
                        string.Format(L.T(_currentLang, "OpponentsCount"), detail.Opponents.Count), null));

                var kid = new TreeNode(SegmentText(kidSegments));
                _rowSegments[kid] = kidSegments;
                kid.Tag = $"Conflict|{modName}|{detail.Type}|{detail.Id}|{opp}|{detail.OpponentModPath}|{(ci ? "1" : "0")}";
                kid.StateImageIndex = StateImageFor(kid);

                // Ignored rows are struck through; grey is reserved for disabled mods
                if (ci && _strikeoutFont != null)
                    kid.NodeFont = _strikeoutFont;

                if (detail.Opponents.Count > 0)
                    kid.Nodes.Add(new TreeNode("...") { Tag = TagPlaceholder });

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
    /// Heading listing the databases that carry verbatim copies of vanilla entries, each with
    /// the count that is genuinely the mod's own work. This is what lets the user check the
    /// filter instead of taking it on trust: the "real edits" figure should match what they
    /// know they changed, and a zero means the file contributes nothing to the game at all.
    /// </summary>
    /// <summary>Copies below this are a mod overriding a handful of vanilla entries, not a bulk copy.</summary>
    private const int VanillaCopyFloor = 50;

    /// <summary>
    /// Paths several enabled mods ship with different contents. The loader serves the first one
    /// in the priority list and never looks at the rest, so what the others put there is not in
    /// the game -- and since no number is involved, none of it shows up among the conflicts.
    ///
    /// Rows are grouped by file rather than by what is inside it: 18 song packs shipping their
    /// own spr_sel_pvtmb.farc is one row here, not one row per thumbnail in it.
    /// </summary>
    /// <summary>
    /// One row per mod whose files the game passes over, because that is the question this view
    /// answers: whether what a mod was installed for is in the game at all. The paths are the
    /// evidence and sit underneath, sorted into the folders they come from, so it also says what
    /// kind of thing is missing -- lighting, models, pictures -- without opening anything.
    /// </summary>
    /// <returns>What the rows put on the page stand for: mod names under 按Mod, paths under 按文件.</returns>
    private List<string> AddFileOverlapWarning(FileRowArrangement arrangement)
    {
        _overlapRows = new List<FileOverlap>();
        _overlapLosses.Clear();
        _overlapModFiles.Clear();
        _vanillaMods.Clear();
        _overlapModSets.Clear();
        _fileRowNumbers.Clear();
        var list = _currentResult?.FileOverlaps;
        if (list == null) return new();

        _overlapRows = list.OrderBy(o => o.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();

        // Two ways of laying out one set of findings, which is what the view switch means here.
        if (arrangement == FileRowArrangement.ByFile) return AddFileOverlapByFile(list);

        // Who loses what to whom. A version the loader passes over is only a loss when it is the
        // mod's own work: the game's own file, or one a mod has split off, is not.
        var losses = new Dictionary<string, List<(int Overlap, string Winner)>>(StringComparer.OrdinalIgnoreCase);
        var harmless = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var split = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        string? splitBy = null;
        for (int i = 0; i < _overlapRows.Count; i++)
        {
            var o = _overlapRows[i];
            // Every section answers to the search, not only the losses. Leaving the other two
            // unfiltered put rows with nothing to do with what was typed under a status line
            // that said there were no results.
            var pathMatches = FileSearchMatches(o.RelativePath, Path.GetFileName(o.RelativePath));
            var loses = LosesSomething(o);
            if (o.HandledBy == null && !loses)
            {
                // Under 按Mod a file goes under every mod that ships it, as a mod's losses do.
                foreach (var mod in o.Mods)
                {
                    if (!pathMatches && !FileSearchMatches(mod)) continue;
                    if (!harmless.TryGetValue(mod, out var mine)) harmless[mod] = mine = new();
                    mine.Add(i);
                }
                continue;
            }

            if (!FileRowVisible($"FileOverlap|{o.RelativePath}")) continue;

            // A splitter is answered for mod by mod, as everything else under 按Mod is: the mods
            // it made a file for go under its heading, and one it missed still loses its copy
            // below. Filed as one row for the whole path, the heading vanished from 按Mod as soon
            // as a single mod was missed -- a mod which ThumbnailSplitter found nothing in
            // to split, took the heading away from the others it had split.
            if (o.HandledBy != null)
            {
                splitBy ??= o.HandledBy;
                foreach (var mod in o.SplitMods)
                {
                    if (!pathMatches && !FileSearchMatches(mod)) continue;
                    if (!split.TryGetValue(mod, out var mine)) split[mod] = mine = new();
                    mine.Add(i);
                }
                if (!loses) continue;
            }

            var winner = o.Versions.Count > 0 ? o.Versions[0].Mods.FirstOrDefault() ?? "" : "";
            foreach (var mod in LosingMods(o))
            {
                // A hit on the mod's name keeps everything it loses; a hit on a path keeps
                // that path under whichever mod loses it.
                if (!pathMatches && !FileSearchMatches(mod, winner)) continue;
                if (!losses.TryGetValue(mod, out var mine)) losses[mod] = mine = new();
                mine.Add((i, winner));
            }
        }

        var ordered = losses.Where(m => FileRowVisible($"FileMod|{m.Key}"))
                            .OrderByDescending(m => m.Value.Count)
                            .ThenBy(m => m.Key, StringComparer.OrdinalIgnoreCase)
                            .ToList();
        var splitOrdered = split.Where(m => FileRowVisible($"FileMod|{m.Key}"))
                                .OrderBy(m => m.Key, StringComparer.OrdinalIgnoreCase)
                                .ToList();
        var harmlessOrdered = harmless.Where(m => FileRowVisible($"FileMod|{m.Key}"))
                                      .OrderBy(m => m.Key, StringComparer.OrdinalIgnoreCase)
                                      .ToList();

        var hits = ordered.Select(m => m.Key)
                          .Concat(splitOrdered.Select(m => m.Key))
                          .Concat(harmlessOrdered.Select(m => m.Key))
                          .ToList();

        {
            var root = FileHeading(string.Format(L.T(_currentLang, "OverlapLostHeader"),
                ordered.Count, ordered.Sum(m => m.Value.Count)),
                OverlapWarnColour, ordered.Count == 0, $"{TagOverlapRoot}|*");

            foreach (var (mod, files) in ordered)
            {
                _overlapLosses.Add((mod, files));
                // The mod's name and how much of it is not in the game. Who takes each file is
                // said once per folder below, not once per file: inside a folder it is nearly
                // always the same mod, and repeating it a hundred times is what made this unreadable.
                var folders = files.Select(f => Path.GetDirectoryName(_overlapRows[f.Overlap].RelativePath) ?? "")
                                   .Distinct(StringComparer.OrdinalIgnoreCase).Count();
                // Ten files passed over are not ten problems. The ones that matter are the
                // models this mod's own modules wear; the rest it merely happened to carry.
                var needed = files.Count(f => _overlapRows[f.Overlap].NeededBy
                                                  .Contains(mod, StringComparer.OrdinalIgnoreCase));
                var segments = new List<RowSegment> { new(mod, _modTree.ForeColor) };
                if (needed > 0)
                    segments.Add(new RowSegment(
                        "  " + string.Format(L.T(_currentLang, "OverlapNeededCount"), files.Count, needed),
                        LostColour));
                var node = new TreeNode(SegmentText(segments))
                {
                    Tag = $"{TagOverlapLostMod}|{_overlapLosses.Count - 1}"
                };
                _rowSegments[node] = segments;
                _fileRowNumbers[node] = (files.Count, null, null);
                MarkIfIgnored(node, $"FileMod|{mod}");
                node.Nodes.Add(new TreeNode("...") { Tag = TagPlaceholder });
                AddFirstLevelRow(root, node, FileRowKind.Mod);
            }
            _modTree.Nodes.Add(root);
        }

        // Only ThumbnailSplitter splits files, so with it not installed there is nothing for this
        // heading to be about, and it is the one heading on the page that is left out.
        splitBy ??= _currentResult?.SplitterMod;
        if (splitBy != null)
            AddOverlapModFilesGroup(string.Format(L.T(_currentLang, "OverlapSplitModGroup"),
                splitBy, splitOrdered.Count), splitOrdered, LostColour);

        AddOverlapModFilesGroup(string.Format(L.T(_currentLang, "OverlapHarmlessModGroup"),
                harmlessOrdered.Count, harmlessOrdered.SelectMany(m => m.Value).Distinct().Count()),
                harmlessOrdered, VanillaColour);
        return hits;
    }

    /// <summary>
    /// A heading of the 文件覆盖与缺失 page. Every heading is drawn whether or not anything is
    /// under it, so a 0 says the check ran and found nothing; a heading that disappeared at zero
    /// could not be told apart from a check that never ran. One with nothing under it loses its
    /// warning sign and takes the colour of 无内容损失.
    /// </summary>
    private static TreeNode FileHeading(string text, Color colour, bool empty, string tag)
    {
        if (empty) text = text.TrimStart('⚠').TrimStart();
        return new TreeNode(text) { Tag = tag, ForeColor = empty ? VanillaColour : colour };
    }

    /// <summary>
    /// A heading of mods, each with its own files under it: 已由 … 拆开 and 无内容损失 under 按Mod.
    /// Under the mod's own row the file is that mod's copy, as it is under a loss.
    /// </summary>
    private void AddOverlapModFilesGroup(string header, List<KeyValuePair<string, List<int>>> mods, Color colour)
    {
        var root = FileHeading(header, colour, mods.Count == 0, $"{TagOverlapRoot}|*");
        foreach (var (mod, files) in mods)
        {
            _overlapModFiles.Add((mod, files));
            var node = new TreeNode(mod)
            {
                Tag = $"{TagOverlapModFiles}|{_overlapModFiles.Count - 1}",
                ForeColor = colour
            };
            _fileRowNumbers[node] = (files.Count, null, null);
            MarkIfIgnored(node, $"FileMod|{mod}");
            foreach (var i in files) node.Nodes.Add(OverlapFileNode(i, colour, null, mod));
            AddFirstLevelRow(root, node, FileRowKind.Mod);
        }
        _modTree.Nodes.Add(root);
    }

    /// <summary>
    /// The same findings with the path in front: folders, then the files in them. It answers
    /// "what is being fought over, and who wins it", where the other arrangement answers "is this
    /// mod of mine in the game at all". No mod appears above a file here -- that is the whole
    /// difference between the two, and grouping by mod first left the switch with nothing to do.
    /// </summary>
    private List<string> AddFileOverlapByFile(List<FileOverlap> list)
    {
        var lost = new List<int>();
        var split = new List<int>();
        var harmless = new List<int>();
        for (int i = 0; i < _overlapRows.Count; i++)
        {
            var o = _overlapRows[i];
            if (!FileRowVisible($"FileOverlap|{o.RelativePath}")) continue;
            if (!FileSearchMatches(o.RelativePath, Path.GetFileName(o.RelativePath),
                                   string.Join(" ", o.Mods))) continue;
            // As under 按Mod: a file the splitter split for some mods and missed for one goes under
            // both headings. Filed under the splitter alone, an unsplit mod's lost copy of
            // spr_sel_pvtmb.farc was under no warning at all in this arrangement.
            var loses = LosesSomething(o);
            if (o.HandledBy != null) split.Add(i);
            if (loses) lost.Add(i);
            if (o.HandledBy == null && !loses) harmless.Add(i);
        }

        // The same three headings the other arrangement uses, at the same level: what differs
        // between the two is what hangs under them, not where they sit.
        AddOverlapGroup(null, L.T(_currentLang, "OverlapLostGroup"), lost, OverlapWarnColour);
        var splitBy = split.Count > 0 ? _overlapRows[split[0]].HandledBy : _currentResult?.SplitterMod;
        if (splitBy != null)
            AddOverlapGroup(null, string.Format(L.T(_currentLang, "OverlapSplitGroup"),
                splitBy, "{0}").Replace("{{0}}", "{0}"), split, LostColour);
        AddOverlapGroup(null, L.T(_currentLang, "OverlapHarmlessGroup"), harmless, VanillaColour);
        return lost.Concat(split).Concat(harmless).Select(i => _overlapRows[i].RelativePath).ToList();
    }

    /// <summary>One node per set of mods that meet over these files, then the files themselves.</summary>
    /// <param name="parent">Null puts the heading at the top of the tree, beside the others.</param>
    private void AddOverlapGroup(TreeNode? parent, string header, List<int> indices, Color colour)
    {
        var root = FileHeading(string.Format(header, indices.Count), colour, indices.Count == 0,
                               $"{TagOverlapRoot}|*");

        // Folders, then the files in them: the path leads, and no mod name stands above a file.
        foreach (var folder in indices
                     .GroupBy(i => Path.GetDirectoryName(_overlapRows[i].RelativePath) ?? "",
                              StringComparer.OrdinalIgnoreCase)
                     .OrderByDescending(g => g.Count())
                     .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            _overlapModSets.Add(folder.ToList());
            var folderNode = new TreeNode(string.Format(L.T(_currentLang, "OverlapFolderRow"),
                folder.Key, FolderMeaning(folder.Key), "", "").TrimEnd())
            {
                Tag = $"{TagOverlapModSet}|{_overlapModSets.Count - 1}|0",
                ForeColor = colour == OverlapWarnColour ? _modTree.ForeColor : colour
            };
            _fileRowNumbers[folderNode] = (folder.Count(), null, null);
            folderNode.Nodes.Add(new TreeNode("...") { Tag = TagPlaceholder });
            AddFirstLevelRow(root, folderNode, FileRowKind.File);
        }

        if (parent == null) _modTree.Nodes.Add(root); else parent.Nodes.Add(root);
    }

    /// <summary>The folders a mod's lost files come from, which is what kind of thing is missing.</summary>
    private void BuildOverlapLostFolders(TreeNode node, int index)
    {
        node.Nodes.Clear();
        if (index < 0 || index >= _overlapLosses.Count) return;

        var (_, files) = _overlapLosses[index];
        foreach (var folder in files
                     .GroupBy(f => Path.GetDirectoryName(_overlapRows[f.Overlap].RelativePath) ?? "",
                              StringComparer.OrdinalIgnoreCase)
                     .OrderByDescending(g => g.Count()))
        {
            _overlapModSets.Add(folder.Select(f => f.Overlap).ToList());

            var winners = folder.Select(f => f.Winner).Where(w => w.Length > 0)
                                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var takenBy = winners.Count == 1
                ? string.Format(L.T(_currentLang, "OverlapTakenBy"), winners[0])
                : winners.Count > 1
                    ? string.Format(L.T(_currentLang, "OverlapTakenByMany"), winners.Count)
                    : "";

            // The owning mod travels down with the row. Without it the rows below had to guess,
            // and what they guessed at was the winner -- so opening a folder from under
            // "Mod A" landed in "Mod B" instead.
            var kid = new TreeNode("")
            {
                Tag = $"{TagOverlapModSet}|{_overlapModSets.Count - 1}|{(winners.Count == 1 ? "1" : "0")}|{index}"
            };
            _rowSegments[kid] = new List<RowSegment>
            {
                new(folder.Key, _modTree.ForeColor),
                new("  " + FolderMeaning(folder.Key), LostColour),
                new("  " + takenBy, _modTree.ForeColor)
            };
            kid.Text = SegmentText(_rowSegments[kid]);
            _fileRowNumbers[kid] = (folder.Count(), null, null);
            kid.Nodes.Add(new TreeNode("...") { Tag = TagPlaceholder });
            node.Nodes.Add(kid);
        }
    }

    /// <summary>What the game keeps in a folder, in a word, so a path says what is being lost.</summary>
    private string FolderMeaning(string folder)
    {
        var leaf = folder.Split(Path.DirectorySeparatorChar).LastOrDefault()?.ToLowerInvariant() ?? "";
        var key = leaf switch
        {
            "objset" => "FolderObjset",
            "2d" => "Folder2d",
            "light_param" => "FolderLight",
            "auth_3d" => "FolderAuth3d",
            "skin_param" or "osage_play_data" => "FolderPhysics",
            "sound" => "FolderSound",
            "ibl" => "FolderIbl",
            "rom" => "FolderRom",
            _ => ""
        };
        return key.Length == 0 ? "" : L.T(_currentLang, key);
    }

    /// <summary>
    /// Entries whose file nothing ships. A mod's database is merged into the game's whether or not
    /// the mod ships what its entries name, so the game looks the file up and finds nothing: the
    /// module has no thumbnail, the song no cover, and no number is in conflict to show for it.
    /// </summary>
    // ---- The rows each warning on the file page holds before the search box narrows them ----
    // The page draws these with the search applied; the count on the file page's tab is the same
    // rows with the search cleared. One list each, so the two cannot disagree about what a
    // warning holds -- the count used to have rules of its own and left out every section but two.

    /// <summary>Both shapes of hidden row are honoured, whichever arrangement is on screen.</summary>
    private IEnumerable<ModuleChainBreak> ChainBreaksListed(ScanResult result) =>
        result.ModuleChainBreaks
            .Where(b => FileRowVisible($"MissingFile|{b.ModName}")
                        && FileRowVisible($"MissingFile|file|{b.FileName ?? ""}"));

    private IEnumerable<SpriteSetMismatch> MismatchesListed(ScanResult result) =>
        result.SpriteSetMismatches
            .Where(m => FileRowVisible($"MissingFile|{m.LoadedFrom}")
                        && FileRowVisible($"MissingFile|file|{m.RelativePath}"));

    /// <summary>
    /// An object set a module actually reaches is reported as a broken module; listing it again
    /// as a missing file would be the same fault twice over under two names.
    /// </summary>
    private IEnumerable<MissingFile> MissingFilesListed(ScanResult result)
    {
        var inChain = result.ModuleChainBreaks
            .Where(b => b.SetName != null)
            .Select(b => (b.ModName, b.SetName!))
            .ToHashSet();
        return result.MissingFiles
            .Where(m => m.Type == DbIdType.Sprite || !inChain.Contains((m.ModName, m.EntryName)))
            .Where(m => FileRowVisible($"MissingFile|{m.ModName}")
                        && FileRowVisible($"MissingFile|file|{m.FileName}"));
    }

    /// <summary>
    /// A mod that happens to repeat one or two vanilla entries is doing something normal;
    /// listing it beside a file carrying 44210 of them buries the ones worth acting on.
    /// Worth reporting is a file the loader serves in place of a vanilla one, a file that
    /// contributes nothing of its own, or one carrying copies by the hundred.
    /// </summary>
    private static IEnumerable<VanillaReplacement> VanillaCopiesWorthReporting(IEnumerable<VanillaReplacement> list) =>
        list.Where(v => v.WholeFileReplacement
                        || v.SameAsBaseGameFile
                        || v.RealEdits == 0
                        || v.IdenticalToVanilla >= VanillaCopyFloor);

    private bool VanillaCopyVisible(VanillaReplacement v) =>
        FileRowVisible($"VanillaCopy|{v.ModName}|{v.RelativePath}");

    /// <summary>
    /// The mods the file page lists under a heading marked ⚠, as it would with the search box
    /// empty: those losing a file at a shared path, those under the Module / missing-file warning
    /// (the _FT section included), and those under the base-game copy warning.
    /// </summary>
    private HashSet<string> ModsUnderFileWarnings()
    {
        var mods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = _currentResult;
        if (result == null) return mods;

        foreach (var overlap in result.FileOverlaps)
        {
            if (!FileRowVisible($"FileOverlap|{overlap.RelativePath}")) continue;
            foreach (var mod in LosingMods(overlap))
                if (FileRowVisible($"FileMod|{mod}")) mods.Add(mod);
        }
        mods.UnionWith(ChainBreaksListed(result).Select(b => b.ModName));
        // Under 按Mod an _FT row stands under the mod whose archive the game loads.
        mods.UnionWith(MismatchesListed(result).Select(m => m.LoadedFrom));
        mods.UnionWith(MissingFilesListed(result).Select(m => m.ModName));
        mods.UnionWith(VanillaCopiesWorthReporting(result.VanillaReplacements)
                           .Where(VanillaCopyVisible)
                           .Select(v => v.ModName));
        return mods;
    }

    /// <returns>What the rows put on the page stand for: mod names under 按Mod, paths under 按文件.</returns>
    private List<string> AddMissingFileWarning(FileRowArrangement arrangement)
    {
        _missingRows = new List<IGrouping<string, MissingFile>>();
        _spriteRows = new List<IGrouping<string, MissingFile>>();
        _chainRows = new List<IGrouping<string, ModuleChainBreak>>();
        _mismatchRows = new List<IGrouping<string, SpriteSetMismatch>>();
        var result = _currentResult;
        if (result == null) return new();

        var byFile = arrangement == FileRowArrangement.ByFile;

        var breaks = ChainBreaksListed(result)
            .Where(b => FileSearchMatches(b.ModName, b.FileName ?? "", b.SetName ?? b.ModuleName));

        // Only ObjectSetFileMissing names a file. The other three kinds -- a module naming a
        // costume its own mod never defines, a costume naming an item number nothing provides,
        // an item drawing an object set no enabled mod declares -- have no path to lead a row
        // with, so under 按文件 they share one row under the empty key rather than disappear.
        _chainRows = byFile
            ? breaks.GroupBy(b => b.FileName ?? "", StringComparer.OrdinalIgnoreCase)
                    .OrderBy(g => g.Key.Length == 0)
                    .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                    .ToList()
            : breaks.GroupBy(b => b.ModName, StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(g => g.Select(x => x.ModuleId).Distinct().Count())
                    .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                    .ToList();

        // Grouped by the mod whose archive the game actually loads, because that is the archive a
        // repair puts the picture into. Grouped by the mod that declared the set, every row read
        // as one mod's fault and the one file to change was buried a level down.
        var mismatches = MismatchesListed(result)
            .Where(m => FileSearchMatches(m.LoadedFrom, m.RelativePath, m.SetName));

        _mismatchRows = byFile
            ? mismatches.GroupBy(m => m.RelativePath, StringComparer.OrdinalIgnoreCase)
                        .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                        .ToList()
            : mismatches.GroupBy(m => m.LoadedFrom, StringComparer.OrdinalIgnoreCase)
                        .OrderByDescending(g => g.Count())
                        .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                        .ToList();

        var entries = MissingFilesListed(result)
            .Where(m => FileSearchMatches(m.ModName, m.FileName, m.EntryName))
            .ToList();

        List<IGrouping<string, MissingFile>> Grouped(IEnumerable<MissingFile> of) =>
            byFile
            ? of.GroupBy(m => m.FileName, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .ToList()
            : of.GroupBy(m => m.ModName, StringComparer.OrdinalIgnoreCase)
              // A mod that is switched off is not in the game, so nothing its entries point at is
              // missing from the game today. Its rows are here because "include disabled mods" is
              // ticked, and they sort last.
              .OrderBy(g => _disabledMods.Contains(g.Key))
              .ThenByDescending(g => g.Count(m => m.InDisabledMod == null))
              .ThenByDescending(g => g.Count())
              .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
              .ToList();

        _spriteRows = Grouped(entries.Where(m => m.Type == DbIdType.Sprite));
        _missingRows = Grouped(entries.Where(m => m.Type != DbIdType.Sprite));

        var hits = _chainRows.Select(g => g.Key).Where(k => k.Length > 0)
            .Concat(_spriteRows.Select(g => g.Key))
            .Concat(_missingRows.Select(g => g.Key))
            .Concat(_mismatchRows.Select(g => g.Key))
            .ToList();

        // Every heading is drawn, at zero too, and counts only the rows under it, so a search that
        // matched nothing here shows 0 rather than the whole library's figure over no rows.
        var brokenModules = _chainRows.SelectMany(g => g).Select(b => (b.ModName, b.ModuleId)).Distinct().Count();
        var root = FileHeading(string.Format(L.T(_currentLang, "UnloadableHeader"),
                                             brokenModules,
                                             _spriteRows.Sum(g => g.Count()) + _missingRows.Sum(g => g.Count())
                                             + _mismatchRows.Sum(g => g.Count())),
                               OverlapWarnColour,
                               _chainRows.Count == 0 && _spriteRows.Count == 0 && _missingRows.Count == 0
                               && _mismatchRows.Count == 0,
                               $"{TagMissingRoot}|*");

        {
            var section = FileHeading(byFile
                ? string.Format(L.T(_currentLang, "ChainFileSection"), brokenModules,
                                _chainRows.Count(g => g.Key.Length > 0))
                : string.Format(L.T(_currentLang, "ChainSection"), brokenModules, _chainRows.Count),
                OverlapWarnColour, _chainRows.Count == 0, TagFileSection);
            for (int i = 0; i < _chainRows.Count; i++)
            {
                var group = _chainRows[i];
                var mods = group.Select(b => b.ModName).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                var label = !byFile
                    ? string.Format(L.T(_currentLang, "ChainModRow"),
                        group.Key, group.Select(b => b.ModuleId).Distinct().Count(), group.Count())
                    : group.Key.Length == 0
                        ? string.Format(L.T(_currentLang, "ChainNoFileRow"), group.Count(), mods)
                        : string.Format(L.T(_currentLang, "ChainFileRow"), group.Key,
                            group.Select(b => (b.ModName, b.ModuleId)).Distinct().Count(), mods);
                var node = new TreeNode(label)
                {
                    Tag = $"{TagChainMod}|{i}"
                };
                MarkIfIgnored(node, byFile ? $"MissingFile|file|{group.Key}"
                                           : $"MissingFile|{group.Key}");
                node.Nodes.Add(new TreeNode("...") { Tag = TagPlaceholder });
                AddFirstLevelRow(section, node, byFile ? FileRowKind.File : FileRowKind.Mod);
            }
            root.Nodes.Add(section);
            section.Expand();
        }

        void AddSection(List<IGrouping<string, MissingFile>> rows, string headingKey,
                        string tag, bool dim)
        {
            var section = FileHeading(string.Format(L.T(_currentLang, headingKey), rows.Sum(g => g.Count())),
                                      dim ? LostColour : OverlapWarnColour, rows.Count == 0, TagFileSection);
            for (int i = 0; i < rows.Count; i++)
            {
                var group = rows[i];
                int gone = group.Count(m => m.InDisabledMod == null);
                // Under 按文件 the row is a file, and "this mod is switched off" is not something
                // a file can be, so that part is left to the mod rows it holds.
                var switchedOff = !byFile && _disabledMods.Contains(group.Key);
                var label = byFile
                    ? string.Format(L.T(_currentLang, "MissingFileRow"),
                        group.Key, gone, group.Count() - gone)
                    : string.Format(L.T(_currentLang, "MissingModRow"),
                        switchedOff ? L.T(_currentLang, "DisabledTag") + " " + group.Key : group.Key,
                        gone, group.Count() - gone);
                if (switchedOff) label += "  " + L.T(_currentLang, "MissingModSwitchedOff");
                var node = new TreeNode(label)
                {
                    Tag = $"{tag}|{i}",
                    ForeColor = dim || switchedOff || gone == 0 ? LostColour : _modTree.ForeColor
                };
                MarkIfIgnored(node, byFile ? $"MissingFile|file|{group.Key}"
                                           : $"MissingFile|{group.Key}");
                node.Nodes.Add(new TreeNode("...") { Tag = TagPlaceholder });
                AddFirstLevelRow(section, node, byFile ? FileRowKind.File : FileRowKind.Mod);
            }
            root.Nodes.Add(section);
        }

        AddSection(_spriteRows, "SpriteSection", TagSpriteMod, dim: false);

        // Only Future Tone Customization draws the _FT pictures, whichever mod's database lists
        // one, so the heading names it alone. Without it enabled the scan reports none of them.
        var ftc = _currentResult?.FutureToneCustomizationMod;
        if (ftc != null)
        {
            var section = FileHeading(string.Format(L.T(_currentLang, "SprSetSection"),
                                                    ftc, _mismatchRows.Sum(g => g.Count())),
                                      OverlapWarnColour, _mismatchRows.Count == 0, TagFileSection);
            for (int i = 0; i < _mismatchRows.Count; i++)
            {
                var group = _mismatchRows[i];
                // The game resolves this path to one archive, so every entry under a file row
                // was read from the same mod; joining is there in case that ever stops holding.
                var reads = string.Join("、", group.Select(m => m.LoadedFrom)
                                                   .Distinct(StringComparer.OrdinalIgnoreCase));
                var node = new TreeNode(byFile
                    ? string.Format(L.T(_currentLang, "SprSetFileGroupRow"), group.Key, reads, group.Count())
                    : string.Format(L.T(_currentLang, "SprSetModRow"), group.Key, group.Count()))
                {
                    Tag = $"{TagSprSetMod}|{i}"
                };
                MarkIfIgnored(node, byFile ? $"MissingFile|file|{group.Key}"
                                           : $"MissingFile|{group.Key}");
                node.Nodes.Add(new TreeNode("...") { Tag = TagPlaceholder });
                AddFirstLevelRow(section, node, byFile ? FileRowKind.File : FileRowKind.Mod);
            }
            root.Nodes.Add(section);
            section.Expand();
        }
        // Nothing wears these, so nothing in the game is missing because of them.
        AddSection(_missingRows, "OrphanSection", TagMissingMod, dim: true);

        _modTree.Nodes.Add(root);
        root.Expand();
        return hits;
    }

    /// <summary>One child per break: which module, which item, and which link gave way.</summary>
    private void BuildChainBreakChildren(TreeNode node, int index)
    {
        node.Nodes.Clear();
        if (index < 0 || index >= _chainRows.Count) return;

        // Under 按文件 the row above is a file, so the mod a module belongs to is no longer on
        // screen anywhere; it goes in front of the module. Two mods can both number a module 301.
        var modFirst = _rowsBuiltAs == FileRowArrangement.ByFile;

        foreach (var module in _chainRows[index].GroupBy(b => (b.ModName, b.ModuleId, b.ModuleName))
                                                .OrderBy(g => g.Key.ModName, StringComparer.OrdinalIgnoreCase)
                                                .ThenBy(g => g.Key.ModuleId))
        {
            var text = string.Format(L.T(_currentLang, "ChainModuleRow"),
                module.Key.ModuleId, module.Key.ModuleName, module.Count());
            var head = new TreeNode(modFirst ? module.Key.ModName + "    " + text : text)
            {
                Tag = $"{TagChainEntry}|{module.Key.ModName}"
            };
            foreach (var one in module)
            {
                var key = one.Kind switch
                {
                    ChainBreakKind.CostumeMissing => "ChainCostumeMissing",
                    ChainBreakKind.ItemMissing => "ChainItemMissing",
                    ChainBreakKind.ObjectSetUndeclared => "ChainSetUndeclared",
                    _ => "ChainSetFileMissing"
                };
                head.Nodes.Add(new TreeNode(string.Format(L.T(_currentLang, key),
                    one.ItemLabel ?? one.CostumeLabel ?? "", one.SetName ?? "", one.FileName ?? ""))
                {
                    Tag = $"{TagChainEntry}|{one.ModName}"
                });
            }
            head.Expand();
            node.Nodes.Add(head);
        }
    }

    /// <summary>
    /// One child per sprite set: what it is called, which pictures the archive does not hold, and
    /// which mod the game reads that archive from instead.
    /// </summary>
    private void BuildSpriteSetMismatchChildren(TreeNode node, int index)
    {
        node.Nodes.Clear();
        if (index < 0 || index >= _mismatchRows.Count) return;

        var ordered = _mismatchRows[index].OrderBy(m => m.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
        // Under 按文件 the row above is the archive, so the child names the mod whose
        // mod_spr_db.bin declared the set instead of repeating the path.
        var modFirst = _rowsBuiltAs == FileRowArrangement.ByFile;
        for (int i = 0; i < ordered.Count; i++)
            node.Nodes.Add(new TreeNode(string.Format(
                L.T(_currentLang, "SprSetFileRow"),
                modFirst ? ordered[i].ModName : ordered[i].RelativePath,
                string.Join("、", ordered[i].MissingSprites)))
            {
                // Named so the row's own repair knows which file it is; see FillPicturesTarget.
                Tag = $"{TagSprSetFile}|{index}|{i}"
            });
    }

    /// <summary>One child per entry: what it is called, what it wants, and what became of it.</summary>
    private void BuildMissingFileChildren(TreeNode node,
        List<IGrouping<string, MissingFile>> rows, int index)
    {
        node.Nodes.Clear();
        if (index < 0 || index >= rows.Count) return;

        // Under 按文件 the row above is the file every entry here names, so the child leads with
        // the mod the entry sits in -- otherwise no mod name appears on this branch at all.
        var modFirst = _rowsBuiltAs == FileRowArrangement.ByFile;

        foreach (var entry in rows[index]
                     .OrderBy(m => m.InDisabledMod != null)
                     .ThenBy(m => modFirst ? m.ModName : m.FileName, StringComparer.OrdinalIgnoreCase))
        {
            // Under 按文件 the row above is the file this entry names, and every entry under it
            // names that same file -- it is what they were grouped by -- so saying it again here
            // put the identical name on every row of two sections.
            var text = modFirst
                ? entry.ModName + "    " + string.Format(L.T(_currentLang, "MissingEntryByFileRow"),
                    entry.EntryName, IdTypes.Label(entry.Type), entry.Id)
                : string.Format(L.T(_currentLang, "MissingEntryRow"),
                    entry.EntryName, IdTypes.Label(entry.Type), entry.Id, entry.FileName);

            if (entry.ModuleId.HasValue)
                text += "  " + string.Format(L.T(_currentLang, "MissingModulePreview"),
                    entry.ModuleId.Value, entry.ModuleName ?? "");

            if (entry.InDisabledMod != null)
                text += "  " + string.Format(L.T(_currentLang, "MissingInDisabled"), entry.InDisabledMod);

            // An object set nothing asks for is a line the author forgot to delete; its file being
            // missing costs nothing, and saying so is the difference between a list worth reading
            // and 204 rows that all look equally bad.
            if (entry.UsedByItems is { } wanted)
                text += "  " + string.Format(L.T(_currentLang,
                    wanted > 0 ? "MissingWantedBy" : "MissingWantedByNobody"), wanted);

            node.Nodes.Add(new TreeNode(text)
            {
                // The mod this entry sits in, and the database declaring it -- the file to open
                // when dealing with the entry. The missing file it names has no path to give.
                Tag = $"{TagMissingEntry}|{entry.ModName}|{entry.DatabaseFile}",
                ForeColor = entry.InDisabledMod == null ? _modTree.ForeColor : LostColour
            });
        }
    }


    /// <summary>The files of one set of mods, built when that node is opened.</summary>
    private void BuildOverlapModSetChildren(TreeNode node, int index, Color colour)
    {
        node.Nodes.Clear();
        if (index < 0 || index >= _overlapModSets.Count) return;
        // Arranged by file there is no folder row to carry the name, so each row says it; arranged
        // by mod the folder row above has said it already, unless that folder has several takers.
        var tags = ParseNodeTag(node);
        var sameWinner = !_fileByFileArrangement && tags.ElementAtOrDefault(2) == "1";
        if (_fileByFileArrangement)
        {
            foreach (var i in _overlapModSets[index]) node.Nodes.Add(OverlapFileNode(i, colour, null, null));
            return;
        }
        var owner = int.TryParse(tags.ElementAtOrDefault(3), out var m) && m >= 0 && m < _overlapLosses.Count
            ? _overlapLosses[m]
            : _overlapLosses.FirstOrDefault(l => l.Files.Any(f => _overlapModSets[index].Contains(f.Overlap)));
        foreach (var i in _overlapModSets[index])
            node.Nodes.Add(OverlapFileNode(i, colour, sameWinner
                ? ""
                : owner.Files?.FirstOrDefault(f => f.Overlap == i).Winner, owner.Mod));
    }

    /// <param name="owner">
    /// The mod whose section this row sits in, whose copy is the one to open. Null in the
    /// arrangements that list a path rather than a mod, where the winner's copy is the right one.
    /// </param>
    private TreeNode OverlapFileNode(int i, Color colour, string? winner, string? owner)
    {
        {
            var o = _overlapRows[i];
            var text = string.Format(L.T(_currentLang, "OverlapRow"),
                o.RelativePath, o.Mods.Count, o.DistinctContents,
                o.Versions.Count > 0 && o.Versions[0].Mods.Count > 0 ? o.Versions[0].Mods[0] : "");

            if (o.HandledBy != null)
                text = string.Format(L.T(_currentLang, "OverlapSplitRow"),
                    o.RelativePath, o.Mods.Count, o.DistinctContents, o.HandledBy);

            var switchedOff = o.Versions.Sum(v => v.DisabledMods.Count);
            if (switchedOff > 0)
                text += "  " + string.Format(L.T(_currentLang, "OverlapDisabledCount"), switchedOff);

            if (o.HandledBy != null && o.NotHandled.Count > 0)
                text += "  " + string.Format(L.T(_currentLang, "OverlapHandledPartly"),
                    o.HandledBy, o.NotHandled.Count);

            if (winner != null)
                text = winner.Length == 0
                    ? Path.GetFileName(o.RelativePath)
                    : string.Format(L.T(_currentLang, "OverlapFileLostRow"),
                        Path.GetFileName(o.RelativePath), winner);

            // With the path in front, the row names the file and the mod that takes it; how many
            // mods ship it and how many versions there are go in the columns.
            if (_fileByFileArrangement)
                text = string.Format(L.T(_currentLang, "OverlapFileLostRow"),
                    Path.GetFileName(o.RelativePath),
                    o.Versions.Count > 0 && o.Versions[0].Mods.Count > 0 ? o.Versions[0].Mods[0] : "");

            var rowColour = colour == OverlapWarnColour ? _modTree.ForeColor : colour;
            var segments = new List<RowSegment> { new(text, rowColour) };

            // The game's own file gets a short mark in the colour that stands for it, not the
            // sentence it used to carry: on a list where most rows had one, the sentence was the
            // row. The full wording is in the detail panel.
            if (o.BaseGameSize.HasValue)
                segments.Add(new RowSegment("  " + L.T(_currentLang,
                    o.Versions.Any(v => v.SameAsBaseGame) ? "OverlapVanillaSameShort" : "OverlapVanillaHasShort"),
                    VanillaColour));

            var node = new TreeNode(SegmentText(segments))
            {
                Tag = owner == null ? $"{TagOverlapFile}|{i}" : $"{TagOverlapFile}|{i}|{owner}",
                ForeColor = rowColour
            };
            _rowSegments[node] = segments;
            _fileRowNumbers[node] = (null, o.Mods.Count, o.DistinctContents);
            node.Nodes.Add(new TreeNode("...") { Tag = TagPlaceholder });
            return node;
        }
    }

    /// <summary>The game's own file, shown as one more holder of the version that matches it.</summary>
    private static readonly Color VanillaColour = Color.FromArgb(70, 110, 160);
    private static readonly Color ZebraColour = Color.FromArgb(244, 244, 244);
    private static readonly Color HoverColour = Color.FromArgb(229, 241, 251);
    private TreeNode? _hoverNode;
    private static readonly Color LostColour = Color.Gray;
    private static readonly Color OverlapWarnColour = Color.FromArgb(176, 96, 0);

    /// <summary>
    /// Losing the path is not the same as being left out of the game. Where a mod splits the file
    /// up, the mods it has split still reach the game through the copy written for them, and only
    /// the ones it missed lose out; and a version that is the game's own file byte for byte loses
    /// nothing by not being loaded.
    /// </summary>
    private static OverlapState StateOf(FileOverlap overlap, int position) => overlap.StateOf(position);

    private string OverlapVersionMark(FileOverlap overlap, FileVersion version, int position) =>
        OverlapVersionMark(overlap, version, position, out _);

    /// <param name="vanillaMark">
    /// The part about the game's own file, kept apart so the tree can draw it in the game's colour.
    /// </param>
    private string OverlapVersionMark(FileOverlap overlap, FileVersion version, int position,
        out string? vanillaMark)
    {
        vanillaMark = version.SameAsBaseGame ? L.T(_currentLang, "OverlapSameAsVanilla") : null;
        var marks = new List<string>();

        // Winning the path and being split up are separate things, and the first version of a
        // split file is usually both: the game reads it at the shared path, and the mods behind
        // it also have a file of their own.
        if (version.Mods.Count == 0)
        {
            marks.Add(L.T(_currentLang, "DisabledTag"));
            return string.Join(" ", marks);
        }
        if (position == 0) marks.Add(L.T(_currentLang, "OverlapWins"));
        if (overlap.HandledBy != null)
        {
            int split = version.Mods.Count(m => !overlap.NotHandled.Contains(m, StringComparer.OrdinalIgnoreCase));
            if (split == version.Mods.Count) marks.Add(L.T(_currentLang, "OverlapVersionSplit"));
            else if (split > 0)
                marks.Add(string.Format(L.T(_currentLang, "OverlapVersionSplitPartly"),
                    split, version.Mods.Count - split));
            else if (position > 0) marks.Add(L.T(_currentLang, "OverlapLoses"));
        }
        else if (position > 0) marks.Add(L.T(_currentLang, "OverlapLoses"));

        return string.Join(" ", marks);
    }

    /// <summary>
    /// How this version differs from the one the game loads, in that file kind's own terms:
    /// entries for an archive, skeletons for bone_data.bin, lines for a text file.
    /// </summary>
    private string? DescribeDifference(string winner, string other)
    {
        var summary = FileDifference.Between(other, winner);
        if (summary == null) return null;

        var key = summary.Kind switch
        {
            FileDifference.DiffKind.Archive => "DiffArchive",
            FileDifference.DiffKind.Skeleton => "DiffSkeleton",
            _ => "DiffText"
        };
        var text = string.Format(L.T(_currentLang, key), summary.Added, summary.Removed, summary.Changed);
        if (summary.Examples.Count > 0) text += "：" + string.Join("、", summary.Examples);
        return text;
    }

    /// <summary>Whether a mod's own work is being passed over here -- the only case worth acting on.</summary>
    private bool LosesSomething(FileOverlap overlap) =>
        overlap.LosesSomething(_currentResult?.OpdGeneratorInstalled == true);

    /// <summary>The mods whose version of this file is not in the game; see FileOverlap.StateOf.</summary>
    private IEnumerable<string> LosingMods(FileOverlap overlap) =>
        overlap.LosingMods(_currentResult?.OpdGeneratorInstalled == true);

    /// <summary>One child per version of the file, the one the game loads first.</summary>
    private void BuildOverlapVersionChildren(TreeNode node, int index)
    {
        node.Nodes.Clear();
        if (index < 0 || index >= _overlapRows.Count) return;

        var o = _overlapRows[index];
        for (int v = 0; v < o.Versions.Count; v++)
        {
            var version = o.Versions[v];
            // The mark already says this is the game's own file; naming it among the holders as
            // well said it twice and counted the game as one more mod.
            var holders = new List<string>(version.Mods);
            holders.AddRange(version.DisabledMods.Select(m => m + " " + L.T(_currentLang, "DisabledTag")));

            var colour = StateOf(o, v) switch
            {
                OverlapState.InGame => _modTree.ForeColor,
                OverlapState.VanillaContent => VanillaColour,
                _ => LostColour
            };

            // The mark says what became of this version; the part about the game's own file is
            // drawn in the game's colour even on a row that is otherwise about a mod.
            var mark = OverlapVersionMark(o, version, v, out var vanillaMark);
            var segments = new List<RowSegment>
            {
                new(string.Format(L.T(_currentLang, "OverlapVersionRow"),
                    v + 1, mark, version.Size, holders.Count, string.Join("、", holders)), colour)
            };
            if (vanillaMark != null) segments.Insert(1, new RowSegment(" " + vanillaMark, VanillaColour));

            var kid = new TreeNode(SegmentText(segments)) { Tag = $"{TagOverlapVersion}|{index}|{v}", ForeColor = colour };
            _rowSegments[kid] = segments;
            node.Nodes.Add(kid);
        }

        // The game's own file is one of the candidates; when no mod ships it unchanged it is
        // otherwise invisible, and the user cannot see what the path held before the mods.
        if (o.BaseGameSize.HasValue && !o.Versions.Any(v => v.SameAsBaseGame))
            node.Nodes.Add(new TreeNode(string.Format(L.T(_currentLang, "OverlapVanillaRow"),
                ScanEngine.BaseGameName, o.BaseGameSize.Value))
            {
                Tag = $"{TagOverlapVersion}|{index}|-1",
                ForeColor = VanillaColour
            });
    }

    /// <summary>The mods behind one overlapping path, in load order, with the one that wins first.</summary>
    private void ShowFileOverlapDetail(string[] tags)
    {
        try
        {
            if (tags.Length < 2 || !int.TryParse(tags[1], out var index)
                || index < 0 || index >= _overlapRows.Count)
            {
                ClearDetailPanel();
                return;
            }

            var o = _overlapRows[index];
            _detailTitle.Text = $"[{L.T(_currentLang, "OverlapTag")}] {o.RelativePath}";

            var lines = new List<string>
            {
                string.Format(L.T(_currentLang, "OverlapDetailCounts"), o.Mods.Count, o.DistinctContents),
                L.T(_currentLang, o.BaseGameSize.HasValue ? "OverlapDetailVanillaHas" : "OverlapDetailVanillaNone")
                    .Replace("{0}", o.BaseGameSize.GetValueOrDefault().ToString("N0")),
                "",
                L.T(_currentLang, "OverlapDetailOrder")
            };

            var root = _modsPathTextBox.Text;
            var winner = o.Versions.Count > 0 && o.Versions[0].Mods.Count > 0
                ? Path.Combine(root, o.Versions[0].Mods[0], o.RelativePath) : null;

            for (int v = 0; v < o.Versions.Count; v++)
            {
                var version = o.Versions[v];
                if (v > 0) lines.Add("");
                lines.Add(string.Format(L.T(_currentLang, "OverlapDetailVersion"),
                    v + 1, OverlapVersionMark(o, version, v), version.Size));

                // What is different about it, not just that it is. Read only for the row being
                // looked at: these are archives of tens of megabytes.
                var holder = version.Mods.FirstOrDefault() ?? version.DisabledMods.FirstOrDefault();
                if (v > 0 && winner != null && holder != null
                    && DescribeDifference(winner, Path.Combine(root, holder, o.RelativePath)) is { } difference)
                    lines.Add("        " + difference);
                foreach (var mod in version.Mods)
                    lines.Add("      " + mod + (o.HandledBy != null
                        && o.NotHandled.Contains(mod, StringComparer.OrdinalIgnoreCase)
                        ? "    " + L.T(_currentLang, "OverlapNotSplit") : ""));
                foreach (var mod in version.DisabledMods)
                    lines.Add("      " + mod + "    " + L.T(_currentLang, "DisabledTag"));
            }

            if (o.BaseGameSize.HasValue && !o.Versions.Any(v => v.SameAsBaseGame))
                lines.Add(string.Format(L.T(_currentLang, "OverlapVanillaRow"),
                    ScanEngine.BaseGameName, o.BaseGameSize.Value));

            if (o.HandledBy != null)
            {
                lines.Add("");
                lines.Add(string.Format(L.T(_currentLang, "OverlapDetailHandled"), o.HandledBy));
                if (o.NotHandled.Count > 0)
                    lines.Add(string.Format(L.T(_currentLang, "OverlapDetailNotHandled"),
                        string.Join("、", o.NotHandled)));
            }

            _detailStats.Text = string.Join(Environment.NewLine, lines);
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] ShowFileOverlapDetail: {ex.Message}");
        }
    }

    /// <summary>
    /// A path relative to the mods root with the mod's own folder taken off the front, which is
    /// what 按文件 leads a row with. A path that does not start with the mod folder is handed back
    /// whole rather than cut at a guessed length.
    /// </summary>
    private static string PathInsideMod(string relativePath, string modName) =>
        relativePath.StartsWith(modName, StringComparison.OrdinalIgnoreCase)
            ? relativePath[modName.Length..].TrimStart('\\', '/')
            : relativePath;

    /// <returns>What the rows put on the page stand for: mod names under 按Mod, paths under 按文件.</returns>
    private List<string> AddVanillaCopyWarning(FileRowArrangement arrangement)
    {
        _vanillaRows = new List<VanillaReplacement>();
        var list = _currentResult?.VanillaReplacements;
        if (list == null) return new();

        _vanillaRows = VanillaCopiesWorthReporting(list)
            .Where(v => !FilesTabActive || (FileSearchMatches(v.ModName, v.RelativePath)
                                            && VanillaCopyVisible(v)))
            .ToList();

        // 按文件 is read down a column of paths, so the paths have to be in order. 按Mod leads
        // with the files worth acting on. One switch decides, the rows are the same either way.
        _vanillaRows = arrangement == FileRowArrangement.ByFile
            ? _vanillaRows
                .OrderBy(v => PathInsideMod(v.RelativePath, v.ModName), StringComparer.OrdinalIgnoreCase)
                .ThenBy(v => v.ModName, StringComparer.OrdinalIgnoreCase)
                .ToList()
            : _vanillaRows
                .OrderBy(v => v.SameAsBaseGameFile)
                .ThenByDescending(v => v.IdenticalToVanilla)
                .ThenBy(v => v.ModName, StringComparer.OrdinalIgnoreCase)
                .ToList();

        var hits = _vanillaRows.Select(v => arrangement == FileRowArrangement.ByFile
            ? PathInsideMod(v.RelativePath, v.ModName) : v.ModName).ToList();

        var root = FileHeading(string.Format(L.T(_currentLang, "VanillaCopyHeader"), _vanillaRows.Count),
                               OverlapWarnColour, _vanillaRows.Count == 0, $"{TagVanillaRoot}|*");

        if (arrangement == FileRowArrangement.ByFile)
        {
            for (int i = 0; i < _vanillaRows.Count; i++)
                AddFirstLevelRow(root, VanillaFileNode(i, withMod: true), FileRowKind.File);
        }
        else
        {
            // One row per mod, its files under it. The mods keep the order of their most telling
            // file, which is the order the rows were sorted in above.
            foreach (var mod in Enumerable.Range(0, _vanillaRows.Count)
                         .GroupBy(i => _vanillaRows[i].ModName, StringComparer.OrdinalIgnoreCase))
            {
                _vanillaMods.Add(mod.Key);
                var files = mod.ToList();
                var switchedOff = files.All(i => !_vanillaRows[i].Enabled);
                var text = string.Format(L.T(_currentLang, "VanillaModRow"), mod.Key, files.Count);
                if (switchedOff) text += "  " + L.T(_currentLang, "DisabledTag");
                var modNode = new TreeNode(text)
                {
                    Tag = $"{TagVanillaMod}|{_vanillaMods.Count - 1}",
                    ForeColor = switchedOff ? Color.Gray : _modTree.ForeColor
                };
                _fileRowNumbers[modNode] = (files.Count, null, null);
                foreach (var i in files) modNode.Nodes.Add(VanillaFileNode(i, withMod: false));
                AddFirstLevelRow(root, modNode, FileRowKind.Mod);
            }
        }

        _modTree.Nodes.Add(root);
        return hits;
    }

    /// <summary>
    /// One file of ⚠ 重复游戏本体数据的数据库. Under 按文件 the row names its mod after the path; under
    /// 按Mod it sits under the mod's own row, so the mod is not named again.
    /// </summary>
    private TreeNode VanillaFileNode(int i, bool withMod)
    {
        var v = _vanillaRows[i];
        var inside = PathInsideMod(v.RelativePath, v.ModName);
        var text = v.SameAsBaseGameFile
            ? withMod
                ? string.Format(L.T(_currentLang, "VanillaWholeFileByFileRow"), inside, v.ModName)
                : string.Format(L.T(_currentLang, "VanillaWholeFileFileRow"), inside)
            : withMod
                ? string.Format(L.T(_currentLang, "VanillaCopyByFileRow"), inside, v.ModName,
                    v.TotalEntries, v.IdenticalToVanilla, v.RealEdits)
                : string.Format(L.T(_currentLang, "VanillaCopyFileRow"), inside,
                    v.TotalEntries, v.IdenticalToVanilla, v.RealEdits);

        if (v.WholeFileReplacement) text += "  " + L.T(_currentLang, "WholeFileTag");
        if (!v.Enabled) text += "  " + L.T(_currentLang, "DisabledTag");

        var node = new TreeNode(text) { Tag = $"{TagVanillaFile}|{i}" };
        if (!v.Enabled) node.ForeColor = Color.Gray;
        else if (v.SameAsBaseGameFile) node.ForeColor = VanillaColour;
        else if (v.RealEdits == 0) node.ForeColor = Color.FromArgb(176, 96, 0);
        return node;
    }

    /// <summary>
    /// Load order from the game root's config.toml. DivaModManager rewrites that file on every
    /// build: it lists only the enabled mods, in the order shown in its window, appending newly
    /// installed ones at the end, and earlier in the array wins. A mod missing from it (disabled
    /// ones are never written) gets no position and falls back to folder-name order.
    /// </summary>
    private Dictionary<string, int> LoadModPriority()
    {
        var order = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var gameDir = ScanEngine.TryFindGameDirectory(_modsPathTextBox.Text);
            if (gameDir == null) return order;

            var path = Path.Combine(gameDir, "config.toml");
            if (!File.Exists(path)) return order;

            var text = File.ReadAllText(path);
            var at = text.IndexOf("priority", StringComparison.OrdinalIgnoreCase);
            if (at < 0) return order;

            int i = 0;
            foreach (System.Text.RegularExpressions.Match m in
                     System.Text.RegularExpressions.Regex.Matches(text[at..], "\"([^\"]*)\""))
            {
                var name = m.Groups[1].Value;
                if (name.Length > 0 && !order.ContainsKey(name)) order[name] = i++;
            }
        }
        catch
        {
            // The load order is a nicety here; a redraw must not fail because it is unreadable.
        }
        return order;
    }

    private void ShowVanillaCopyDetail(string[] tags)
    {
        try
        {
            if (tags.Length < 2 || !int.TryParse(tags[1], out var index)
                || index < 0 || index >= _vanillaRows.Count)
            {
                ClearDetailPanel();
                return;
            }

            var v = _vanillaRows[index];
            _detailTitle.Text = $"[{L.T(_currentLang, "VanillaCopyTag")}] {v.ModName} / {Path.GetFileName(v.RelativePath)}";

            var lines = v.SameAsBaseGameFile
                ? new List<string> { L.T(_currentLang, "VanillaWholeFileDetail"), v.RelativePath }
                : new List<string>
                {
                    string.Format(L.T(_currentLang, "VanillaDetailCounts"),
                        v.TotalEntries, v.IdenticalToVanilla, v.RealEdits),
                    v.RelativePath
                };

            if (v.RealEdits == 0)
                lines.Add(L.T(_currentLang, "VanillaNoRealEdits"));

            // Only a file named like a vanilla one competes for the vanilla path; the additive
            // form is merged, so several mods can carry copies without displacing each other.
            if (v.WholeFileReplacement)
            {
                var mine = Path.GetFileName(v.RelativePath);
                var rivals = _vanillaRows
                    .Where(o => o.WholeFileReplacement && o.Enabled
                        && string.Equals(Path.GetFileName(o.RelativePath), mine, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (rivals.Count > 1)
                {
                    var priority = LoadModPriority();
                    int Rank(VanillaReplacement r) =>
                        priority.TryGetValue(r.ModName, out var p) ? p : int.MaxValue;

                    var ranked = rivals.OrderBy(Rank)
                        .ThenBy(r => r.ModName, StringComparer.OrdinalIgnoreCase).ToList();

                    lines.Add(string.Format(L.T(_currentLang, "VanillaRivals"), ranked.Count));
                    for (int i = 0; i < ranked.Count; i++)
                    {
                        var r = ranked[i];
                        var rank = priority.TryGetValue(r.ModName, out var p) ? p.ToString() : "-";
                        var mark = i == 0 ? L.T(_currentLang, "VanillaWinner") : L.T(_currentLang, "VanillaLoser");
                        lines.Add($"    {mark} #{rank}  {r.ModName}  ({L.T(_currentLang, "VanillaRealEditsShort")} {r.RealEdits})");
                    }
                    lines.Add(L.T(_currentLang, "VanillaFragile"));
                }
            }

            _detailStats.Text = string.Join(Environment.NewLine, lines);

        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] ShowVanillaCopyDetail: {ex.Message}");
            ClearDetailPanel();
        }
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
                $"{ConflictLabel(conflict.Type, conflict.Id, conflict.Name)}"
                + $"  ({conflict.Parties.Count} {L.T(_currentLang, "ModCountSuffix")})");
            idNode.Tag = $"{TagConflictGroup}|{conflict.Type}|{conflict.Id}";

            // Add a placeholder node so the expand arrow is visible
            idNode.Nodes.Add(new TreeNode("...") { Tag = TagPlaceholder });

            // Compute initial parent state from the checked keys
            int checkedCount = 0, selectableCount = 0;
            foreach (var party in conflict.Parties)
            {
                if (string.Equals(party.ModName, ScanEngine.BaseGameName, StringComparison.Ordinal)) continue;
                if (!IsRowVisible(party.ModName, conflict.Type, conflict.Id)) continue;

                selectableCount++;
                if (_ticks.Contains((party.ModName, conflict.Type, conflict.Id)))
                    checkedCount++;
            }

            // Nothing here the user could tick: the filters or the ignore list hide every
            // mod, and the base game on its own is not a row worth showing.
            if (selectableCount == 0) continue;

            if (checkedCount == 0)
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
    /// One row per other mod claiming this ID. These rows carry no checkbox: ticking stays
    /// "this mod gives up the ID", and a row that is both tickable itself and full of tickable
    /// children would make the parent's tri-state meaningless. Repairing one of them is done
    /// from the row, which is the whole point -- "repair the opponent" used to pick the first
    /// one silently.
    /// </summary>
    private void BuildOpponentChildren(TreeNode conflictNode, string[] tags)
    {
        try
        {
            if (tags.Length < 4) return;
            var selfMod = tags[1];
            if (!Enum.TryParse<DbIdType>(tags[2], out var type) || !int.TryParse(tags[3], out var id)) return;
            if (_conflictById == null || !_conflictById.TryGetValue((type, id), out var conflict)) return;

            var ignoredSet = _currentResult?.Inventory.IgnoredConflicts ?? new();
            var kids = new List<TreeNode>(conflict.Parties.Count);

            foreach (var party in conflict.Parties)
            {
                if (string.Equals(party.ModName, selfMod, StringComparison.OrdinalIgnoreCase)) continue;

                var isBase = string.Equals(party.ModName, ScanEngine.BaseGameName, StringComparison.Ordinal);
                var ignored = !isBase
                    && (ignoredSet.Contains(IgnoredModKey(party.ModName))
                        || ignoredSet.Contains(IgnoredConflictKey(party.ModName, type.ToString(), id)));

                var segments = isBase
                    ? new List<RowSegment> { new($"{L.T(_currentLang, "BaseGameParty")}  ({L.T(_currentLang, "BaseGameNotRepairable")})", Color.Gray) }
                    : ModSegments(party.ModName, type, id);

                var kid = new TreeNode(SegmentText(segments))
                {
                    Tag = $"{TagOpponent}|{party.ModName}|{type}|{id}|{selfMod}|{tags[5]}|{(ignored ? "1" : "0")}",
                    StateImageIndex = -1
                };
                _rowSegments[kid] = segments;

                if (isBase) kid.ForeColor = Color.Gray;
                if (ignored && _strikeoutFont != null) kid.NodeFont = _strikeoutFont;

                kids.Add(kid);
            }

            conflictNode.Nodes.Clear();
            if (kids.Count > 0) conflictNode.Nodes.AddRange(kids.ToArray());
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] BuildOpponentChildren: {ex.Message}");
        }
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
                if (!isBase && !IsRowVisible(party.ModName, conflict.Type, conflict.Id)) continue;

                // Same markers and the same colours as everywhere else: a party row here and
                // an opponent row under a mod describe the same thing.
                var segments = isBase
                    ? new List<RowSegment> { new($"{L.T(_currentLang, "BaseGameParty")}  ({L.T(_currentLang, "BaseGameNotRepairable")})", Color.Gray) }
                    : ModSegments(party.ModName, conflict.Type, conflict.Id);
                var label = SegmentText(segments);

                // The opponent field must name a real other party: "repair opponent"
                // resolves its target from it, and hardcoding the base game here
                // pointed every row at vanilla data.
                var opponent = conflict.Parties.FirstOrDefault(p =>
                    !string.Equals(p.ModName, party.ModName, StringComparison.OrdinalIgnoreCase));

                var kid = new TreeNode(label);
                _rowSegments[kid] = segments;
                kid.Tag = $"{TagConflict}|{party.ModName}|{conflict.Type}|{conflict.Id}|{opponent?.ModName ?? ""}|{opponent?.RelativePath ?? ""}|{(ignored ? "1" : "0")}";
                if (isBase) kid.ForeColor = Color.Gray;

                // Ignored rows are struck through; grey is reserved for disabled mods
                if (ignored && !isBase && _strikeoutFont != null)
                    kid.NodeFont = _strikeoutFont;

                kid.StateImageIndex = StateImageFor(kid);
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
        string Name, List<ConflictDetail> Details, List<ConflictDetail> Visible, int IdCount, int OpponentCount);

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
            var visible = VisibleDetails(kvp.Key, kvp.Value);
            list.Add(new ModStats(kvp.Key, kvp.Value, visible,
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
            case SortMode.ReleaseDateNewest:
            case SortMode.ReleaseDateOldest:
            {
                // Mods with no resolvable date sink to the bottom in both directions: they
                // carry no information, so they should not crowd either end of the list.
                var meta = _currentResult?.Inventory.ModMeta;
                var newestFirst = mode == SortMode.ReleaseDateNewest;
                list.Sort((a, b) =>
                {
                    DateTime? da = null, dbv = null;
                    if (meta != null)
                    {
                        if (meta.TryGetValue(a.Name, out var ma)) da = ma.ReleaseDate;
                        if (meta.TryGetValue(b.Name, out var mb)) dbv = mb.ReleaseDate;
                    }
                    if (da == null && dbv == null)
                        return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                    if (da == null) return 1;
                    if (dbv == null) return -1;
                    int cmp = newestFirst ? dbv.Value.CompareTo(da.Value) : da.Value.CompareTo(dbv.Value);
                    return cmp != 0 ? cmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                });
                break;
            }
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

    private List<ConflictDetail> VisibleDetails(string modName, List<ConflictDetail> details)
    {
        var visible = new List<ConflictDetail>(details.Count);
        foreach (var d in details)
            if (IsRowVisible(modName, d.Type, d.Id))
                visible.Add(d);
        return visible;
    }

    /// <summary>
    /// The one place that decides whether a (mod, type, id) row exists on screen. The tree,
    /// the per-row counts, the parent tick state, select-all and smart select all ask this,
    /// so they cannot disagree about what is shown -- the mismatches seen before came from
    /// each of them re-deriving the ignore rule on its own.
    /// </summary>
    private bool IsRowVisible(string modName, DbIdType type, int id)
    {
        if (_typeFilter != null && _typeFilter != IdTypes.ColumnOf(type)) return false;
        if (_categoryFilter != null && CategoryOf(modName) != _categoryFilter) return false;
        if (_nameFilter != null && !_nameFilter.Contains(modName)) return false;
        return _showIgnoredCheck.Checked || !IsIgnored(modName, type, id);
    }

    /// <summary>Whether the user set this side of a clash aside, by itself or with its whole mod.</summary>
    private bool IsIgnored(string modName, DbIdType type, int id)
    {
        var ignoredSet = _currentResult?.Inventory.IgnoredConflicts;
        if (ignoredSet == null || ignoredSet.Count == 0) return false;
        return ignoredSet.Contains(IgnoredModKey(modName))
            || ignoredSet.Contains(IgnoredConflictKey(modName, type.ToString(), id));
    }

    /// <summary>Whether this side of a clash holds the base game's own entry, edited; see ConflictItem.EditsBaseGame.</summary>
    private bool EditsBaseGame(string modName, DbIdType type, int id) =>
        _conflictById != null && _conflictById.TryGetValue((type, id), out var conflict)
        && conflict.Parties.FirstOrDefault(p => string.Equals(p.ModName, modName, StringComparison.OrdinalIgnoreCase)) is { } side
        && conflict.EditsBaseGame(side);

    private ModCategory CategoryOf(string modName)
    {
        var meta = _currentResult?.Inventory.ModMeta;
        return meta != null && meta.TryGetValue(modName, out var m) ? m.Category : ModCategory.Unknown;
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
    /// <summary>A hairline between two groups of controls in one strip.</summary>
    private Control Separator() => new Panel
    {
        Width = 1,
        Height = (int)Math.Round(20 * DeviceDpi / 96.0),
        Margin = new Padding(8, 6, 8, 3),
        BackColor = SystemColors.ControlDark
    };

    private void ToggleLog()
    {
        _mainSplit.Panel2Collapsed = !_mainSplit.Panel2Collapsed;
        UpdateLogToggleText();
    }

    private void UpdateLogToggleText() =>
        _logToggleButton.Text = L.T(_currentLang, _mainSplit.Panel2Collapsed ? "ShowLog" : "HideLog");

    /// <summary>
    /// The pages hold one tree between them, and each remembers how it was last arranged: the
    /// second radio means "by ID" among conflicts and "by file" among files.
    /// </summary>
    private void Tabs_SelectedIndexChanged(object? sender, EventArgs e)
    {
        var page = _tabs.SelectedTab;
        if (page == null || _treeSplit.Parent == page) return;

        _switchingTabs = true;
        SuspendLayout();
        try
        {
            if (_treeSplit.Parent == _tabConflicts) _conflictByIdArrangement = _viewByIdRadio.Checked;
            else _fileByFileArrangement = _viewByIdRadio.Checked;

            _treeSplit.Parent?.Controls.Remove(_treeSplit);
            page.Controls.Add(_treeSplit);

            var wanted = page == _tabFiles ? _fileByFileArrangement : _conflictByIdArrangement;
            if (wanted) _viewByIdRadio.Checked = true; else _viewByModRadio.Checked = true;

            _nameSearchBar.Visible = page != _tabFiles;
            _fileSearchBar.Visible = page == _tabFiles;

            ApplyTabVisibility();
            UpdateUILanguage();
        }
        finally
        {
            ResumeLayout(true);
            _switchingTabs = false;
        }

        // The box means different things on the two pages, so the switch re-runs the search
        // rather than leaving the other page's matches behind.
        if (_currentResult != null) ApplyNameSearch();
    }

    private bool FilesTabActive => _tabs.SelectedTab == _tabFiles;

    /// <summary>
    /// Both kinds of finding are counted on their tab, so neither is hidden behind the other.
    /// </summary>
    private void UpdateTabCounts()
    {
        var conflicts = _currentResult?.Conflicts.Count ?? 0;
        _tabConflicts.Text = conflicts > 0
            ? $"{L.T(_currentLang, "TabConflicts")} ({conflicts})"
            : L.T(_currentLang, "TabConflicts");

        // How many mods this page is about, not how many rows it holds: 864 / 388 / 50 says
        // nothing about whether anything needs doing. It is the mods under the page's warnings
        // with the search box empty, so opening the page shows that many to look at.
        var affected = ModsUnderFileWarnings();

        _tabFiles.Text = affected.Count > 0
            ? string.Format(L.T(_currentLang, "TabFilesCount"), L.T(_currentLang, "TabFiles"), affected.Count)
            : L.T(_currentLang, "TabFiles");
    }

    /// <summary>
    /// Only what the page in front can act on. Repairing, ignoring and ticking belong to numbered
    /// conflicts; the file findings have nothing to repair, so their controls would be furniture.
    /// </summary>
    private void ApplyTabVisibility()
    {
        var files = FilesTabActive;
        _batchToolbar.Visible = !files;
        _sortLabel.Visible = _sortCombo.Visible = !files;
        _filterLabel.Visible = _typeFilterCombo.Visible = _categoryFilterCombo.Visible = !files;
        // 显示忽略项 belongs to 编号冲突 only: 忽略这一项（不再列出） is not offered on the file
        // page, so there is nothing for the box to bring back there. See FilePageUsesIgnoreList.
        _showIgnoredCheck.Visible = !files;
        // A mod's entry that repeats the base game word for word only decides whether it holds an
        // ID, which is the conflict page's business; the file page compares against the base game
        // either way, so the box changes nothing there.
        _hideVanillaCopiesCheck.Visible = !files;
        // Both pages have columns now, each with its own headings.
        _columnHeader.Visible = true;
        _columnHeader.Invalidate();
    }

    /// <summary>
    /// Sprite sets, by what makes two of them the same entry, to the mods holding them. Read anew
    /// for every smart select or box click, and handed down as a Lazy so one operation reads the
    /// mods at most once: reading small databases is cheap, and nothing else keeps this around
    /// -- the scan drops entries that are identical everywhere, which is exactly the case here.
    ///
    /// It was kept in a field from the first smart select until the window closed, so a repair or
    /// a newly installed mod in between was not seen.
    /// </summary>
    private Dictionary<string, List<string>> ReadSpriteOwners()
    {
        var owners = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var root = _modsPathTextBox.Text;
        if (!Directory.Exists(root)) return owners;

        var parser = new DbParser();
        foreach (var modDir in Directory.EnumerateDirectories(root))
        {
            var mod = Path.GetFileName(modDir);
            foreach (var db in ModFileCopies.Find(modDir, "2d", "mod_spr_db.bin"))
            {
                Dictionary<(DbIdType Type, int Id), EntryFingerprint>? prints;
                try { prints = parser.Parse(db, withFingerprints: true).Fingerprints; }
                catch { continue; }
                if (prints == null) continue;

                foreach (var ((type, id), print) in prints)
                {
                    if (type != DbIdType.Sprite) continue;
                    var key = $"{id}|{print.Full}";
                    if (!owners.TryGetValue(key, out var list)) owners[key] = list = new List<string>();
                    if (!list.Contains(mod, StringComparer.OrdinalIgnoreCase)) list.Add(mod);
                }
            }
        }
        return owners;
    }

    /// <summary>
    /// Whether moving this mod off a module number would rename a preview entry that another mod
    /// holds word for word, leaving that one behind on the old name.
    /// </summary>
    private bool RenameWouldStrandACopy(string mod, int id, Lazy<Dictionary<string, List<string>>> spriteOwners)
    {
        var dbs = ModFileCopies.Find(Path.Combine(_modsPathTextBox.Text, mod), "2d", "mod_spr_db.bin");
        if (dbs.Count == 0) return false;

        var owners = spriteOwners.Value;
        var wanted = new[] { $"SPR_SEL_MD{id}CMN", $"SPR_CMNITM_THMB{id}" };
        var parser = new DbParser();
        foreach (var db in dbs)
        {
            Dictionary<(DbIdType Type, int Id), EntryFingerprint>? prints;
            try { prints = parser.Parse(db, withFingerprints: true).Fingerprints; }
            catch { continue; }
            if (prints == null) continue;

            foreach (var ((type, setId), print) in prints)
            {
                if (type != DbIdType.Sprite) continue;
                var name = print.Full.Split('\u0001').FirstOrDefault() ?? "";
                if (!wanted.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                if (owners.TryGetValue($"{setId}|{print.Full}", out var holders) && holders.Count > 1) return true;
            }
        }
        return false;
    }

    private void ViewRadio_CheckedChanged(object? sender, EventArgs e)
    {
        if (_switchingTabs) return;
        if (FilesTabActive) _fileByFileArrangement = _viewByIdRadio.Checked;
        else _conflictByIdArrangement = _viewByIdRadio.Checked;
        if (_currentResult != null) Timed("PopulateConflictTree", PopulateConflictTree);
    }

    /// <summary>
    /// Build the checkbox images: unchecked / checked / mixed, and a greyed one for a clash
    /// that is waiting on the review window.
    /// </summary>
    private void BuildStateImages()
    {
        var size = (int)Math.Round(16 * DeviceDpi / 96.0);
        var list = new ImageList { ImageSize = new Size(size, size), ColorDepth = ColorDepth.Depth32Bit };
        var states = new[]
        {
            CheckBoxState.UncheckedNormal,
            CheckBoxState.CheckedNormal,
            CheckBoxState.MixedNormal,
            CheckBoxState.UncheckedDisabled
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
                widest = Math.Max(widest, TextRenderer.MeasureText(IdTypes.ColumnLabel(t), headerFont).Width);

            // Room for the heading, a five-digit count, and breathing space either side
            int digits = TextRenderer.MeasureText("88888", Font).Width;
            ColWidth = Math.Max(widest, digits) + 20;
        }
        catch { /* keep the defaults if measuring fails */ }
    }

    private void ColumnHeader_Paint(object? sender, PaintEventArgs e)
    {
        try
        {
            e.Graphics.Clear(SystemColors.Control);

            int colX = ColumnStripLeft();
            int textH = Font.Height;
            int y = Math.Max(0, (_columnHeader.Height - textH) / 2);

            using var headerFont = new Font(Font.FontFamily, Font.Size - 0.5f, FontStyle.Bold);
            // 按文件 puts a path in the first column, so the heading says 文件 rather than
            // Mod 名称. The conflict page is unaffected: it leads with the mod either way.
            var nameHeading = L.T(_currentLang,
                FilesTabActive && _fileByFileArrangement ? "ColFile" : "ColModName");
            if (FilesTabActive && _fileSortColumn < 0)
                nameHeading += _fileSortDescending ? " ▼" : " ▲";
            TextRenderer.DrawText(e.Graphics, nameHeading, headerFont,
                new Rectangle(4, y, (colX < 0 ? _columnHeader.Width : colX) - 8, textH),
                FilesTabActive && _fileHeaderHot == -1 ? SystemColors.HotTrack : SystemColors.ControlText,
                TextFormatFlags.Left | TextFormatFlags.EndEllipsis);

            // The rows drop the columns at the same width, so the heading must go with them.
            if (colX < 0)
            {
                using var edge = new Pen(SystemColors.ControlDark);
                e.Graphics.DrawLine(edge, 0, _columnHeader.Height - 1, _columnHeader.Width, _columnHeader.Height - 1);
                return;
            }

            var headings = FilesTabActive
                ? FileColumnKeys.Select(k => L.T(_currentLang, k)).ToArray()
                : ColumnTypes.Select(IdTypes.ColumnLabel).ToArray();
            for (int i = 0; i < headings.Length; i++)
            {
                var cell = ColumnCell(colX, i, y, textH);
                if (cell.Left < 0 || cell.Left > _columnHeader.Width) continue;

                var heading = FilesTabActive && i == _fileSortColumn
                    ? headings[i] + (_fileSortDescending ? " ▼" : " ▲")
                    : headings[i];
                TextRenderer.DrawText(e.Graphics, heading, headerFont,
                    cell, FilesTabActive && i == _fileHeaderHot ? SystemColors.HotTrack : SystemColors.ControlText,
                    TextFormatFlags.Right | TextFormatFlags.EndEllipsis);
            }

            using var pen = new Pen(SystemColors.ControlDark);
            e.Graphics.DrawLine(pen, 0, _columnHeader.Height - 1, _columnHeader.Width, _columnHeader.Height - 1);
        }
        catch { /* drawing must never throw */ }
    }

    private void DrawSegments(Graphics g, List<RowSegment> segments, Font font,
        Rectangle bounds, Color fore, bool selected) =>
        RowPainter.Draw(g, segments, font, MonoFont, bounds, fore, selected);

    /// <summary>
    /// How a row with no segments is both measured and drawn. The two have to agree: measuring
    /// with NoPadding and drawing without it left the rectangle narrower than the text needs,
    /// and the last characters were cut off with an ellipsis.
    /// </summary>
    private const TextFormatFlags PlainRowFlags =
        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;

    private void ModTree_DrawNode(object? sender, DrawTreeNodeEventArgs e)
    {
        try
        {
            if (e.Node == null) return;

            var tags = ParseNodeTag(e.Node);
            var isModRow = tags.Length > 1 && tags[0] == TagMod;
            var multiSelected = _selectedRows.Contains(e.Node) && e.Node != _modTree.SelectedNode;

            // Only mod rows carry the column strip, and only they need the name clipped short
            // of it. This handler runs before the control paints the text, so a name left to
            // the control is drawn over the numbers -- which is what made the columns look
            // like they vanished once the window was narrow enough for the two to meet.
            int stripLeft = isModRow ? ColumnStripLeft() : -1;
            _rowSegments.TryGetValue(e.Node, out var segments);

            // The control draws its own text without NoPrefix, so an ampersand in it is taken
            // for a mnemonic and eaten: body harness & nipple piercing came out as body
            // harness _nipple piercing. Those rows are drawn here instead, where NoPrefix is
            // passed; every other row keeps the default path.
            var hasAmpersand = e.Node.Text.Contains('&');
            if (!multiSelected && stripLeft < 0 && segments == null && !hasAmpersand)
            {
                // Nothing to clip: let the control draw as before. Only the text is ours in
                // OwnerDrawText mode, but hand-drawing more than that made the expander and
                // the checkbox overlap, so this stays the default path.
                e.DrawDefault = true;
            }
            else
            {
                e.DrawDefault = false;

                var textRight = stripLeft > 0 ? Math.Min(e.Bounds.Right, stripLeft - 6) : e.Bounds.Right;
                // e.Bounds is as wide as the control measured the text, and it measured it with
                // the ampersand eaten -- so drawing the real text inside those bounds clipped the
                // last characters off with an ellipsis. Measured again here, the way it is drawn.
                if (hasAmpersand && stripLeft < 0)
                    textRight = Math.Min(_modTree.ClientRectangle.Right,
                        e.Bounds.Left + TextRenderer.MeasureText(e.Graphics, e.Node.Text,
                            e.Node.NodeFont ?? _modTree.Font,
                            new Size(int.MaxValue, e.Bounds.Height),
                            PlainRowFlags).Width + 8);
                var textRect = new Rectangle(e.Bounds.Left, e.Bounds.Top,
                    Math.Max(0, textRight - e.Bounds.Left), e.Bounds.Height);

                var selected = multiSelected || e.Node == _modTree.SelectedNode;
                // Alternating rows are banded faintly: with the numbers out at the right edge,
                // the eye needs something to follow across the gap.
                var hovered = !selected && ReferenceEquals(e.Node, _hoverNode);
                var band = !selected && !hovered
                           && e.Node.Bounds.Top / Math.Max(1, e.Node.Bounds.Height) % 2 == 1;
                using (var bg = new SolidBrush(selected ? SystemColors.Highlight
                           : hovered ? HoverColour : band ? ZebraColour : _modTree.BackColor))
                    e.Graphics.FillRectangle(bg, textRect);

                var font = e.Node.NodeFont ?? _modTree.Font;
                var fore = selected ? SystemColors.HighlightText
                    : e.Node.ForeColor.IsEmpty ? _modTree.ForeColor : e.Node.ForeColor;

                if (segments == null)
                {
                    // NoPrefix, or an ampersand in a mod name is eaten as a mnemonic: body
                    // harness & nipple piercing was drawn as body harness _nipple piercing.
                    // DrawSegments already passes it, which is why only the plain rows were wrong.
                    TextRenderer.DrawText(e.Graphics, e.Node.Text, font, textRect, fore,
                        PlainRowFlags | TextFormatFlags.EndEllipsis);
                }
                else
                {
                    DrawSegments(e.Graphics, segments, font, textRect, fore, selected);
                }
            }

            if (isModRow) DrawModColumns(e, tags[1]);
            else if (FilesTabActive) DrawFileColumns(e);
        }
        catch { /* drawing must never throw */ }
    }

    /// <summary>
    /// Draw the column strip on the right side of a Mod row. The system already drew
    /// the row, so we only add the colored number columns at the right.
    /// OwnerDrawText mode: e.Bounds covers only text area, but e.Graphics clips are not
    /// limited to it, so we can draw in the full row area using e.Node.Bounds.
    /// </summary>
    /// <summary>
    /// Left edge of the column strip, or -1 when the tree is too narrow to show both a
    /// readable mod name and the columns. The header and the rows must agree on this, so
    /// both measure against the tree rather than against their own control.
    /// </summary>
    private int ColumnStripLeft()
    {
        int colsWidth = (FilesTabActive ? FileColumnKeys.Length : ColumnTypes.Length) * ColWidth;
        int left = _modTree.ClientSize.Width - colsWidth - 8;
        return left < MinNameWidth ? -1 : left;
    }

    private const int MinNameWidth = 160;

    /// <summary>
    /// Which column the file page is sorted by: -1 for the name, otherwise the index into
    /// <see cref="FileColumnKeys"/>. The page had no ordering of its own at all -- each section
    /// was built in whatever order suited it and stayed that way.
    /// </summary>
    private int _fileSortColumn = 0;
    private bool _fileSortDescending = true;

    /// <summary>The column the pointer is over in the header strip, or -2 for none.</summary>
    private int _fileHeaderHot = -2;

    /// <summary>Which column heading the point x falls in: -1 for the name, -2 for nowhere.</summary>
    private int FileColumnAt(int x)
    {
        var colX = ColumnStripLeft();
        if (colX < 0) return x >= 0 ? -1 : -2;
        if (x < colX) return -1;
        for (int i = 0; i < FileColumnKeys.Length; i++)
        {
            var cell = ColumnCell(colX, i, 0, 1);
            if (x >= cell.Left - 10 && x < cell.Right + 10) return i;
        }
        return -2;
    }

    private void ColumnHeader_Click(object? sender, MouseEventArgs e)
    {
        if (!FilesTabActive) return;
        var column = FileColumnAt(e.X);
        if (column == -2) return;

        // Clicking the column already sorted on turns it round; a different column starts from
        // the order that reads as "most first" for what it holds -- biggest number, or A to Z.
        if (column == _fileSortColumn) _fileSortDescending = !_fileSortDescending;
        else { _fileSortColumn = column; _fileSortDescending = column >= 0; }

        _columnHeader.Invalidate();
        PopulateConflictTree();
    }

    /// <summary>
    /// Put one branch's rows in the order the header asks for. Called wherever file-page rows are
    /// built, including the branches built on expand, so a row that appears later is in the same
    /// order as the ones already on screen.
    ///
    /// A row with no number under the sorted column keeps its place among the numbered ones by
    /// counting as nothing, and ties fall back to the name -- otherwise two equal rows would swap
    /// places between one rebuild and the next for no reason the user can see.
    /// </summary>
    private void SortFileRows(TreeNodeCollection rows)
    {
        // Sections are a running order, not a list of rows: the module breaks come before the
        // sprite entries and the orphaned object sets because that is how much each one costs.
        // Sorting them by the file column put the harmless ones on top.
        if (rows.Cast<TreeNode>().Any(n => (n.Tag as string) == TagFileSection))
        {
            foreach (TreeNode section in rows) SortFileRows(section.Nodes);
            return;
        }

        if (rows.Count < 2) return;

        // A file's versions are listed in load order -- 版本 1 is the copy the game reads -- so
        // that order is the point of the list. Sorted as text it read 版本 1, 版本 10, 版本 11 …
        // 版本 2 under rom\2d\spr_sel_pvtmb.farc, which has more than nine.
        if (rows.Cast<TreeNode>().Any(n => (n.Tag as string)?.StartsWith(TagOverlapVersion + "|",
                                                                         StringComparison.Ordinal) == true))
            return;

        var ordered = rows.Cast<TreeNode>().ToList();
        Comparison<TreeNode> byName = (a, b) =>
            string.Compare(a.Text, b.Text, StringComparison.OrdinalIgnoreCase);

        if (_fileSortColumn < 0)
        {
            ordered.Sort((a, b) => _fileSortDescending ? byName(b, a) : byName(a, b));
        }
        else
        {
            long Value(TreeNode node)
            {
                if (!_fileRowNumbers.TryGetValue(node, out var numbers)) return long.MinValue;
                return _fileSortColumn switch
                {
                    0 => numbers.Files ?? long.MinValue,
                    1 => numbers.Mods ?? long.MinValue,
                    _ => numbers.Versions ?? long.MinValue
                };
            }
            ordered.Sort((a, b) =>
            {
                var order = Value(a).CompareTo(Value(b));
                if (_fileSortDescending) order = -order;
                return order != 0 ? order : byName(a, b);
            });
        }

        if (ordered.SequenceEqual(rows.Cast<TreeNode>())) return;
        rows.Clear();
        rows.AddRange(ordered.ToArray());
    }

    /// <summary>
    /// Where column <paramref name="index"/>'s text goes, for the heading and the rows alike, so
    /// the two cannot drift apart: left to right in <see cref="ColumnTypes"/> order, right-aligned.
    /// </summary>
    private Rectangle ColumnCell(int stripLeft, int index, int top, int height) =>
        new(stripLeft + index * ColWidth, top, ColWidth - 10, height);

    /// <summary>
    /// The file page's two numbers, right-aligned in fixed columns so they line up down the list
    /// however deep the row sits, with a dotted leader from the text across the gap -- without it
    /// the eye slips a line between the name and the figures.
    /// </summary>
    private void DrawFileColumns(DrawTreeNodeEventArgs e)
    {
        try
        {
            if (e.Node == null || !_fileRowNumbers.TryGetValue(e.Node, out var numbers)) return;
            int colX = ColumnStripLeft();
            if (colX < 0) return;

            var top = e.Node.Bounds.Top;
            var height = e.Node.Bounds.Height;

            using (var dots = new Pen(Color.FromArgb(200, 200, 200)) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dot })
            {
                var from = Math.Min(e.Node.Bounds.Right + 6, colX - 8);
                if (from < colX - 8)
                    e.Graphics.DrawLine(dots, from, top + height / 2, colX - 8, top + height / 2);
            }

            var values = new[] { numbers.Files, numbers.Mods, numbers.Versions };
            for (int i = 0; i < values.Length; i++)
            {
                var cell = ColumnCell(colX, i, top, height);
                if (cell.Left < 0 || cell.Left > _modTree.ClientSize.Width) continue;
                TextRenderer.DrawText(e.Graphics, values[i]?.ToString() ?? "–", MonoFont, cell,
                    values[i].HasValue ? SystemColors.WindowText : Color.Gray,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
        }
        catch { /* drawing must never throw */ }
    }

    private void DrawModColumns(DrawTreeNodeEventArgs e, string modName)
    {
        try
        {
            if (e.Node?.Bounds == null) return;

            int colX = ColumnStripLeft();
            if (colX < 0) return;   // no room; the name gets the whole row instead

            // Get cached stats, or use empty defaults if not found
            var stats = _rowStats.TryGetValue(modName, out var cached)
                ? cached
                : new RowStats { Ignored = IsNodeIgnored(e.Node) };

            for (int i = 0; i < ColumnTypes.Length; i++)
            {
                // Indexed by the enum value, not by the column position: the two happened to
                // agree only while ColumnTypes listed every type in declaration order.
                int colNum = stats.TypeCounts[(int)ColumnTypes[i]];
                var cell = ColumnCell(colX, i, e.Node.Bounds.Top, e.Node.Bounds.Height);
                if (cell.Left < 0 || cell.Left > _modTree.ClientSize.Width) continue;

                if (colNum > 0)
                {
                    using var colBrush = new SolidBrush(TypeColorOf(ColumnTypes[i]));
                    e.Graphics.FillRectangle(colBrush, colX + i * ColWidth, e.Node.Bounds.Top, ColWidth - 2, e.Node.Bounds.Height);
                }

                // Right-aligned in the same cell as its heading. Drawn from the left edge, a number
                // sat right after the neighbouring column's heading and read as that column's.
                TextRenderer.DrawText(e.Graphics, colNum > 0 ? colNum.ToString() : "-", _modTree.Font, cell,
                    colNum > 0 ? SystemColors.WindowText : Color.Gray,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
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
                case TagOpponent: ShowOpponentDetail(tags); break;
                case TagConflictGroup: ShowConflictGroupDetail(e.Node, tags); break;
                case TagVanillaFile: ShowVanillaCopyDetail(tags); break;
                case TagOverlapFile: ShowFileOverlapDetail(tags); break;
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
            if (e.KeyCode == Keys.Enter && OpenFoundFile(_modTree.SelectedNode))
            {
                e.Handled = e.SuppressKeyPress = true;
                return;
            }
            if (e.KeyCode != Keys.Space) return;

            if (_selectedRows.Count > 1)
            {
                // Space is a click on the box of every selected row. Which rows a box stands for
                // is RowsOfBox's answer, the same one a click gets; this used to work it out again
                // here from the ignore list alone, and ticked what the filters were hiding.
                //
                // The rows all go the same way, decided by the first of them, so a selection that
                // is part ticked does not come out half cleared and half filled.
                var boxes = new List<(TreeNode Node, BoxRows Rows)>();
                foreach (var node in _selectedRows)
                    if (RowsOfBox(node) is { } rows) boxes.Add((node, rows));

                if (boxes.Count > 0)
                {
                    var clear = boxes[0].Rows.All.Any(_ticks.Contains);
                    _modTree.BeginUpdate();
                    try
                    {
                        foreach (var (node, rows) in boxes)
                        {
                            var changed = clear
                                ? _ticks.Set(rows.All, false, rows.Source)
                                : _ticks.Set(rows.ToTick, true, rows.Source);
                            AfterBoxChanged(node, rows, changed, clear);
                        }
                    }
                    finally
                    {
                        _modTree.EndUpdate();
                    }

                    _modTree.Invalidate();
                    RecountChecked();
                }
            }
            else if (_modTree.SelectedNode is not null)
            {
                ToggleNode(_modTree.SelectedNode);
            }

            e.Handled = true;
            e.SuppressKeyPress = true;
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
                else if (tags[0] == TagConflict)
                {
                    BuildOpponentChildren(node, tags);
                }
                else if (tags[0] == TagOverlapFile && int.TryParse(tags[1], out var overlapIndex))
                {
                    BuildOverlapVersionChildren(node, overlapIndex);
                }
                else if (tags[0] == TagOverlapLostMod && int.TryParse(tags[1], out var lostIndex))
                {
                    BuildOverlapLostFolders(node, lostIndex);
                }
                else if (tags[0] == TagOverlapModSet && int.TryParse(tags[1], out var setIndex))
                {
                    BuildOverlapModSetChildren(node, setIndex, _modTree.ForeColor);
                }
                else if (tags[0] == TagMissingMod && int.TryParse(tags[1], out var missingIndex))
                {
                    BuildMissingFileChildren(node, _missingRows, missingIndex);
                }
                else if (tags[0] == TagSpriteMod && int.TryParse(tags[1], out var spriteIndex))
                {
                    BuildMissingFileChildren(node, _spriteRows, spriteIndex);
                }
                else if (tags[0] == TagChainMod && int.TryParse(tags[1], out var chainIndex))
                {
                    BuildChainBreakChildren(node, chainIndex);
                }
                else if (tags[0] == TagSprSetMod && int.TryParse(tags[1], out var mismatchIndex))
                {
                    BuildSpriteSetMismatchChildren(node, mismatchIndex);
                }
                else if (tags[0] == TagConflictGroup && tags.Length >= 3)
                {
                    if (!Enum.TryParse<DbIdType>(tags[1], out var type) || !int.TryParse(tags[2], out var id))
                        return;
                    if (_conflictById != null && _conflictById.TryGetValue((type, id), out var conflict))
                        BuildIdChildren(node, conflict);
                }
                // Rows built on expand go in the same order as the ones already on screen; one
                // place to do it, so a new branch cannot be forgotten.
                if (FilesTabActive) SortFileRows(node.Nodes);
            }
            finally { _modTree.EndUpdate(); }
        }
        catch (Exception ex) { AppendLog($"[ERROR] BeforeExpand: {ex.Message}"); }
    }

    private void ToggleNode(TreeNode node)
    {
        var rows = RowsOfBox(node);
        if (rows == null) return;

        _modTree.BeginUpdate();
        try
        {
            var (changed, cleared) = _ticks.Click(rows.All, rows.ToTick, rows.Source);
            AfterBoxChanged(node, rows, changed, cleared);
        }
        finally
        {
            _modTree.EndUpdate();
        }

        RecountChecked();
    }

    /// <summary>
    /// What the box on one row stands for: every row it covers, the rows a tick would pick, and
    /// who is asking. A click and Space both read this, so the two cannot come to mean different
    /// rows -- Space on several mods used to walk their conflicts itself and left the filters out.
    /// </summary>
    /// <param name="NothingToTick">Why a tick would pick no row at all, where that needs saying.</param>
    private sealed record BoxRows(
        IReadOnlyCollection<(string ModName, DbIdType Type, int Id)> All,
        IReadOnlyCollection<(string ModName, DbIdType Type, int Id)> ToTick,
        TickSource Source,
        string? NothingToTick);

    private BoxRows? RowsOfBox(TreeNode node)
    {
        var tags = ParseNodeTag(node);
        if (tags.Length < 2) return null;

        if (tags[0] == TagMod)
        {
            // A mod's own row: the conflicts of it that are on screen. It used to be every
            // conflict the mod has, whatever the filters and the search were showing.
            var modName = tags[1];
            if (_conflictMap == null || !_conflictMap.TryGetValue(modName, out var conflicts)) return null;

            var seen = new HashSet<(DbIdType, int)>();
            var visible = new List<(string ModName, DbIdType Type, int Id)>();
            foreach (var detail in conflicts)
            {
                if (!seen.Add((detail.Type, detail.Id))) continue;
                if (!IsRowVisible(modName, detail.Type, detail.Id)) continue;
                visible.Add((modName, detail.Type, detail.Id));
            }
            return visible.Count == 0 ? null : new BoxRows(visible, visible, TickSource.ByHand, null);
        }

        if (tags[0] == TagConflict)
        {
            // One mod's side of one number, and nothing beside it. Under the by-ID arrangement
            // the rows next to this one are the other mods of the same clash.
            if (IsBaseGameNode(node)) return null;
            var key = ConflictKeyOf(node);
            if (key == null) return null;
            var one = new[] { key.Value };
            return new BoxRows(one, one, TickSource.ByHand,
                IsIgnored(key.Value.Item1, key.Value.Item2, key.Value.Item3)
                    ? string.Format(L.T(_currentLang, "IgnoredCannotTick"), key.Value.Item1)
                    : null);
        }

        if (tags[0] == TagConflictGroup && tags.Length >= 3)
        {
            // A whole clash. Who gives up the number is smart select's question, asked of this
            // one clash, so the box and the button cannot keep different mods. Read from the scan
            // result rather than from the rows underneath, which do not exist until the row has
            // been opened once.
            if (!Enum.TryParse<DbIdType>(tags[1], out var type) || !int.TryParse(tags[2], out var id)) return null;
            if (_conflictById == null || !_conflictById.TryGetValue((type, id), out var conflict)) return null;

            var all = new List<(string ModName, DbIdType Type, int Id)>();
            foreach (var party in conflict.Parties)
            {
                if (string.Equals(party.ModName, ScanEngine.BaseGameName, StringComparison.Ordinal)) continue;
                if (!IsRowVisible(party.ModName, type, id)) continue;
                all.Add((party.ModName, type, id));
            }

            var decision = DecideConflict(conflict, MovingAnyway(), new Lazy<Dictionary<string, List<string>>>(ReadSpriteOwners));
            var toTick = new List<(string ModName, DbIdType Type, int Id)>();
            foreach (var mod in decision.ToTick) toTick.Add((mod, type, id));

            return new BoxRows(all, toTick, TickSource.ByCommand,
                toTick.Count == 0
                    ? $"[SELECT] {ConflictLabel(type, id, conflict.Name)}：没有勾选任何 mod。{decision.WhyNothing()}"
                    : null);
        }

        // Opponent rows, search rows and everything on the file page carry no box.
        return null;
    }

    /// <summary>Say what a change to one box did, and redraw the boxes it touched.</summary>
    private void AfterBoxChanged(TreeNode node, BoxRows rows, int changed, bool cleared)
    {
        var tags = ParseNodeTag(node);

        if (changed > 0 && tags[0] == TagMod)
            AppendLog(cleared
                ? $"[SELECT] {tags[1]}：取消勾选 {changed} 条（当前筛选下可见的）"
                : $"[SELECT] {tags[1]}：勾选 {changed} 条（当前筛选下可见的）");

        if (!cleared && changed == 0 && rows.NothingToTick != null)
            AppendLog(rows.NothingToTick);

        // Protection says "settle this by moving the other side". Ticking the protected mod's own
        // row by hand goes against that on purpose, and is allowed -- but not silently.
        if (!cleared && changed > 0 && rows.Source == TickSource.ByHand)
            foreach (var mod in rows.ToTick.Select(k => k.ModName)
                                           .Distinct(StringComparer.OrdinalIgnoreCase)
                                           .Where(IsProtected))
                AppendLog(string.Format(L.T(_currentLang, "TickedProtectedByHand"), mod,
                    _ticks.Keys.Count(k => string.Equals(k.ModName, mod, StringComparison.OrdinalIgnoreCase))));

        // Ticking the base game's own entry, edited, is allowed by hand; repairing it undoes the edit.
        if (!cleared && changed > 0 && rows.Source == TickSource.ByHand)
            foreach (var group in rows.ToTick.Where(k => _ticks.Contains(k) && EditsBaseGame(k.ModName, k.Type, k.Id))
                                             .GroupBy(k => k.ModName, StringComparer.OrdinalIgnoreCase))
                AppendLog(string.Format(L.T(_currentLang, "TickedEditsBaseGame"), group.Key, group.Count()));

        RefreshBoxes(node);
    }

    /// <summary>
    /// Redraw the boxes of the branch this row belongs to. A tick is kept per (mod, type, number),
    /// and under either arrangement every row that shows one of them sits under a single
    /// top-level row -- the mod, or the clash -- so that branch is all there is to bring up to date.
    /// </summary>
    private void RefreshBoxes(TreeNode node)
    {
        var top = node;
        while (top.Parent != null) top = top.Parent;

        foreach (TreeNode child in top.Nodes)
        {
            var ctags = ParseNodeTag(child);
            if (ctags.Length >= 4 && ctags[0] == TagConflict)
                child.StateImageIndex = StateImageFor(child);
        }
        RefreshParentState(top);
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

        // If children are not created (only placeholder), compute from the ticked rows
        if (parent.Nodes.Count == 1 && ParseNodeTag(parent.Nodes[0]).FirstOrDefault() == TagPlaceholder)
        {
            if (tags[0] == TagMod)
            {
                var modName = tags[1];
                if (_conflictMap != null && _conflictMap.TryGetValue(modName, out var conflicts))
                {
                    var seen = new HashSet<(DbIdType, int)>();
                    foreach (var detail in conflicts)
                    {
                        if (!IsRowVisible(modName, detail.Type, detail.Id)) continue;
                        if (seen.Add((detail.Type, detail.Id)))
                        {
                            selectableCount++;
                            if (_ticks.Contains((modName, detail.Type, detail.Id)))
                                checkedCount++;
                        }
                    }
                }
            }
            else if (tags[0] == TagConflictGroup && tags.Length >= 3)
            {
                if (Enum.TryParse<DbIdType>(tags[1], out var type) && int.TryParse(tags[2], out var id))
                {
                    if (_conflictById != null && _conflictById.TryGetValue((type, id), out var conflict))
                    {
                        foreach (var party in conflict.Parties)
                        {
                            var isBase = string.Equals(party.ModName, ScanEngine.BaseGameName, StringComparison.Ordinal);
                            if (!isBase && !IsRowVisible(party.ModName, conflict.Type, conflict.Id)) continue;
                            if (!isBase)
                            {
                                selectableCount++;
                                if (_ticks.Contains((party.ModName, conflict.Type, conflict.Id)))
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
                // Opponent rows are shown, not ticked; counting them would leave every
                // expanded conflict looking half-selected.
                if (child.StateImageIndex < 0) continue;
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
            _detailTitle.Text = $"[Mod] {mn}";
            _detailStats.Text = string.Format(L.T(_currentLang, "DetailModStats"), cc) + DescribeModDate(mn) + DescribeModCategory(mn);
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] ShowModDetail: {ex.Message}");
            ClearDetailPanel();
        }
    }

    /// <summary>
    /// Renders a mod's release date for the detail panel. The source is spelled out because
    /// the three fall-backs mean different things: GameBanana's last update, the date the
    /// author typed, and the local folder timestamp.
    /// </summary>
    private string DescribeModDate(string modName)
    {
        var meta = _currentResult?.Inventory.ModMeta;
        if (meta == null || !meta.TryGetValue(modName, out var m) || m.ReleaseDate == null)
            return "";

        var src = m.Source switch
        {
            DateSource.ModJson => "mod.json",
            DateSource.ConfigToml => "config.toml",
            DateSource.FolderMtime => L.T(_currentLang, "DateSourceFolder"),
            _ => ""
        };
        return $"    {m.ReleaseDate.Value:yyyy-MM-dd} ({src})";
    }

    private string DescribeModCategory(string modName)
    {
        var meta = _currentResult?.Inventory.ModMeta;
        if (meta == null || !meta.TryGetValue(modName, out var m)) return "";

        var source = m.CategorySource switch
        {
            CategorySource.GameBanana => $"GameBanana: {m.GameBananaCategory}",
            CategorySource.Files when m.GameBananaCategory != null =>
                $"{L.T(_currentLang, "CategoryByFiles")} · GameBanana: {m.GameBananaCategory}",
            CategorySource.Files => L.T(_currentLang, "CategoryByFiles"),
            _ => "-"
        };
        var text = Environment.NewLine + string.Format(L.T(_currentLang, "CategoryLine"),
            L.T(_currentLang, "Cat_" + m.Category), source);
        if (m.Homepage != null) text += Environment.NewLine + m.Homepage;
        return text;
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

        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] ShowConflictGroupDetail: {ex.Message}");
            ClearDetailPanel();
        }
    }

    /// <summary>
    /// One of the other claimants, picked by name rather than by position. The button repairs
    /// exactly this mod, which is what "repair the opponent" could never promise.
    /// </summary>
    private void ShowOpponentDetail(string[] tags)
    {
        try
        {
            if (tags.Length < 7) { ClearDetailPanel(); return; }
            var oppMod = tags[1]; var typ = tags[2]; var id = tags[3]; var selfMod = tags[4];
            var isBase = string.Equals(oppMod, ScanEngine.BaseGameName, StringComparison.Ordinal);

            _detailTitle.Text = $"[{L.T(_currentLang, "ConflictTag")}] {typ} #{id}";
            _detailStats.Text = string.Format(L.T(_currentLang, "DetailConflictStats"), selfMod, oppMod)
                                + (isBase ? Environment.NewLine + L.T(_currentLang, "BaseGameNotRepairable") : "")
                                + (isBase ? "" : DescribeModCategory(oppMod));



        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] ShowOpponentDetail: {ex.Message}");
            ClearDetailPanel();
        }
    }

    private void ShowConflictDetail(string[] tags)
    {
        try
        {
            if (tags.Length < 7) { ClearDetailPanel(); return; }
            var mn = tags[1]; var typ = tags[2]; var id = tags[3];
            var opp = tags[4];

            _detailTitle.Text = $"[{L.T(_currentLang, "ConflictTag")}] {typ} #{id}";
            _detailStats.Text = string.Format(L.T(_currentLang, "DetailConflictStats"), mn, opp);

            // "Repair the opponent" only means something when there is one opponent. With
            // several it used to move whichever happened to be first, without saying which,
            // so now it points at the rows that can each be repaired by name.
            ConflictItem? conflict = null;
            if (_conflictById != null
                && Enum.TryParse<DbIdType>(typ, out var ct)
                && int.TryParse(id, out var cid))
                _conflictById.TryGetValue((ct, cid), out conflict);
            var opponents = conflict != null
                ? conflict.Parties.Count(p => !string.Equals(p.ModName, mn, StringComparison.OrdinalIgnoreCase))
                : 1;

            // Ticking one number of a run moves the run, so the row says which numbers go with it.
            if (conflict?.Parties.FirstOrDefault(p =>
                    string.Equals(p.ModName, mn, StringComparison.OrdinalIgnoreCase)) is
                { RunFirst: { } runFirst, RunLast: { } runLast })
            {
                _detailStats.Text += Environment.NewLine
                    + string.Format(L.T(_currentLang, "ConflictRunNote"), runFirst, runLast);
            }

            if (opponents > 1)
                _detailStats.Text += Environment.NewLine + L.T(_currentLang, "ExpandToPickOpponent");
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
    }

    // ==================== Context Menu ====================

    /// <summary>
    /// Rebuilds the menu captions; called again on every language switch, so the
    /// Opening handler is wired separately in the constructor to avoid stacking up.
    /// </summary>
    /// <summary>
    /// Where a row lives on disk: a mod row and a conflict row both point at the mod's folder,
    /// a row from the duplicate-data report points at the database file itself.
    /// </summary>
    /// <summary>
    /// The overlap and the one version a "version N" row stands for, or nulls when the row is
    /// something else -- including the row for the game's own file, which names no mod.
    /// </summary>
    private (FileOverlap? Overlap, FileVersion? Version) OverlapVersionOf(string[] tags)
    {
        if (tags.Length < 3 || tags[0] != TagOverlapVersion) return (null, null);
        if (!int.TryParse(tags[1], out var i) || i < 0 || i >= _overlapRows.Count) return (null, null);
        if (!int.TryParse(tags[2], out var v) || v < 0 || v >= _overlapRows[i].Versions.Count)
            return (_overlapRows[i], null);
        return (_overlapRows[i], _overlapRows[i].Versions[v]);
    }

    /// <summary>
    /// The mod a row under "Module 加载不完整，或 ObjectSet / Sprite 指名的文件不存在" is about.
    /// Those rows carry an index into their own list where every other row keeps the mod's name,
    /// so each command that wanted a name -- open folder, open homepage, copy path -- found none
    /// and did nothing. Only "ignore" worked, because FileRowKey had its own copy of this lookup.
    /// One place decides it now, and FileRowKey asks here too.
    /// </summary>
    /// <summary>
    /// What one row of the four sections under ⚠ Module 加载不完整，或 ObjectSet / Sprite 指名的
    /// 文件不存在 stands for: a mod under 按Mod, a file under 按文件. One place answers it, so
    /// the ignore list and the menu cannot disagree about what the row is.
    /// </summary>
    private string? GroupOfFileRow(string[] tags)
    {
        if (tags.Length < 2 || !int.TryParse(tags[1], out var i) || i < 0) return null;
        return tags[0] switch
        {
            TagMissingMod when i < _missingRows.Count => _missingRows[i].Key,
            TagSpriteMod when i < _spriteRows.Count => _spriteRows[i].Key,
            TagChainMod when i < _chainRows.Count => _chainRows[i].Key,
            TagSprSetMod when i < _mismatchRows.Count => _mismatchRows[i].Key,
            _ => null
        };
    }

    /// <summary>
    /// The mods a file-page row is about: one for a row standing for a mod or for a single entry,
    /// and under 按文件 as many as have an entry naming that file. A row about several mods has no
    /// one folder or homepage to open, so each gets its own pair of commands -- the shape a
    /// conflict row has used since it had two sides.
    /// </summary>
    private List<string> ModsOfFileRow(string[] tags)
    {
        var none = new List<string>();
        if (tags.Length < 2) return none;

        if (tags[0] is TagMissingEntry or TagChainEntry)
            return tags[1].Length > 0 ? new List<string> { tags[1] } : none;

        if (tags[0] is not (TagMissingMod or TagSpriteMod or TagChainMod or TagSprSetMod))
            return ModOfFileRow(tags) is { } plain ? new List<string> { plain } : none;

        if (_rowsBuiltAs != FileRowArrangement.ByFile)
            return ModOfFileRow(tags) is { } one ? new List<string> { one } : none;

        if (!int.TryParse(tags[1], out var i) || i < 0) return none;
        var names = tags[0] switch
        {
            TagMissingMod when i < _missingRows.Count => _missingRows[i].Select(m => m.ModName),
            TagSpriteMod when i < _spriteRows.Count => _spriteRows[i].Select(m => m.ModName),
            TagChainMod when i < _chainRows.Count => _chainRows[i].Select(b => b.ModName),
            // Two mods matter here: the one whose mod_spr_db.bin declares the set, and the one
            // whose archive the game reads at that path. Either can be the one to open.
            TagSprSetMod when i < _mismatchRows.Count =>
                _mismatchRows[i].SelectMany(m => new[] { m.LoadedFrom, m.ModName }),
            _ => Enumerable.Empty<string>()
        };
        return names.Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
                    .ToList();
    }

    /// <summary>One folder command and one homepage command per mod, below the fixed items.</summary>
    private void AddFileRowModCommands(List<string> mods)
    {
        while (_treeContextMenu.Items.Count > _fixedMenuItems)
            _treeContextMenu.Items.RemoveAt(_treeContextMenu.Items.Count - 1);
        foreach (var mod in mods)
        {
            _treeContextMenu.Items.Add(new ToolStripSeparator());
            AddModCommands(_treeContextMenu.Items, mod);
        }
    }

    private string? ModOfFileRow(string[] tags)
    {
        // Under 按文件 the row is a file, named by entries from however many mods, so there is no
        // one mod it is about. Handing back the group key there would pass a file name to
        // everything expecting a mod name.
        if (_rowsBuiltAs == FileRowArrangement.ByFile) return null;
        return GroupOfFileRow(tags);
    }

    private string? PathOfNode(TreeNode? node)
    {
        if (node == null) return null;

        var tags = ParseNodeTag(node);
        if (tags.Length < 2) return null;

        var root = _modsPathTextBox.Text;
        if (string.IsNullOrWhiteSpace(root)) return null;

        switch (tags[0])
        {
            // A conflict row is about one entry in one database, so that file is what opens,
            // revealed where it sits. Opening the mod folder left the walk down to
            // rom\objset\mod_obj_db.bin to be done by hand every time.
            // An opponent row is about that mod, and its name is where every row of this shape
            // keeps it. Left out, the row's "open folder" did nothing at all.
            case TagConflict:
            case TagOpponent:
                return ConflictFileOf(tags[1], tags.ElementAtOrDefault(2), tags.ElementAtOrDefault(3))
                       ?? Path.Combine(root, tags[1]);
            case TagMod:
            case TagSearchHit:
                return Path.Combine(root, tags[1]);
            // These rows name a mod by index, and what they are about is spread over that mod's
            // folder rather than one file in it, so the folder is what opens.
            case TagMissingMod:
            case TagSpriteMod:
            case TagChainMod:
            case TagSprSetMod:
                return ModOfFileRow(tags) is { } rowMod ? Path.Combine(root, rowMod) : null;
            // One entry: the database declaring it, revealed where it sits. One Module or one
            // break in it: nothing but the mod folder, since no single file holds the break.
            case TagMissingEntry when tags.Length > 2 && tags[2].Length > 0:
                return Path.Combine(root, tags[2]);
            case TagMissingEntry:
            case TagChainEntry:
                return Path.Combine(root, tags[1]);
            case TagVanillaFile:
                return int.TryParse(tags[1], out var i) && i >= 0 && i < _vanillaRows.Count
                    ? Path.Combine(root, _vanillaRows[i].RelativePath)
                    : null;
            // Under a mod's own section the row is about that mod's copy, so that is what opens.
            // Elsewhere the row is about the path, and the copy the game loads is the one to show.
            case TagOverlapFile when int.TryParse(tags[1], out var k) && k >= 0 && k < _overlapRows.Count:
                var holder = tags.ElementAtOrDefault(2) is { Length: > 0 } named
                    ? named
                    : _overlapRows[k].Mods.FirstOrDefault();
                return holder != null ? Path.Combine(root, holder, _overlapRows[k].RelativePath) : null;
            case TagOverlapLostMod when int.TryParse(tags[1], out var lost)
                                        && lost >= 0 && lost < _overlapLosses.Count:
                return Path.Combine(root, _overlapLosses[lost].Mod);
            case TagOverlapModFiles when int.TryParse(tags[1], out var splitMod)
                                         && splitMod >= 0 && splitMod < _overlapModFiles.Count:
                return Path.Combine(root, _overlapModFiles[splitMod].Mod);
            case TagVanillaMod when int.TryParse(tags[1], out var vanillaMod)
                                    && vanillaMod >= 0 && vanillaMod < _vanillaMods.Count:
                return Path.Combine(root, _vanillaMods[vanillaMod]);
            case TagOverlapModSet when int.TryParse(tags[1], out var set)
                                       && set >= 0 && set < _overlapModSets.Count
                                       && _overlapModSets[set].Count > 0:
            {
                var inside = Path.GetDirectoryName(_overlapRows[_overlapModSets[set][0]].RelativePath) ?? "";
                var mod = int.TryParse(tags.ElementAtOrDefault(3), out var owner)
                          && owner >= 0 && owner < _overlapLosses.Count
                    ? _overlapLosses[owner].Mod
                    : _overlapRows[_overlapModSets[set][0]].Mods.FirstOrDefault();
                return mod != null ? Path.Combine(root, mod, inside) : null;
            }
            case TagFoundFile:
                return int.TryParse(tags[1], out var f) && f >= 0 && f < _foundFiles.Count
                    ? Path.Combine(root, _foundFiles[f].Mod, _foundFiles[f].RelativePath)
                    : null;
            // A version row is about one of the copies, so it opens that copy rather than the
            // one the game ends up loading -- which is the whole reason to look at a version.
            case TagOverlapVersion:
            {
                var (overlap, version) = OverlapVersionOf(tags);
                var shipper = version?.Mods.FirstOrDefault() ?? version?.DisabledMods.FirstOrDefault();
                return overlap != null && shipper != null
                    ? Path.Combine(root, shipper, overlap.RelativePath)
                    : null;
            }
            default:
                return null;
        }
    }

    /// <summary>
    /// Every mod on the other side of the selected conflict, read from the conflict itself. The
    /// row's tag carries only the first of them -- ConflictDetail.OpponentModName is Opponents[0]
    /// -- which is why a menu built from the tag could reach no further than one.
    /// </summary>
    private List<string> OpponentsOfSelected(string[] tags)
    {
        var none = new List<string>();
        if (tags.Length < 4 || tags[0] != TagConflict) return none;
        if (!Enum.TryParse<DbIdType>(tags[2], out var type) || !int.TryParse(tags[3], out var id)) return none;
        if (_conflictById == null || !_conflictById.TryGetValue((type, id), out var conflict)) return none;

        return conflict.Parties
            .Select(p => p.ModName)
            .Where(m => !string.Equals(m, tags[1], StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>How many menu items are fixed; everything after is rebuilt per opening.</summary>
    private int _fixedMenuItems;

    /// <summary>
    /// The file page's own repair: put the picture the declaring mod asks for into the archive the
    /// game loads. One command rather than three, because what it acts on is the row it was opened
    /// on -- the whole section, one mod's files, or the one file -- and its text says which.
    /// </summary>
    private ToolStripMenuItem? _fillPicturesItem;

    // The file page's own commands, held rather than looked up by position.
    private ToolStripSeparator? _fileRowSeparator;
    private ToolStripMenuItem? _copyPathItem;
    private ToolStripMenuItem? _ignoreRowItem;
    private ToolStripMenuItem? _unignoreRowItem;

    /// <summary>Show or hide the file page's commands as a set.</summary>
    private void ShowFileRowCommands(bool copyPath, bool ignore, bool unignore)
    {
        if (_copyPathItem != null) _copyPathItem.Visible = copyPath;
        if (_ignoreRowItem != null) _ignoreRowItem.Visible = ignore;
        if (_unignoreRowItem != null) _unignoreRowItem.Visible = unignore;
    }

    /// <summary>
    /// Past this many other mods the list is folded away, because a menu longer than the screen
    /// is worse than one more click. Below it every mod is right there to be picked.
    /// </summary>
    private const int OpponentsBeforeFolding = 5;

    /// <summary>
    /// A folder command and a page command for each of the other mods in this conflict, laid out
    /// flat so any of them can be picked in one go. Only once there are more than a handful does
    /// the list move into a sub-menu.
    /// </summary>
    private void RebuildOpponentCommands(List<string> opponents, string[] tags)
    {
        while (_treeContextMenu.Items.Count > _fixedMenuItems)
            _treeContextMenu.Items.RemoveAt(_treeContextMenu.Items.Count - 1);
        if (opponents.Count == 0) return;

        // Each mod is a group of its own, so whose two commands are whose reads at a glance.
        if (opponents.Count <= OpponentsBeforeFolding)
        {
            foreach (var mod in opponents)
            {
                _treeContextMenu.Items.Add(new ToolStripSeparator());
                AddModCommands(_treeContextMenu.Items, mod, tags);
            }
        }
        else
        {
            var folded = new ToolStripMenuItem(
                string.Format(L.T(_currentLang, "OpenOtherMods"), opponents.Count));
            for (int i = 0; i < opponents.Count; i++)
            {
                if (i > 0) folded.DropDownItems.Add(new ToolStripSeparator());
                AddModCommands(folded.DropDownItems, opponents[i], tags);
            }
            _treeContextMenu.Items.Add(new ToolStripSeparator());
            _treeContextMenu.Items.Add(folded);
        }

        // Every side's folder in one go, and every side's page in another: two separate things
        // to want, so two separate commands. They come last because they act on every mod listed
        // above them. Past a handful of mods either would throw a dozen windows open at once, so
        // they are offered only while the count is small.
        if (opponents.Count < OpponentsBeforeFolding && tags.Length >= 4)
        {
            _treeContextMenu.Items.Add(new ToolStripSeparator());
            var folders = new ToolStripMenuItem(
                string.Format(L.T(_currentLang, "OpenAllFolders"), opponents.Count + 1)) { Tag = tags };
            folders.Click += (s, _) =>
            {
                if ((s as ToolStripItem)?.Tag is string[] carried) OpenEverySide(carried, folders: true);
            };
            _treeContextMenu.Items.Add(folders);

            var pages = new ToolStripMenuItem(
                string.Format(L.T(_currentLang, "OpenAllHomepages"), opponents.Count + 1)) { Tag = tags };
            pages.Click += (s, _) =>
            {
                if ((s as ToolStripItem)?.Tag is string[] carried) OpenEverySide(carried, folders: false);
            };
            _treeContextMenu.Items.Add(pages);
        }
    }

    /// <summary>
    /// The pair of commands for one mod. The folder command carries the conflict alongside the
    /// mod, so it can reveal the database file rather than open the mod folder; without a
    /// conflict it falls back to the folder, which is all a row outside a conflict can say.
    /// </summary>
    private void AddModCommands(ToolStripItemCollection into, string mod, string[]? conflict = null)
    {
        var at = conflict != null
            ? $"{mod}\u0001{conflict.ElementAtOrDefault(2)}\u0001{conflict.ElementAtOrDefault(3)}"
            : mod;

        var folder = new ToolStripMenuItem(string.Format(L.T(_currentLang, "OpenFolderOf"), mod)) { Tag = at };
        folder.Click += (s, _) => OpenModFolder((s as ToolStripItem)?.Tag as string);
        into.Add(folder);

        var page = new ToolStripMenuItem(string.Format(L.T(_currentLang, "OpenHomepageOf"), mod))
        {
            Tag = mod,
            Enabled = HomepageOfMod(mod) != null
        };
        page.Click += (s, _) => OpenModHomepage((s as ToolStripItem)?.Tag as string);
        into.Add(page);
    }

    /// <summary>
    /// One thing for every side of this conflict at once: either each mod's database file
    /// revealed in Explorer, or each mod's page. Which one is the caller's to say.
    /// </summary>
    private void OpenEverySide(string[] tags, bool folders)
    {
        var root = _modsPathTextBox.Text;
        if (tags.Length < 4 || string.IsNullOrWhiteSpace(root)) return;

        var mods = new List<string> { tags[1] };
        mods.AddRange(OpponentsOfSelected(tags));

        int opened = 0;
        foreach (var mod in mods)
        {
            if (folders)
            {
                var path = ConflictFileOf(mod, tags[2], tags[3]) ?? Path.Combine(root, mod);
                if (!File.Exists(path) && !Directory.Exists(path)) continue;
                OpenInExplorer(path);
                opened++;
            }
            else
            {
                var homepage = HomepageOfMod(mod);
                if (homepage == null) continue;
                OpenHomepage(homepage);
                opened++;
            }
        }
        AppendLog($"[OPEN] 已打开 {opened} 个{(folders ? "文件夹" : "发布页")}（{string.Join("、", mods)}）");
    }

    /// <summary>
    /// The database file in which this mod declares the contested ID, to be revealed rather than
    /// the folder merely containing it. Null when the conflict cannot be resolved or the file is
    /// gone, which leaves the caller its own fallback.
    /// </summary>
    private string? ConflictFileOf(string mod, string? type, string? id)
    {
        var root = _modsPathTextBox.Text;
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrEmpty(mod)) return null;
        if (!Enum.TryParse<DbIdType>(type, out var kind) || !int.TryParse(id, out var number)) return null;
        if (_conflictById == null || !_conflictById.TryGetValue((kind, number), out var conflict)) return null;

        var party = conflict.Parties.FirstOrDefault(
            p => string.Equals(p.ModName, mod, StringComparison.OrdinalIgnoreCase));
        if (party == null || string.IsNullOrEmpty(party.RelativePath)) return null;

        var full = Path.Combine(root, party.RelativePath);
        return File.Exists(full) ? full : null;
    }

    /// <summary>
    /// A mod's folder, or -- when the command carries a conflict alongside the mod -- the
    /// database file inside it that declares the contested ID.
    /// </summary>
    private void OpenModFolder(string? mod)
    {
        var root = _modsPathTextBox.Text;
        if (string.IsNullOrEmpty(mod) || string.IsNullOrWhiteSpace(root)) return;

        var parts = mod.Split('\u0001');
        if (parts.Length == 3 && ConflictFileOf(parts[0], parts[1], parts[2]) is { } file)
        {
            OpenInExplorer(file);
            return;
        }
        OpenInExplorer(Path.Combine(root, parts[0]));
    }

    private void OpenModHomepage(string? mod) => OpenHomepage(HomepageOfMod(mod));

    /// <summary>A mod's page as mod.json records it, or null.</summary>
    private string? HomepageOfMod(string? mod)
    {
        var meta = _currentResult?.Inventory.ModMeta;
        return mod != null && meta != null && meta.TryGetValue(mod, out var m) ? m.Homepage : null;
    }

    private void OpenSelectedInExplorer()
    {
        var path = PathOfNode(_modTree.SelectedNode);
        if (path != null) OpenInExplorer(path);
    }

    private void OpenInExplorer(string path)
    {
        try
        {
            // A file is revealed and highlighted; a folder is simply opened.
            string args;
            if (File.Exists(path)) args = $"/select,\"{path}\"";
            else if (Directory.Exists(path)) args = $"\"{path}\"";
            else { AppendLog($"[OPEN] 路径不存在: {path}"); return; }

            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] OpenFolder: {ex.Message}");
        }
    }

    private string? HomepageOfNode(TreeNode? node)
    {
        if (node == null) return null;
        var tags = ParseNodeTag(node);
        if (tags.Length < 2) return null;

        // A whole-library search row names its mod by index rather than by name.
        var mod = tags[0] == TagFoundFile
            ? int.TryParse(tags[1], out var i) && i >= 0 && i < _foundFiles.Count ? _foundFiles[i].Mod : null
            : tags[0] == TagOverlapFile && tags.ElementAtOrDefault(2) is { Length: > 0 } holding
                ? holding
            : tags[0] == TagOverlapLostMod && int.TryParse(tags[1], out var losing)
              && losing >= 0 && losing < _overlapLosses.Count
                ? _overlapLosses[losing].Mod
            : tags[0] == TagOverlapModFiles && int.TryParse(tags[1], out var splitting)
              && splitting >= 0 && splitting < _overlapModFiles.Count
                ? _overlapModFiles[splitting].Mod
            : tags[0] == TagVanillaMod && int.TryParse(tags[1], out var copying)
              && copying >= 0 && copying < _vanillaMods.Count
                ? _vanillaMods[copying]
            : tags[0] == TagOverlapVersion
                ? OverlapVersionOf(tags).Version is { } shipped
                  ? shipped.Mods.FirstOrDefault() ?? shipped.DisabledMods.FirstOrDefault() : null
            : tags[0] is TagMissingMod or TagSpriteMod or TagChainMod or TagSprSetMod
                ? ModOfFileRow(tags)
            : tags[0] is TagMod or TagConflict or TagSearchHit or TagOpponent ? tags[1] : null;
        if (mod == null) return null;

        var meta = _currentResult?.Inventory.ModMeta;
        return meta != null && meta.TryGetValue(mod, out var m) ? m.Homepage : null;
    }

    private void OpenSelectedHomepage() => OpenHomepage(HomepageOfNode(_modTree.SelectedNode));

    /// <summary>
    /// Open a mod's page in the browser. mod.json is written by another tool, so only ever hand
    /// the shell a web address: anything else there could name a program to run.
    /// </summary>
    private void OpenHomepage(string? url)
    {
        if (url == null) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            AppendLog($"[OPEN] 不是网址，已忽略: {url}");
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] OpenHomepage: {ex.Message}");
        }
    }

    /// <summary>The mod's page on GameBanana, as mod.json records it; null when it has none.</summary>
    private string? HomepageOf(string mod) =>
        _currentResult?.Inventory.ModMeta.TryGetValue(mod, out var meta) == true ? meta.Homepage : null;

    /// <summary>
    /// Mark the selected mod as one to leave alone, or stop doing so. Saved to the inventory
    /// the same way the ignore set is: it is a standing decision, not something a rescan could
    /// work out again.
    /// </summary>
    /// <summary>
    /// The mod a row's protect and unprotect commands act on, or null where the row is not one
    /// mod's own. The menu and ToggleProtection both ask this, so a command cannot be offered on
    /// a row it then refuses to act on.
    /// </summary>
    private static string? ModToProtect(TreeNode node, string[] tags)
    {
        if (tags.Length < 2) return null;
        if (tags[0] == TagMod) return tags[1];

        // Beneath a clash under the by-ID arrangement each row is one mod. Beneath a mod, a
        // conflict row names two -- the mod and its opponent -- so "this mod" would be a guess,
        // and the mod's own row is one level up.
        if (tags[0] == TagConflict && !IsBaseGameNode(node) && node.Parent != null
            && ParseNodeTag(node.Parent).FirstOrDefault() == TagConflictGroup)
            return tags[1];

        return null;
    }

    private void ToggleProtection(bool protect)
    {
        var node = _modTree.SelectedNode;
        if (node == null || _currentResult == null) return;
        if (ModToProtect(node, ParseNodeTag(node)) is not { } modName) return;

        var set = _currentResult.Inventory.ProtectedMods;
        if (protect) set.Add(modName); else set.Remove(modName);

        // A protected mod must not stay ticked from before the decision.
        if (protect)
        {
            var dropped = _ticks.RemoveWhere(k =>
                string.Equals(k.ModName, modName, StringComparison.OrdinalIgnoreCase));
            if (dropped > 0) AppendLog(string.Format(L.T(_currentLang, "FilterPrunedSelection"), dropped));
        }

        AppendLog($"[PROTECT] {(protect ? "+" : "-")} {modName}");
        SaveProtectedMods();
        AfterBulkSelectionChange();
    }

    /// <summary>The game's own config.toml, which is where DivaModManager records what is switched on.</summary>
    private string? LoaderConfigPath()
    {
        var modsRoot = _modsPathTextBox.Text;
        if (string.IsNullOrWhiteSpace(modsRoot)) return null;
        var gameDir = Path.GetDirectoryName(modsRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return gameDir == null ? null : Path.Combine(gameDir, "config.toml");
    }

    private HashSet<string> ModFoldersOnDisk()
    {
        try
        {
            return Directory.Exists(_modsPathTextBox.Text)
                ? Directory.EnumerateDirectories(_modsPathTextBox.Text).Select(Path.GetFileName)
                           .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        catch { return _scannedModFolders; }
    }

    /// <summary>
    /// A checksum of the loader's config.toml, not its timestamp. DivaModManager rewrites the file
    /// byte for byte when it closes, which under a timestamp check read as "mods were switched on
    /// or off" and put a warning above a list that was perfectly current.
    /// </summary>
    private string? ConfigStamp()
    {
        try
        {
            var path = LoaderConfigPath();
            if (path == null || !File.Exists(path)) return null;
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(System.Security.Cryptography.MD5.HashData(stream));
        }
        catch { return null; }
    }

    /// <summary>What the list on screen was built from. Anything else is a change since.</summary>
    private void SnapshotModsFolder()
    {
        _scannedModFolders = ModFoldersOnDisk();
        _scannedConfigHash = ConfigStamp();
        _scannedAt = DateTime.Now;
        _staleBanner.Visible = false;
    }

    /// <summary>
    /// Watch the mods folder for mods appearing and disappearing, and the loader's config.toml for
    /// mods being switched on and off. Only the top level: what changes inside a mod does not move
    /// a number, and watching 26000 files would also fire on every repair this tool makes.
    /// </summary>
    private void WatchModsFolder()
    {
        _modsWatcher?.Dispose();
        _configWatcher?.Dispose();
        _modsWatcher = _configWatcher = null;

        try
        {
            var modsRoot = _modsPathTextBox.Text;
            if (!Directory.Exists(modsRoot)) return;

            _modsWatcher = new FileSystemWatcher(modsRoot)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.DirectoryName,
                EnableRaisingEvents = true
            };
            _modsWatcher.Created += OnModsFolderTouched;
            _modsWatcher.Deleted += OnModsFolderTouched;
            _modsWatcher.Renamed += OnModsFolderTouched;

            var config = LoaderConfigPath();
            var gameDir = config == null ? null : Path.GetDirectoryName(config);
            if (gameDir == null || !Directory.Exists(gameDir)) return;
            _configWatcher = new FileSystemWatcher(gameDir, "config.toml")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true
            };
            _configWatcher.Changed += OnModsFolderTouched;
        }
        catch (Exception ex)
        {
            AppendLog($"[WATCH] 无法监视 mods 目录: {ex.Message}");
        }
    }

    /// <summary>
    /// The events arrive on a watcher thread and in bursts -- switching six mods off writes
    /// config.toml six times -- so they only restart a timer, and the comparison runs once.
    /// </summary>
    private void OnModsFolderTouched(object sender, FileSystemEventArgs e)
    {
        try
        {
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke(() => { _staleTimer.Stop(); _staleTimer.Start(); });
        }
        catch { /* the window is going away */ }
    }

    /// <summary>
    /// Compare what is on disk with what the list was built from, and say so above the list. The
    /// scan is never started from here: it takes fifteen seconds, and mods are switched about in
    /// runs, so deciding when to run it again is the user's.
    /// </summary>
    private void CheckModsFolderChanged()
    {
        if (_currentResult == null || _scannedModFolders.Count == 0) return;
        if (!_scanButton.Enabled) return;   // a scan or a repair is running

        var now = ModFoldersOnDisk();
        var gone = _scannedModFolders.Except(now, StringComparer.OrdinalIgnoreCase).Count();
        var added = now.Except(_scannedModFolders, StringComparer.OrdinalIgnoreCase).Count();
        var switched = ConfigStamp() is { } now_ && _scannedConfigHash is { } was
                       && !string.Equals(now_, was, StringComparison.Ordinal);

        if (gone == 0 && added == 0 && !switched)
        {
            _staleBanner.Visible = false;
            return;
        }

        var parts = new List<string>();
        if (gone > 0) parts.Add(string.Format(L.T(_currentLang, "StaleGone"), gone));
        if (added > 0) parts.Add(string.Format(L.T(_currentLang, "StaleAdded"), added));
        if (switched) parts.Add(L.T(_currentLang, "StaleConfig"));

        _staleLabel.Text = string.Format(L.T(_currentLang, "StaleBanner"),
            string.Join(L.T(_currentLang, "StaleJoin"), parts), _scannedAt.ToString("HH:mm"));
        _staleBanner.Visible = true;
    }

    private void UpdateRelationButton()
    {
        var all = _currentResult?.ModRelations ?? new List<ModRelation>();
        _relationButton.Text = string.Format(L.T(_currentLang, "RelationOpen"), RelationReviewForm.Pending(all));
        _relationWanted = all.Count > 0;
        _relationButton.Visible = _relationWanted;
        MeasureToolbar("Measure:RelationButton");
    }

    /// <summary>
    /// The review window for pairs of mods that look like one mod twice over. It is not modal and
    /// only ever one is open: reopening brings the existing one forward so a decision made in it
    /// is never made against a stale list.
    /// </summary>
    private void OpenRelationReview()
    {
        if (_currentResult == null || _currentResult.ModRelations.Count == 0) return;
        if (_relationForm is { IsDisposed: false })
        {
            _relationForm.Activate();
            return;
        }
        _relationForm = new RelationReviewForm(_currentResult.ModRelations, _currentLang,
            SetModEnabled,
            CoexistSide,
            MakeModsCoexist, RememberRelationDecision,
            mod => OpenInExplorer(Path.Combine(_modsPathTextBox.Text, mod)),
            mod => OpenHomepage(HomepageOf(mod)),
            HomepageOf,
            // Read afresh rather than from the scan: the point is to see a change made since it.
            // A folder that is gone has no config.toml, and must not read as switched on.
            mod => Directory.Exists(Path.Combine(_modsPathTextBox.Text, mod))
                ? (LoadedPaths.Read(_modsPathTextBox.Text).IsActive(mod), true)
                : (false, false),
            r => RepairEngine.SharedModuleNames(_modsPathTextBox.Text, r.ModA, r.ModB).Count,
            TellModulesApart,
            pair =>
            {
                // Narrowed to one side of the pair: the repair only ever moved one of the two.
                _restorePreset = MovedSide(pair);
                RestoreBackupsButton_Click(this, EventArgs.Empty);
            });
        _relationForm.FormClosed += (_, _) => { _relationForm = null; UpdateRelationButton(); };
        _relationForm.Show(this);
    }

    /// <summary>
    /// Called when the review window has settled a pair, and with null when it has only noticed
    /// that a mod was switched off elsewhere -- there is nothing to write down for that, but the
    /// toolbar count and the conflict rows both change.
    /// </summary>
    private void RememberRelationDecision(ModRelation? relation)
    {
        if (_currentResult == null) return;
        if (relation == null)
        {
            _gateCache.Clear();
            UpdateRelationButton();
            PopulateConflictTree();
            return;
        }
        _currentResult.Inventory.ModRelationDecisions[relation.Key] = relation.Decision.ToString();
        _gateCache.Clear();
        AppendLog($"[RELATION] {relation.ModA} / {relation.ModB}: {relation.Decision}");
        UpdateRelationButton();
        if (!string.IsNullOrWhiteSpace(_inventoryPath))
        {
            var path = _inventoryPath;
            var snapshot = new Dictionary<string, string>(_currentResult.Inventory.ModRelationDecisions);
            _pendingSave = Task.Run(() =>
            {
                try { InventoryStore.SaveRelationDecisions(path, snapshot); }
                catch (Exception ex) { Log.Info("UI", $"[ERROR] SaveRelationDecisions: {ex.Message}"); }
            });
        }
        PopulateConflictTree();
    }

    /// <summary>
    /// A decision this mod was part of is a record of files that were changed. Putting those files
    /// back is what taking the decision back means -- the review window's own undo button was
    /// removed for saying otherwise -- so the record goes with them. Left behind, the pair reads
    /// as settled while the mod on disk is the author's again, and the review window never offers
    /// it a second time.
    /// </summary>
    private void ForgetRelationDecisionsAbout(string mod)
    {
        // The file first, because that is where the decision lives and this window's copy of it
        // may be older -- a scan, or a restart, and the copy no longer holds what the file does.
        // Done the other way round, restoring Mod A left the pair settled on disk
        // and the review window never offered it again.
        var gone = new List<string>();
        if (!string.IsNullOrWhiteSpace(_inventoryPath))
        {
            try { gone = InventoryStore.ForgetRelationDecisionsAbout(_inventoryPath, mod); }
            catch (Exception ex) { Log.Info("UI", $"[ERROR] ForgetRelationDecisionsAbout: {ex.Message}"); }
        }

        // The copy this window reads is brought in line whether or not the file held anything,
        // so the row stops reading as settled without waiting for the next scan.
        if (_currentResult != null)
        {
            foreach (var key in _currentResult.Inventory.ModRelationDecisions.Keys
                         .Where(k => ModRelation.KeyNames(k, mod)).ToList())
            {
                _currentResult.Inventory.ModRelationDecisions.Remove(key);
                if (!gone.Contains(key)) gone.Add(key);
            }
        }

        if (gone.Count == 0) return;
        _gateCache.Clear();
        AppendLog($"[RESTORE] {mod}: 已撤销 {gone.Count} 条与它有关的核实决定");
    }

    /// <summary>
    /// Switch a mod off, or back on, the way DivaModManager does: its own config.toml carries the
    /// enabled flag and the loader's config.toml lists it in priority. The two agree across all
    /// 676 mod folders here -- every mod in priority has enabled = true and every mod outside it
    /// has enabled = false -- so writing only one would leave them disagreeing.
    ///
    /// Switching off remembers where the mod sat in priority. That list is the load order, so
    /// switching back on appends nothing: it goes back at its own index, or the game would start
    /// reading someone else's files in place of its own.
    /// </summary>
    private bool SetModEnabled(string mod, bool on)
    {
        if (RefuseWhileWorking()) return false;
        try
        {
            var modsRoot = _modsPathTextBox.Text;
            var loaderConfig = LoaderConfigPath();
            if (loaderConfig == null || !File.Exists(loaderConfig))
                throw new FileNotFoundException($"找不到 {loaderConfig}");

            // Every reason to refuse is asked before the first write, so a refusal changes no file.
            var text = File.ReadAllText(loaderConfig);
            var own = Path.Combine(modsRoot, mod, "config.toml");
            var ownText = File.Exists(own) ? File.ReadAllText(own) : null;
            if (LoaderConfig.WhyCannotSwitch(text, ownText, mod) is { } why)
                throw new InvalidOperationException(why);

            var backup = LoaderConfig.Backup(loaderConfig);
            var order = LoaderConfig.ReadPriority(text);

            int at;
            if (on)
            {
                var wanted = _currentResult != null
                             && _currentResult.Inventory.DisabledByToolAt.TryGetValue(mod, out var saved)
                    ? saved : -1;
                at = LoaderConfig.Insert(order, mod, wanted);
                _currentResult?.Inventory.DisabledByToolAt.Remove(mod);
            }
            else
            {
                at = LoaderConfig.Remove(order, mod);
                if (_currentResult != null && at >= 0) _currentResult.Inventory.DisabledByToolAt[mod] = at;
            }

            var newOwn = LoaderConfig.SetEnabled(ownText!, on);
            File.WriteAllText(loaderConfig, LoaderConfig.WritePriority(text, order));
            File.WriteAllText(own, newOwn);

            AppendLog(string.Format(L.T(_currentLang, on ? "RelationEnabled" : "RelationDisabled"),
                mod, at + 1, Path.GetFileName(backup)));
            if (on) _disabledMods.Remove(mod); else _disabledMods.Add(mod);
            SaveDisabledByTool();
            _gateCache.Clear();
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, L.T(_currentLang, "RelationTitle"),
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            AppendLog($"[ERROR] {(on ? "启用" : "禁用")} {mod} 失败: {ex.Message}");
            return false;
        }
    }

    private void SaveDisabledByTool()
    {
        if (_currentResult == null || string.IsNullOrWhiteSpace(_inventoryPath)) return;
        var path = _inventoryPath;
        var snapshot = new Dictionary<string, int>(_currentResult.Inventory.DisabledByToolAt);
        _pendingSave = Task.Run(() =>
        {
            try { InventoryStore.SaveDisabledByTool(path, snapshot); }
            catch (Exception ex) { Log.Info("UI", $"[ERROR] SaveDisabledByTool: {ex.Message}"); }
        });
    }

    /// <summary>
    /// Ask for a suffix per side, then put it on the module names the two mods share. The suffix
    /// is typed rather than taken from the mod folder: a folder's name is not always anything to
    /// do with the mod, and only the user can say what tells the two apart.
    /// </summary>
    private void TellModulesApart(ModRelation r)
    {
        if (RefuseWhileWorking()) return;
        try
        {
            using var ask = new TellApartForm(_currentLang, _modsPathTextBox.Text, r.ModA, r.ModB);
            if (ask.ShowDialog(this) != DialogResult.OK) return;

            var report = _repairEngine.TellModulesApart(_modsPathTextBox.Text, r.ModA, r.ModB, ask.Suffixes);
            AppendLog("[REPAIR] " + report.Replace(Environment.NewLine, " / "));
            MessageBox.Show(this, report, L.T(_currentLang, "RelationTellApartTitle"),
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] 改名失败: {ex.Message}");
            MessageBox.Show(this, ex.Message, L.T(_currentLang, "RelationTellApartTitle"),
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    /// <summary>
    /// The side of a pair 两个都保留 moves. Protection says the other side moves, so it is the
    /// side that is not protected; with both protected or neither, the first. It used to be the
    /// first whatever it was.
    /// </summary>
    private string CoexistSide(ModRelation r) =>
        IsProtected(r.ModA) && !IsProtected(r.ModB) ? r.ModB : r.ModA;

    /// <summary>
    /// The side of a pair whose files a repair changed, for the review window's restore button.
    /// Read from repair_state.json rather than worked out again, because protection may have
    /// changed since: the side with repaired files, and only when neither or both have any does
    /// it fall back to the side 两个都保留 would move today.
    /// </summary>
    private string MovedSide(ModRelation r)
    {
        HashSet<string> changed;
        // Unreadable, the restore window says so itself when it opens; the preset only narrows it.
        try
        {
            changed = RepairStateStore.Load(_modsPathTextBox.Text).Entries
                .Select(e => e.ModName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (RepairStateUnreadableException) { return CoexistSide(r); }
        var a = changed.Contains(r.ModA);
        var b = changed.Contains(r.ModB);
        return a == b ? CoexistSide(r) : a ? r.ModA : r.ModB;
    }

    private bool MakeModsCoexist(ModRelation relation, string modToMove)
    {
        if (RefuseWhileWorking()) return false;
        if (_currentResult == null) return false;
        // SideToMove picks the unprotected side where there is one, so this asks only when both are.
        var agreed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (IsProtected(modToMove))
        {
            if (!AskToChangeProtected(new[] { modToMove })) return false;
            agreed.Add(modToMove);
        }
        try
        {
            // The engine the scan handed its object set names to. A fresh one has none, and
            // renaming a set two mods both claim is refused without them -- so every object set
            // name clash in a coexist came back as "请先扫描一次再修复" no matter how recently
            // the library had been scanned.
            var report = _repairEngine
                .MakeCoexist(_modsPathTextBox.Text, relation, modToMove, _currentResult, agreed);
            MessageBox.Show(this, report, L.T(_currentLang, "RelationCoexist"),
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, L.T(_currentLang, "RelationCoexist"),
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            AppendLog($"[ERROR] 共存修复失败: {ex.Message}");
            return false;
        }
    }

    private void SaveProtectedMods()
    {
        if (_currentResult == null || string.IsNullOrWhiteSpace(_inventoryPath)) return;
        var snapshot = new HashSet<string>(_currentResult.Inventory.ProtectedMods, StringComparer.OrdinalIgnoreCase);
        var path = _inventoryPath;
        _pendingSave = Task.Run(() =>
        {
            try { InventoryStore.SaveProtectedMods(path, snapshot); }
            catch (Exception ex) { Log.Info("UI", $"[ERROR] SaveProtectedMods: {ex.Message}"); }
        });
    }

    /// <summary>
    /// Tick every other claimant in every conflict this mod takes part in, and none of its
    /// own. The one-off form of protection: for when this run should leave a mod alone
    /// without that becoming a standing rule.
    /// </summary>
    private void SelectAllOpponentsOfSelectedMod()
    {
        var node = _modTree.SelectedNode;
        if (node == null || _currentResult == null || _conflictMap == null) return;
        var tags = ParseNodeTag(node);
        if (tags.Length < 2 || tags[0] != TagMod) return;

        var modName = tags[1];
        if (!_conflictMap.TryGetValue(modName, out var details)) return;

        int picked = 0, skipped = 0;
        foreach (var detail in details)
        {
            if (!IsRowVisible(modName, detail.Type, detail.Id)) { skipped++; continue; }

            foreach (var opponent in detail.Opponents)
            {
                // The gate's answers -- the base game never moves, a protected mod keeps its
                // number, a hidden one is outside what the current filters say this run is
                // about -- and one of this command's own: a disabled mod is not loaded, so
                // moving it settles nothing.
                var key = (opponent.ModName, detail.Type, detail.Id);
                if (_disabledMods.Contains(opponent.ModName)
                    || _ticks.GateFor(key, TickSource.ByCommand) != TickGate.Free)
                {
                    skipped++;
                    continue;
                }

                if (_ticks.Add(key, TickSource.ByCommand)) picked++;
            }
        }

        AppendLog(string.Format(L.T(_currentLang, "FixAllOpponentsDone"), picked, skipped));
        AfterBulkSelectionChange();
    }

    private void BuildContextMenu()
    {
        _treeContextMenu.Items.Clear();
        // Grouped by what each command does: the ones that change a mod's numbers, then the
        // decisions kept about a mod, then the ones that only open a folder or a page -- the row's
        // own mod first, each other mod after it, and every side at once last. Opening the
        // folders sat between the repairs and the protection, and every side at once sat between
        // this mod and the next one.
        //
        // Every command is held by name. Counted by position, the separator above the file page's
        // commands was missed once, every index after it was off by one, and "stop ignoring this
        // row" was left showing on every row of both pages.
        _fixSelfItem = AddMenuCommand("FixSelf", () => FixSelfButton_Click(this, EventArgs.Empty));
        _fixOpponentItem = AddMenuCommand("FixOpponent", () => FixOpponentButton_Click(this, EventArgs.Empty));
        // A mod's own row: every conflict it has, and setting the whole mod aside. They were
        // buttons under the mod's details while the same row's other commands were here.
        _fixModItem = AddMenuCommand("FixThisMod", () => FixModButton_Click(this, EventArgs.Empty));
        _treeContextMenu.Items.Add(new ToolStripSeparator());
        _ignoreConflictItem = AddMenuCommand("IgnoreConflict", () => IgnoreConflictButton_Click(this, EventArgs.Empty));
        _restoreConflictItem = AddMenuCommand("Restore", () => RestoreButton_Click(this, EventArgs.Empty));
        _ignoreModItem = AddMenuCommand("IgnoreThisMod", () => IgnoreModButton_Click(this, EventArgs.Empty));
        _unignoreModItem = AddMenuCommand("UnignoreThisMod", () => RestoreModButton_Click(this, EventArgs.Empty));
        _treeContextMenu.Items.Add(new ToolStripSeparator());
        _protectItem = AddMenuCommand("ProtectMod", () => ToggleProtection(true));
        _unprotectItem = AddMenuCommand("UnprotectMod", () => ToggleProtection(false));
        _fixAllOpponentsItem = AddMenuCommand("FixAllOpponents", SelectAllOpponentsOfSelectedMod);
        _treeContextMenu.Items.Add(new ToolStripSeparator());
        _openFolderItem = AddMenuCommand("OpenFolder", OpenSelectedInExplorer);
        _openHomepageItem = AddMenuCommand("OpenHomepage", OpenSelectedHomepage);
        // The file page's commands.
        _fileRowSeparator = new ToolStripSeparator();
        _treeContextMenu.Items.Add(_fileRowSeparator);
        _copyPathItem = (ToolStripMenuItem)_treeContextMenu.Items.Add(
            L.T(_currentLang, "CopyPath"), null, (_, _) => CopySelectedPath());
        _ignoreRowItem = (ToolStripMenuItem)_treeContextMenu.Items.Add(
            L.T(_currentLang, "IgnoreRow"), null, (_, _) => SetRowIgnored(true));
        _unignoreRowItem = (ToolStripMenuItem)_treeContextMenu.Items.Add(
            L.T(_currentLang, "UnignoreRow"), null, (_, _) => SetRowIgnored(false));
        _fillPicturesItem = (ToolStripMenuItem)_treeContextMenu.Items.Add(
            "", null, (_, _) => FillPicturesFromMenu());
        // A conflict row names two mods -- this one and the one it clashes with -- so a command
        // reading just "open folder" cannot say which it means. Both are offered, each naming
        // its mod. 15 separator, 16 the opponent's folder, 17 the opponent's page.
        // Anything past here is rebuilt every time the menu opens, because what it says depends
        // on who the other mods in the conflict are; see RebuildOpponentCommands.
        _fixedMenuItems = _treeContextMenu.Items.Count;
    }

    private ToolStripMenuItem _fixSelfItem = null!, _fixOpponentItem = null!, _fixModItem = null!;
    private ToolStripMenuItem _ignoreModItem = null!, _unignoreModItem = null!;
    private ToolStripMenuItem _ignoreConflictItem = null!, _restoreConflictItem = null!;
    private ToolStripMenuItem _protectItem = null!, _unprotectItem = null!, _fixAllOpponentsItem = null!;
    private ToolStripMenuItem _openFolderItem = null!, _openHomepageItem = null!;

    private ToolStripMenuItem AddMenuCommand(string textKey, Action onClick) =>
        (ToolStripMenuItem)_treeContextMenu.Items.Add(L.T(_currentLang, textKey), null, (_, _) => onClick());

    /// <summary>The commands that act on a numbered conflict, or on what is decided about a mod.</summary>
    private void HideConflictCommands()
    {
        foreach (var item in new[] { _fixSelfItem, _fixOpponentItem, _fixModItem, _ignoreConflictItem, _restoreConflictItem,
                                     _ignoreModItem, _unignoreModItem, _protectItem, _unprotectItem, _fixAllOpponentsItem })
            item.Visible = false;
    }

    /// <summary>
    /// One separator between two groups that both have a command showing, and none at the top,
    /// at the bottom, or two in a row. Worked out from what is showing, rather than set by hand
    /// on each path: set by hand, a row with nothing in a middle group -- an opponent row has no
    /// ignore command -- got two separators with nothing between them.
    ///
    /// Available rather than Visible, for the reason given in TreeContextMenu_Opening.
    /// </summary>
    private static void TidySeparators(ToolStripItemCollection items)
    {
        ToolStripSeparator? pending = null;
        var anyShown = false;
        foreach (ToolStripItem item in items)
        {
            if (item is ToolStripSeparator separator)
            {
                separator.Available = false;
                if (anyShown) pending ??= separator;
                continue;
            }
            if (!item.Available) continue;
            if (pending != null) { pending.Available = true; pending = null; }
            anyShown = true;
        }
    }

    /// <summary>
    /// What the file page's repair would act on for this row: the whole section, one mod's files,
    /// or the one file. Empty when the row is not one of that section's.
    /// </summary>
    private (List<SpriteSetMismatch> Rows, string Text) FillPicturesTarget(TreeNode node, string[] tags)
    {
        var none = (new List<SpriteSetMismatch>(), "");
        if (tags.Length == 0 || _currentResult == null) return none;

        // The section is told from the others by what its rows are, rather than by a tag of its
        // own: every section carries the same one, and giving this one a different tag would have
        // to be understood everywhere that tag is read.
        if (tags[0] == TagFileSection)
        {
            if (node.Nodes.Count == 0
                || (node.Nodes[0].Tag as string)?.StartsWith(TagSprSetMod + "|", StringComparison.Ordinal) != true)
                return none;
            var all = _mismatchRows.SelectMany(g => g).ToList();
            if (all.Count == 0) return none;
            return (all, string.Format(L.T(_currentLang, "FillPicturesSection"), all.Count));
        }

        if (tags[0] == TagSprSetMod && tags.Length > 1 && int.TryParse(tags[1], out var group)
            && group >= 0 && group < _mismatchRows.Count)
        {
            var mine = _mismatchRows[group].ToList();
            return (mine, string.Format(L.T(_currentLang, "FillPicturesMod"), mine.Count));
        }

        if (tags[0] == TagSprSetFile && tags.Length > 2
            && int.TryParse(tags[1], out var owner) && int.TryParse(tags[2], out var row)
            && owner >= 0 && owner < _mismatchRows.Count)
        {
            // The same order BuildSpriteSetMismatchChildren laid the rows out in.
            var ordered = _mismatchRows[owner]
                .OrderBy(m => m.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
            if (row < 0 || row >= ordered.Count) return none;
            var one = ordered[row];
            return (new List<SpriteSetMismatch> { one },
                    string.Format(L.T(_currentLang, "FillPicturesOne"), string.Join("、", one.MissingSprites)));
        }
        return none;
    }

    /// <summary>Run the repair on whatever the menu was opened on.</summary>
    private void FillPicturesFromMenu()
    {
        if (_fillPicturesItem?.Tag is List<SpriteSetMismatch> rows && rows.Count > 0)
            _ = FillPicturesAsync(rows);
    }

    /// <summary>
    /// Put the pictures into the archives the game loads, off the UI thread so the window keeps
    /// answering and the stop button can be taken. Files that could not be done are logged one by
    /// one; the rest stand.
    /// </summary>
    private async Task FillPicturesAsync(List<SpriteSetMismatch> rows)
    {
        var root = _modsPathTextBox.Text;
        if (rows.Count == 0 || string.IsNullOrWhiteSpace(root)) return;
        if (RepairEngine.IsGameRunning())
        {
            MessageBox.Show(this, L.T(_currentLang, "GameRunningBlock"), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var failures = new List<string>();
        var done = new List<SpriteSetMismatch>();
        _stopCancel = new CancellationTokenSource();
        var token = _stopCancel.Token;
        SetBusy(true);
        _stopButton.Text = L.T(_currentLang, "StopWork");
        _stopButton.Enabled = true;
        _stopButton.Visible = true;
        _progressBar.Style = ProgressBarStyle.Continuous;
        _progressBar.Maximum = rows.Count;
        _progressBar.Value = 0;
        try
        {
            await Task.Run(() =>
            {
                int at = 0;
                done = _repairEngine.AddMissingPictures(root, rows, () =>
                {
                    if (token.IsCancellationRequested) return false;
                    var position = System.Threading.Interlocked.Increment(ref at);
                    BeginInvoke(() => _progressBar.Value = Math.Min(position, _progressBar.Maximum));
                    return true;
                }, failures);
            });
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] 补图失败: {ex.Message}");
        }
        finally
        {
            _stopCancel?.Dispose();
            _stopCancel = null;
            _stopButton.Visible = false;
            SetBusy(false);
            _progressBar.Value = _progressBar.Maximum;
        }

        foreach (var line in failures) AppendLog($"[SKIP] {line}");

        // The section shows what the scan worked out, and writing a file does not change that on
        // its own: without this the rows just repaired stayed on screen and there was no telling
        // from the window whether anything had happened.
        if (done.Count > 0 && _currentResult != null)
        {
            var repaired = new HashSet<SpriteSetMismatch>(done);
            _currentResult.SpriteSetMismatches.RemoveAll(repaired.Contains);
            PopulateConflictTree();
        }

        var summary = string.Format(L.T(_currentLang, "FillPicturesDone"), rows.Count, done.Count);
        _progressLabel.Text = summary;
        AppendLog($"[SPRITE] {summary}");
    }

    /// <summary>
    /// Said once a scan is done, because nothing on screen tells the user that a mod they have
    /// installed makes other mods' thumbnails draw nothing until that section is opened.
    /// </summary>
    private void ShowFillPicturesPrompt()
    {
        var rows = _currentResult?.SpriteSetMismatches;
        if (rows == null || rows.Count == 0) return;
        // A screenshot run scans too, and a dialog in front of the window is all that gets
        // photographed -- which is how the section this prompt is about could not be looked at.
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DIVASCANNER_UI_PREVIEW"))) return;
        var asking = string.Join("、", rows.Select(r => r.ModName)
                                           .Distinct(StringComparer.OrdinalIgnoreCase)
                                           .OrderBy(m => m, StringComparer.OrdinalIgnoreCase));
        var mods = rows.Select(r => r.LoadedFrom).Distinct(StringComparer.OrdinalIgnoreCase).Count();

        var repairAll = new TaskDialogButton(L.T(_currentLang, "FillPicturesAll"));
        var goThere = new TaskDialogButton(L.T(_currentLang, "FillPicturesGoToFiles"));
        var close = new TaskDialogButton(L.T(_currentLang, "FillPicturesClose"));
        var page = new TaskDialogPage
        {
            Caption = Text,
            Heading = asking,
            Text = string.Format(L.T(_currentLang, "FillPicturesPrompt"), asking, mods, rows.Count),
            Buttons = { repairAll, goThere, close },
            DefaultButton = close
        };
        var picked = TaskDialog.ShowDialog(this, page);
        if (picked == repairAll) _ = FillPicturesAsync(rows.ToList());
        else if (picked == goThere) _tabs.SelectedTab = _tabFiles;
    }

    private void TreeContextMenu_Opening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_modTree.SelectedNode is not { } node || _fixedMenuItems == 0) { e.Cancel = true; return; }
        PrepareTreeMenu(node, e);
        // Separators are settled once every command has been shown or hidden, whichever way
        // PrepareTreeMenu went, and a menu left with nothing in it is not opened.
        //
        // Available, not Visible: while the menu is still opening nothing is on screen, and
        // Visible answers false for every item until it is -- so asking Visible here cancelled
        // the menu every time.
        TidySeparators(_treeContextMenu.Items);
        if (_treeContextMenu.Items.Cast<ToolStripItem>().All(x => !x.Available)) e.Cancel = true;
    }

    private void PrepareTreeMenu(TreeNode node, System.ComponentModel.CancelEventArgs e)
    {
        var tags = ParseNodeTag(node);
        // Worked out before anything else, because every path out of this method returns.
        var fill = FillPicturesTarget(node, tags);
        // Kept as a plain answer rather than read back off the item: a ToolStripItem's Visible is
        // false while its menu is closed, which is exactly when this method runs, so asking the
        // item later said no on every row and the file rows were left with no menu at all.
        bool canFill = fill.Rows.Count > 0;
        if (_fillPicturesItem != null)
        {
            _fillPicturesItem.Visible = canFill;
            _fillPicturesItem.Text = fill.Text;
            _fillPicturesItem.Tag = fill.Rows;
        }
        bool isConflict = tags.Length > 0 && tags[0] == TagConflict;
        bool isOpponent = tags.Length > 0 && tags[0] == TagOpponent;
        bool isMod = tags.Length > 0 && tags[0] == TagMod;
        bool isSearchHit = tags.Length > 0 && tags[0] == TagSearchHit;
        // A row the whole-library search found is on whichever page was in front, and neither
        // page's rules fit it: nothing about it is repairable, and it is not one of the file
        // page's own rows either. What it does have is a file to open and a path to copy.
        bool isFoundFile = tags.Length > 1 && tags[0] == TagFoundFile && tags[1] != "-1";
        bool ignored = tags.Length > 6 && tags[6] == "1";
        bool repairable = isConflict || isOpponent;
        // The base game never changes, so nothing offers to repair it: not on its own row, and not
        // as "the other side" of a clash it is the only other side of. 修复对方 means one mod; with
        // several, the rows under this one each name theirs. The buttons that used to sit under the
        // details knew both rules and the menu knew neither, so it offered to repair the base game.
        static bool IsBase(string mod) => string.Equals(mod, ScanEngine.BaseGameName, StringComparison.Ordinal);
        var others = isConflict ? OpponentsOfSelected(tags) : new List<string>();
        _fixSelfItem.Visible = repairable && !IsBase(tags[1]);
        _fixOpponentItem.Visible = isConflict ? others.Count == 1 && !IsBase(others[0])
                                 : isOpponent && tags.Length > 4 && !IsBase(tags[4]);
        _ignoreConflictItem.Visible = isConflict && !ignored;
        _restoreConflictItem.Visible = isConflict && ignored;
        // A mod set aside as a whole has nothing to repair until it is brought back.
        var modIgnored = isMod && (_currentResult?.Inventory.IgnoredConflicts.Contains(IgnoredModKey(tags[1])) ?? false);
        _fixModItem.Visible = isMod;
        _fixModItem.Enabled = !modIgnored;
        _ignoreModItem.Visible = isMod && !modIgnored;
        _unignoreModItem.Visible = isMod && modIgnored;
        // Set on every path. Left alone here, they kept whatever the last row had asked for, so
        // after a file page row naming several mods the conflict rows lost them.
        _openFolderItem.Visible = _openHomepageItem.Visible = true;

        // On an opponent row the two repair commands mean the opposite mods, so name them.
        if (isOpponent && tags.Length > 4)
        {
            _fixSelfItem.Text = L.T(_currentLang, "FixThisOpponent");
            _fixOpponentItem.Text = string.Format(L.T(_currentLang, "FixNamed"), tags[4]);
        }
        else
        {
            _fixSelfItem.Text = L.T(_currentLang, "FixSelf");
            _fixOpponentItem.Text = L.T(_currentLang, "FixOpponent");
        }

        // Greyed rather than hidden, so it is clear the link exists for other mods.
        _openHomepageItem.Enabled = HomepageOfNode(node) != null;

        // A conflict row names two mods and reads as being about the one it points at, so a bare
        // "open folder" opened the wrong one as often as the right one. Each command now says
        // whose folder it means, and the other side gets its own pair.
        var opponents = isConflict ? OpponentsOfSelected(tags) : new List<string>();
        var self = isConflict || isOpponent || isMod ? tags[1] : null;
        _openFolderItem.Text = self != null
            ? string.Format(L.T(_currentLang, "OpenFolderOf"), self)
            : L.T(_currentLang, "OpenFolder");
        _openHomepageItem.Text = self != null
            ? string.Format(L.T(_currentLang, "OpenHomepageOf"), self)
            : L.T(_currentLang, "OpenHomepage");

        RebuildOpponentCommands(opponents, tags);

        // Protection belongs to a mod, so a row that stands for one mod carries the commands
        // under either arrangement. They were on the mod's own row only, which the by-ID
        // arrangement does not have, so protecting a mod meant switching arrangement to do it.
        var protectable = ModToProtect(node, tags);
        var protectedNow = protectable != null && IsProtected(protectable);
        _protectItem.Visible = protectable != null && !protectedNow;
        _unprotectItem.Visible = protectable != null && protectedNow;
        _fixAllOpponentsItem.Visible = isMod;

        // The file page shares this menu: nothing there is repairable, but every row names a
        // file to open, a path to copy, a mod whose page can be opened, and can be set aside.
        if (isFoundFile)
        {
            HideConflictCommands();
            ShowFileRowCommands(copyPath: true, ignore: false, unignore: false);
            return;
        }

        var fileRow = FileRowKey(node);
        var onFilePage = FilesTabActive && IsFileRow(node);
        if (onFilePage)
        {
            var rowMods = ModsOfFileRow(tags);
            var onlyMod = rowMods.Count == 1 ? rowMods[0] : null;

            // One mod: the two commands stay where they are, each naming it. Several: the row
            // stands for a file, no folder or page is "the" one, so every mod gets its own pair
            // below instead.
            HideConflictCommands();
            _openFolderItem.Visible = _openHomepageItem.Visible = onlyMod != null;
            if (onlyMod != null)
            {
                _openFolderItem.Text = string.Format(L.T(_currentLang, "OpenFolderOf"), onlyMod);
                _openHomepageItem.Text = string.Format(L.T(_currentLang, "OpenHomepageOf"), onlyMod);
                _openHomepageItem.Enabled = HomepageOfMod(onlyMod) != null;
                AddFileRowModCommands(new List<string>());
            }
            else
            {
                AddFileRowModCommands(rowMods);
            }

            // 复制路径 only where there is a file to name. A row standing for a file the game
            // cannot find has only a bare file name, which pastes into nothing.
            // 忽略这一项（不再列出） and 取消忽略 are held back here rather than removed;
            // see FilePageUsesIgnoreList for why.
            var already = FilePageUsesIgnoreList && fileRow != null && IsRowIgnored(fileRow);
            ShowFileRowCommands(copyPath: PathOfNode(node) != null,
                                ignore: FilePageUsesIgnoreList && fileRow != null && !already,
                                unignore: already);
            return;
        }

        ShowFileRowCommands(copyPath: false, ignore: false, unignore: false);
        // A section heading and a file row have nothing else to offer, so without this the menu
        // would be cancelled and the repair could not be reached from them at all.
        if (canFill)
        {
            HideConflictCommands();
            _openFolderItem.Visible = _openHomepageItem.Visible = false;
            return;
        }
        if (!isConflict && !isMod && !isOpponent && !isSearchHit) e.Cancel = true;
    }

    /// <summary>
    /// What identifies a row of the file page for the ignore list: the path for an overlapping
    /// file, the mod and the file name for a missing one, the mod and the path for a copy of the
    /// game's own file. Null on rows that stand for something else.
    /// </summary>
    /// <summary>
    /// Whether this is a row of the file page at all, which is a different question from whether
    /// the ignore list can name it. 复制路径 needs only the first; 忽略这一项（不再列出） needs
    /// both. Answering the first with the second took the whole right-click menu away from every
    /// row of four sections under 按文件, 复制路径 included.
    /// </summary>
    private bool IsFileRow(TreeNode? node)
    {
        if (node == null) return false;
        var tags = ParseNodeTag(node);
        if (tags.Length < 2) return false;
        return tags[0] is TagOverlapFile or TagOverlapLostMod or TagOverlapModFiles or TagVanillaMod
                       or TagMissingMod or TagSpriteMod
                       or TagChainMod or TagSprSetMod or TagVanillaFile or TagOverlapVersion
                       or TagMissingEntry or TagChainEntry;
    }

    private string? FileRowKey(TreeNode? node)
    {
        if (node == null) return null;
        var tags = ParseNodeTag(node);
        if (tags.Length < 2) return null;
        switch (tags[0])
        {
            case TagOverlapFile when int.TryParse(tags[1], out var i) && i >= 0 && i < _overlapRows.Count:
                return $"FileOverlap|{_overlapRows[i].RelativePath}";
            case TagOverlapLostMod when int.TryParse(tags[1], out var m) && m >= 0 && m < _overlapLosses.Count:
                return $"FileMod|{_overlapLosses[m].Mod}";
            case TagOverlapModFiles when int.TryParse(tags[1], out var sm) && sm >= 0 && sm < _overlapModFiles.Count:
                return $"FileMod|{_overlapModFiles[sm].Mod}";
            // What these rows stand for is worked out in one place; see GroupOfFileRow. Under
            // 按文件 a row is a file, so that is what hiding it names. The two shapes live in one
            // list and are both honoured whichever arrangement is on screen, so a row hidden here
            // stays hidden after switching arrangement and after a rescan.
            case TagMissingMod:
            case TagSpriteMod:
            case TagChainMod:
            case TagSprSetMod:
                return GroupOfFileRow(tags) is { } row
                    ? _rowsBuiltAs == FileRowArrangement.ByFile
                        ? $"MissingFile|file|{row}" : $"MissingFile|{row}"
                    : null;
            case TagVanillaFile when int.TryParse(tags[1], out var v) && v >= 0 && v < _vanillaRows.Count:
                return $"VanillaCopy|{_vanillaRows[v].ModName}|{_vanillaRows[v].RelativePath}";
            // A version is one of the copies at a path, and the ignore list works by path, so a
            // version row answers with its parent's key rather than with nothing -- which is what
            // left these rows with no right-click menu at all.
            case TagOverlapVersion when OverlapVersionOf(tags).Overlap is { } o:
                return $"FileOverlap|{o.RelativePath}";
            default:
                return null;
        }
    }

    private bool IsRowIgnored(string key) =>
        _currentResult?.Inventory.IgnoredConflicts.Contains(key) == true;

    /// <summary>Whether a file-page row belongs in the tree at all.</summary>
    /// <summary>
    /// Whether 文件覆盖与缺失 hides the rows the ignore list names. Disabled because the
    /// page's own 忽略这一项（不再列出） never earned its place -- it only stopped a row being
    /// drawn, nothing else read it, and file-page rows were rarely if ever ignored -- while
    /// it did quietly shrink the count in every heading. Left off rather than consulted silently:
    /// with the command and 显示忽略项 both hidden, a file-page entry arriving in someone else's
    /// mod_inventory.json would hide a row with no way on screen to bring it back.
    /// Not a const: that would make the second half of FileRowVisible unreachable and warn.
    /// </summary>
    private static readonly bool FilePageUsesIgnoreList = false;

    private bool FileRowVisible(string key) =>
        !FilePageUsesIgnoreList || _showIgnoredCheck.Checked || !IsRowIgnored(key);

    /// <summary>Marks a row that is only there because the user asked to see what they set aside.</summary>
    private void MarkIfIgnored(TreeNode node, string key)
    {
        if (!IsRowIgnored(key) || _strikeoutFont == null) return;
        node.NodeFont = _strikeoutFont;
    }

    /// <summary>
    /// Sets a file-page row aside, or brings it back. It goes in the same list the conflict page
    /// uses, which is already written into mod_inventory.json and survives a rescan.
    /// </summary>
    private void SetRowIgnored(bool ignored)
    {
        var key = FileRowKey(_modTree.SelectedNode);
        if (key == null || _currentResult == null) return;

        if (ignored) _currentResult.Inventory.IgnoredConflicts.Add(key);
        else _currentResult.Inventory.IgnoredConflicts.Remove(key);

        var path = Path.Combine(_modsPathTextBox.Text, "mod_inventory.json");
        try { InventoryStore.SaveIgnoredConflicts(path, _currentResult.Inventory.IgnoredConflicts); }
        catch (Exception ex) { AppendLog($"[ERROR] 保存忽略列表失败: {ex.Message}"); }

        Timed("PopulateConflictTree", PopulateConflictTree);
    }

    /// <summary>
    /// Turn one file back by what the repair wrote down, for when its backup is gone. The engine
    /// refuses unless the file is still what this tool last wrote, so what comes back is either
    /// what it did or why it would not.
    /// </summary>
    private void RevertSelectedByRecord(ListView list, Form dialog, string root)
    {
        if (_currentResult == null) return;
        if (list.SelectedItems.Count == 0
            || list.SelectedItems[0].Tag is not RepairEngine.BackupInfo info) return;

        var title = L.T(_currentLang, "RevertByRecord");
        try
        {
            // Asked first, as the whole-change item asks: this writes the mod's file. It used to
            // write at the click.
            var planned = _repairEngine.RevertOneFilePreview(root, info.RelativePath);
            var ask = string.Format(L.T(_currentLang, "RevertFileConfirm"), info.RelativePath, planned.Count,
                                    string.Join(Environment.NewLine, planned.Select(p => "    " + p)));
            if (MessageBox.Show(dialog, ask, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            // RevertOneFile writes the [REVERT] line itself; written here too, it showed twice.
            var steps = _repairEngine.RevertOneFile(root, info.RelativePath, _currentResult.Inventory);
            Chime.RestoreFinished();
            MessageBox.Show(dialog, string.Join(Environment.NewLine, steps), title,
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            AppendLog($"[REVERT] {info.RelativePath}: {ex.Message}");
            MessageBox.Show(dialog, ex.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>
    /// Take back one Module, Customize or Costume ID change by its record, every file of it at
    /// once, after naming them all. See RepairEngine.RevertModuleMove for what it checks first.
    /// </summary>
    private void RevertMoveByRecord(RepairEngine.ModuleMove move, Form dialog, string root)
    {
        if (_currentResult == null) return;
        var title = string.Format(L.T(_currentLang, "RevertMoveByRecord"), IdTypes.Label(move.Type),
                                  move.OldId, move.NewId, move.Files.Count);
        var files = string.Join(Environment.NewLine, move.Files.Select(f => f.GoesBackTo == null
            ? "    " + f.Now
            : "    " + f.Now + string.Format(L.T(_currentLang, "RenamedBackTo"), Path.GetFileName(f.GoesBackTo))));
        var ask = string.Format(L.T(_currentLang, "RevertMoveConfirm"), IdTypes.Label(move.Type),
                                move.OldId, move.NewId, move.Files.Count, files);
        if (MessageBox.Show(dialog, ask, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                            MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        try
        {
            // RevertModuleMove writes the [REVERT] line itself; written here too, it showed twice.
            var done = _repairEngine.RevertModuleMove(root, move.Files[0].Now);
            Chime.RestoreFinished();
            MessageBox.Show(dialog, string.Join(Environment.NewLine, done), title,
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            AppendLog($"[REVERT] {move.ModName}: {ex.Message}");
            MessageBox.Show(dialog, ex.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>The path behind the selected row, for pasting into a file manager or a message.</summary>
    private void CopySelectedPath()
    {
        var path = PathOfNode(_modTree.SelectedNode);
        if (path == null) return;
        try { Clipboard.SetText(path); AppendLog($"[UI] 已复制路径: {path}"); }
        catch (Exception ex) { AppendLog($"[ERROR] 复制路径失败: {ex.Message}"); }
    }

    // ==================== Actions ====================

    private async void FixModButton_Click(object? sender, EventArgs e)
    {
        if (_modTree.SelectedNode == null || _currentResult == null) return;
        if (RepairEngine.IsGameRunning())
        {
            MessageBox.Show(this, L.T(_currentLang, "GameRunningBlock"), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var tags = ParseNodeTag(_modTree.SelectedNode);
        if (tags[0] != TagMod) return;
        var mn = tags[1];
        if (_conflictMap == null || !_conflictMap.TryGetValue(mn, out var list)) return;

        // The same confirmation 批量修复 uses. This button used to repair every conflict the mod
        // has without a word -- the ones the filters hid, the ones the user had ignored, and the
        // base game's own entries this mod edits.
        var keys = list.Select(d => (mn, d.Type, d.Id)).Distinct().ToList();
        if (ConfirmRepair(keys, L.T(_currentLang, "FixThisMod")) is not { } confirmed) return;
        var allowed = confirmed.Select(c => (c.type, c.id)).ToHashSet();
        list = list.Where(d => allowed.Contains((d.Type, d.Id))).ToList();
        // ConfirmRepair named every protected mod among these and the user said yes to it.
        var agreed = ProtectedChangedBy(confirmed);

        SetBusy(true, string.Format(L.T(_currentLang, "RepairingMod"), mn));
        try
        {
            var root = _modsPathTextBox.Text;
            var inventory = _currentResult.Inventory;
            // await rather than ContinueWith, so a failure surfaces instead of
            // being swallowed and reported as success
            var records = await TimedAsync("RepairModConflicts", () => Task.Run(
                () => _repairEngine.RepairModConflicts(root, mn, list, inventory,
                                                       _currentResult.AllObjectSetNames, agreed)));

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

    /// <summary>
    /// After a restore, say whether the mods actually came back whole. A restore that put some of
    /// a mod's files back and not others leaves it worse than it was: the item table asking for
    /// an object set that is no longer there draws nothing, and no number is in conflict to show
    /// for it. The scan has just walked every module down to its files, so the answer is at hand.
    /// </summary>
    private void ReportChainAfterRestore(ScanResult result)
    {
        if (_checkAfterScan.Count == 0) return;
        var mods = _checkAfterScan;
        _checkAfterScan = new List<string>();

        var broken = result.ModuleChainBreaks
            .Where(b => mods.Contains(b.ModName, StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (broken.Count == 0)
        {
            AppendLog($"[RESTORE] 还原后检查：{mods.Count} 个 mod 的 Module 都能完整加载");
            return;
        }

        var affected = broken.Select(b => b.ModName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var modules = broken.Select(b => (b.ModName, b.ModuleId)).Distinct().Count();
        foreach (var one in broken.Take(20))
            AppendLog($"[RESTORE]     {one.ModName} Module #{one.ModuleId} {one.ModuleName}: {one.Kind}");
        AppendLog($"[RESTORE] 还原后检查：{modules} 个 Module 加载不完整，涉及 {affected.Count} 个 mod");

        MessageBox.Show(this,
            string.Format(L.T(_currentLang, "RestoreChainBroken"), modules, string.Join("、", affected.Take(6))),
            L.T(_currentLang, "RestoreBackups"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void RestoreModButton_Click(object? sender, EventArgs e)
    {
        if (_modTree.SelectedNode == null) return;
        var tags = ParseNodeTag(_modTree.SelectedNode);
        if (tags[0] != TagMod) return;
        var mn = tags[1];
        AppendLog($"[UNIGNORE] Mod '{mn}'");
        ApplyIgnoreChange(new[] { IgnoredModKey(mn) }, false);
    }

    private void FixSelfButton_Click(object? sender, EventArgs e) => _ = FixConflict(true);
    private void FixOpponentButton_Click(object? sender, EventArgs e) => _ = FixConflict(false);

    private async Task FixConflict(bool self)
    {
        if (_modTree.SelectedNode == null || _currentResult == null) return;
        if (RepairEngine.IsGameRunning())
        {
            MessageBox.Show(this, L.T(_currentLang, "GameRunningBlock"), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var tags = ParseNodeTag(_modTree.SelectedNode);
        // An opponent row carries the same fields with the two mods the other way round, so
        // "this one" and "the one it clashes with" both resolve without a second code path.
        if ((tags[0] != TagConflict && tags[0] != TagOpponent) || tags.Length < 7) return;
        if (!int.TryParse(tags[3], out var id)) return;
        if (!Enum.TryParse<DbIdType>(tags[2], out var typ)) return;
        if (!IdTypes.IsRepairable(typ))
        {
            MessageBox.Show(this, L.T(_currentLang, "DetectOnlyType"), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (_conflictById == null || !_conflictById.TryGetValue((typ, id), out var conflict)) return;

        var tgtMod = self ? tags[1] : tags[4];
        if (string.Equals(tgtMod, ScanEngine.BaseGameName, StringComparison.Ordinal)) return;

        // An ignored clash is not repaired by anything until it is brought back.
        if (IsIgnored(tgtMod, typ, id))
        {
            MessageBox.Show(this, L.T(_currentLang, "IgnoredCannotRepair"), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // The base game's own entry, edited, only works on the base game's ID: moved, it no longer
        // changes anything there. Allowed when asked for by name -- a new Module may be what the
        // user wants -- but not without saying so. It used to be refused outright for Module,
        // Customize and costumes, and gone ahead with without a word for items and sprite sets.
        if (EditsBaseGame(tgtMod, typ, id)
            && MessageBox.Show(this, string.Format(L.T(_currentLang, "EditsBaseGameConfirm"), tgtMod, IdTypes.Label(typ), id),
                   Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            return;

        // Protection says "settle this by moving the other side", so moving this one is going
        // against a decision the user already made. Allowed -- it was asked for by name -- but
        // not silently.
        var agreed = ProtectedChangedBy(new[] { (tgtMod, typ, id) });
        if (agreed.Count > 0 && !AskToChangeProtected(agreed)) return;
        var tgt = conflict.Parties.FirstOrDefault(p => string.Equals(p.ModName, tgtMod, StringComparison.OrdinalIgnoreCase));
        if (tgt == null) return;

        try
        {
            var record = await TimedAsync("Repair", () => Task.Run(
                () => _repairEngine.Repair(_modsPathTextBox.Text, conflict, tgt, _currentResult.Inventory,
                                           _currentResult.AllObjectSetNames, agreed)));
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
        AppendLog($"[UNIGNORE] {t[2]}#{t[3]}");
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

        // Past the empty case above, so nothing sounds when no file was rewritten.
        Chime.RepairFinished();

        const int maxLines = 20;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(string.Format(L.T(_currentLang, "RepairSummaryHeader"), records.Count));
        sb.AppendLine();

        foreach (var r in records.Take(maxLines))
        {
            sb.AppendLine($"{r.ModName}");
            sb.AppendLine($"    {IdTypes.Label(r.Type)} #{r.OldId} → #{r.NewId}");
            var line = $"    {r.RelativePath}";
            if (r.AlsoRewritten.Count > 0)
                line += $"  (+{r.AlsoRewritten.Count} model file(s))";
            sb.AppendLine(line);

            // Ticking one number of a run moves the run, so the numbers that went with it are
            // named here: without this the window said one conflict was repaired while eight
            // numbers had moved. The mod's name is already the first line of this block.
            if (r is { RunFirst: { } runFirst, RunLast: { } runLast,
                       RunNewFirst: { } runNewFirst, RunNewLast: { } runNewLast })
                sb.AppendLine(string.Format(L.T(_currentLang, "RepairSummaryRun"),
                                            IdTypes.Label(r.Type), runFirst, runLast, runNewFirst, runNewLast));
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
        // The scan total belongs somewhere that stays put: the progress label is overwritten
        // by the next status message, so it was gone the moment anything else happened.
        var total = _currentResult?.Conflicts.Count ?? 0;
        _batchLabel.Text = $"{L.T(_currentLang, "BatchLabel")}  [{string.Format(L.T(_currentLang, "ConflictTotal"), total)}]";

        _batchFixButton.Text = $"{L.T(_currentLang, "BatchFix")} ({_checkedCount})";
        _batchIgnoreButton.Text = $"{L.T(_currentLang, "BatchIgnore")} ({_checkedCount})";
        _batchRestoreButton.Text = L.T(_currentLang, "BatchRestore");

        // The count is of everything ticked, and a filter or a search can be hiding most of it.
        // Say how much, so the number on the button is never a surprise.
        var hidden = _ticks.Keys.Count(k => !IsRowVisible(k.ModName, k.Type, k.Id));
        _hiddenTicksLabel.Text = hidden > 0
            ? string.Format(L.T(_currentLang, "TicksOutOfView"), hidden) : "";
        _hiddenTicksLabel.Visible = hidden > 0;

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

        foreach (var (modName, type, id) in _ticks.Keys)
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
        // Count the ticked rows that are not base game conflicts
        int count = 0;
        foreach (var (modName, _, _) in _ticks.Keys)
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
        foreach (var (modName, type, id) in _ticks.Keys)
        {
            if (!string.Equals(modName, ScanEngine.BaseGameName, StringComparison.Ordinal))
                list.Add((modName, type, id));
        }

        // The ticked rows are a set, so its own order follows hash buckets: a batch would work
        // through the mods in an order that changes between runs and matches nothing on
        // screen. Sorted by mod, a run that stops partway stops somewhere the reader can
        // point at, and a second run covers the same ground in the same order.
        list.Sort((a, b) =>
        {
            int cmp = string.Compare(a.Item1, b.Item1, StringComparison.OrdinalIgnoreCase);
            if (cmp != 0) return cmp;
            cmp = a.Item2.CompareTo(b.Item2);
            return cmp != 0 ? cmp : a.Item3.CompareTo(b.Item3);
        });
        return list;
    }

    /// <summary>
    /// Say which conflicts were passed over and why. Skipped is not failed: the rest of the
    /// batch went through, and these are the ones to decide about by hand.
    /// </summary>
    private void ReportSkipped(List<string> failures)
    {
        if (failures.Count == 0) return;

        const int shown = 8;
        var detail = string.Join("\r\n", failures.Take(shown));
        if (failures.Count > shown)
            detail += "\r\n" + string.Format(L.T(_currentLang, "AndNMore"), failures.Count - shown);

        MessageBox.Show(this, string.Format(L.T(_currentLang, "BatchRepairSkipped"), failures.Count, detail),
            L.T(_currentLang, "BatchRepair"), MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>
    /// Every mod a repair of this row changes: the row's own, and the mods holding its entry word
    /// for word, which move with it (RepairRequest.Copies). RepairAll refuses a protected one
    /// among them that the user did not agree to, so every question about protection asks about
    /// all of them.
    /// </summary>
    private IEnumerable<string> ModsChangedBy(string modName, DbIdType type, int id) =>
        (PartyOf(modName, type, id)?.Copies?.Select(c => c.ModName) ?? Enumerable.Empty<string>())
            .Prepend(modName);

    /// <summary>The protected mods that repairing these rows changes.</summary>
    private HashSet<string> ProtectedChangedBy(IEnumerable<(string modName, DbIdType type, int id)> rows) =>
        rows.SelectMany(r => ModsChangedBy(r.modName, r.type, r.id))
            .Where(IsProtected)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Protection says "settle this by moving the other side", so changing a protected mod goes
    /// against a decision the user already made. Allowed when they say yes here; what they said
    /// yes to is what RepairAll is handed, and it refuses any other protected mod.
    /// </summary>
    private bool AskToChangeProtected(IReadOnlyCollection<string> mods) =>
        MessageBox.Show(this,
            string.Format(L.T(_currentLang, "ProtectedRepairConfirm"), string.Join("、", mods)),
            L.T(_currentLang, "ProtectMod"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning)
        == DialogResult.Yes;

    /// <summary>
    /// The one confirmation 批量修复 and 此Mod全部修复 both go through, and what it lets through is
    /// all they repair. It says what the batch is about to do that the screen is not showing: rows
    /// a filter hides are repaired with the rest, a protected mod has its IDs changed like any
    /// other, and the base game's own entries, edited, stop working. Ignored clashes are left out
    /// and counted -- the user said an ignored clash is not repaired by anything. With none of
    /// these the batch starts without asking, as it always did.
    /// </summary>
    /// <returns>The clashes to repair, or null when the user said no or nothing is left.</returns>
    private List<(string modName, DbIdType type, int id)>? ConfirmRepair(
        List<(string modName, DbIdType type, int id)> conflicts, string title)
    {
        var ignored = conflicts.Count(c => IsIgnored(c.modName, c.type, c.id));
        var toRepair = conflicts.Where(c => !IsIgnored(c.modName, c.type, c.id)).ToList();
        var hidden = toRepair.Count(c => !IsRowVisible(c.modName, c.type, c.id));
        var guarded = toRepair.Where(c => ModsChangedBy(c.modName, c.type, c.id).Any(IsProtected)).ToList();
        var edits = toRepair.Count(c => EditsBaseGame(c.modName, c.type, c.id));
        if (ignored == 0 && hidden == 0 && guarded.Count == 0 && edits == 0) return toRepair;

        var lines = new List<string> { string.Format(L.T(_currentLang, "BatchConfirmTotal"), toRepair.Count) };
        if (hidden > 0)
            lines.Add(string.Format(L.T(_currentLang, "BatchConfirmHidden"), hidden));
        if (guarded.Count > 0)
        {
            const int shown = 5;
            var names = ProtectedChangedBy(guarded)
                               .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
                               .ToList();
            var list = string.Concat(names.Take(shown).Select(m => $"「{m}」"));
            if (names.Count > shown)
                list += " " + string.Format(L.T(_currentLang, "AndNMoreMods"), names.Count - shown);
            lines.Add(string.Format(L.T(_currentLang, "BatchConfirmProtected"), guarded.Count, list));
        }
        if (edits > 0)
            lines.Add(string.Format(L.T(_currentLang, "BatchConfirmEdits"), edits));
        if (ignored > 0)
            lines.Add(string.Format(L.T(_currentLang, "BatchConfirmIgnored"), ignored));

        AppendLog("[BATCH] " + string.Join(" ", lines));
        if (toRepair.Count == 0)
        {
            MessageBox.Show(this, string.Join(Environment.NewLine, lines), title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return null;
        }
        lines.Add(L.T(_currentLang, "BatchConfirmAsk"));
        return MessageBox.Show(this, string.Join(Environment.NewLine, lines), title,
                               MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes
            ? toRepair
            : null;
    }

    private async void BatchFixButton_Click(object? sender, EventArgs e)
    {
        var conflicts = GetCheckedConflicts();
        var detectOnly = conflicts.Count(c => !IdTypes.IsRepairable(c.type));
        if (detectOnly > 0)
        {
            AppendLog($"[BATCH] {detectOnly} ticked conflict(s) are detection only (SpriteImage) and are left as they are");
            conflicts = conflicts.Where(c => IdTypes.IsRepairable(c.type)).ToList();
        }
        if (conflicts.Count == 0) return;
        if (RepairEngine.IsGameRunning())
        {
            MessageBox.Show(this, L.T(_currentLang, "GameRunningBlock"), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (ConfirmRepair(conflicts, L.T(_currentLang, "BatchFix")) is not { } confirmed) return;
        conflicts = confirmed;
        // ConfirmRepair named every protected mod among these and the user said yes to it.
        var agreed = ProtectedChangedBy(confirmed);

        // Declared outside the try so a mid-batch failure can still report what landed
        var records = new List<RepairRecord>();
        var failures = new List<string>();
        int stoppedAt = -1;
        int stoppedByUser = -1;

        SetBusy(true, string.Format(L.T(_currentLang, "BatchRepairing"), conflicts.Count));
        _stopCancel = new CancellationTokenSource();
        var token = _stopCancel.Token;
        _stopButton.Text = L.T(_currentLang, "StopWork");
        _stopButton.Enabled = true;
        _stopButton.Visible = true;
        try
        {
            var root = _modsPathTextBox.Text;
            var inventory = _currentResult!.Inventory;
            // The batch path refused every ObjectSetName conflict without this: renaming a contested
            // set needs the names already in use, and Repair throws rather than guess.
            var knownSetNames = _currentResult.AllObjectSetNames;
            var byId = _conflictById
                ?? _currentResult.Conflicts.ToDictionary(c => (c.Type, c.Id));

            // The checked rows, turned into the list the engine repairs. Looked up rather than
            // scanned: one pass per checked row over the whole conflict list made a large batch
            // quadratic. Building the list is all this path does of its own -- what a conflict
            // needs doing to it is decided once, inside RepairAll.
            var requests = new List<RepairEngine.RepairRequest>();
            foreach (var (modName, type, id) in conflicts)
            {
                byId.TryGetValue((type, id), out var conflict);
                var tgt = conflict?.Parties.FirstOrDefault(p => string.Equals(p.ModName, modName, StringComparison.OrdinalIgnoreCase));
                if (conflict == null || tgt == null) continue;
                requests.Add(RepairEngine.RepairRequest.From(conflict, tgt));
            }

            // The whole batch runs as one background task rather than one per item
            await TimedAsync("BatchRepair", () => Task.Run(() =>
            {
                var run = _repairEngine.RepairAll(
                    root, requests, inventory, knownSetNames, agreed,
                    onFailure: (request, ex) =>
                        // A refusal is about this one conflict -- an archive we cannot read, a
                        // sprite the UI animations need -- and says nothing about the rest. A batch
                        // runs for minutes, so throwing all of it away over one is the wrong trade.
                        AppendLog($"[SKIP] {request.Type}#{request.Id} in {request.ModName}: {ex.Message}"),
                    onRepaired: record =>
                        AppendLog($"[REPAIR] {record.Type}#{record.OldId} in {record.ModName}"),
                    progress: UpdateProgress,
                    token: token);

                records.AddRange(run.Records);
                failures.AddRange(run.Failures);

                if (run.StoppedByUserAt >= 0)
                {
                    stoppedByUser = run.StoppedByUserAt;
                    AppendLog($"[STOP] Batch stopped by the user; {run.Records.Count} repaired, " +
                              $"{requests.Count - run.StoppedByUserAt} left");
                }
                if (run.StoppedByGameAt >= 0)
                {
                    stoppedAt = run.StoppedByGameAt;
                    AppendLog($"[STOP] Mega Mix+ started during the batch; stopped with " +
                              $"{requests.Count - run.StoppedByGameAt} conflict(s) left");
                }
            }));

            if (stoppedAt >= 0)
                MessageBox.Show(this,
                    string.Format(L.T(_currentLang, "BatchStoppedGameRunning"), records.Count, conflicts.Count - stoppedAt),
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            if (stoppedByUser >= 0)
                MessageBox.Show(this,
                    string.Format(L.T(_currentLang, "BatchStoppedByUser"), records.Count, conflicts.Count - stoppedByUser),
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            ShowRepairSummary(records);
            ReportSkipped(failures);
            await RunScanAsync();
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
                await RunScanAsync();
            }
        }
        finally
        {
            _stopButton.Visible = false;
            _stopCancel?.Dispose();
            _stopCancel = null;
            SetBusy(false);
        }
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
            AppendLog($"[UNIGNORE] {type}#{id} in {modName}");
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

    private void HideVanillaCopiesCheck_Changed(object? sender, EventArgs e)
    {
        // Unlike the ignore filter this one is decided while usages are collected, so the
        // whole inventory has to be rebuilt for it to take effect.
        if (_currentResult != null && !_isRefreshing)
            ScanButton_Click(null, EventArgs.Empty);
    }

    /// <summary>
    /// Every (mod, type, id) a command may currently tick: the gate's answer for a command, so
    /// a protected mod is not among them. Built from the scan result rather
    /// than by walking the tree: child nodes are created lazily, so a collapsed branch has
    /// none, and a tree walk would silently miss everything that is not expanded.
    /// </summary>
    private List<(string ModName, DbIdType Type, int Id)> SelectableConflicts()
    {
        var selectable = new List<(string, DbIdType, int)>();
        if (_currentResult == null) return selectable;

        foreach (var conflict in _currentResult.Conflicts)
        {
            foreach (var party in conflict.Parties)
            {
                if (_ticks.GateFor((party.ModName, conflict.Type, conflict.Id), TickSource.ByCommand) != TickGate.Free)
                    continue;

                selectable.Add((party.ModName, conflict.Type, conflict.Id));
            }
        }
        return selectable;
    }

    /// <summary>Repopulate after a bulk change; see SelectableConflicts for why not a walk.</summary>
    private void AfterBulkSelectionChange()
    {
        Timed("PopulateConflictTree", PopulateConflictTree);
        RecountChecked();
    }

    private void SelectAllButton_Click(object? sender, EventArgs e)
    {
        foreach (var key in SelectableConflicts()) _ticks.Add(key, TickSource.ByCommand);
        AfterBulkSelectionChange();
    }

    private void ClearSelectionButton_Click(object? sender, EventArgs e)
    {
        _ticks.Clear();
        _gateCache.Clear();
        AfterBulkSelectionChange();
    }

    /// <summary>Drop the ticks on the rows the filters leave showing, and no others.</summary>
    private void ClearVisibleButton_Click(object? sender, EventArgs e)
    {
        // Every tick on a row that is showing, a protected mod's included: that one was put
        // there by hand, which SelectableConflicts leaves out because a command may not tick it.
        _ticks.RemoveWhere(key => IsRowVisible(key.ModName, key.Type, key.Id));
        AfterBulkSelectionChange();
    }

    private void InvertSelectionButton_Click(object? sender, EventArgs e)
    {
        // A protected mod's row ticked by hand is showing and ticked, so inverting unticks it;
        // nothing ticks it back, because a command may not. Taken before the loop below, which
        // only ever meets the rows a command may tick.
        var byHand = _ticks.Keys.Where(key => IsProtected(key.ModName)
                                              && IsRowVisible(key.ModName, key.Type, key.Id)).ToList();

        // Add returns false when the key was already there, which is exactly the set to drop.
        foreach (var key in SelectableConflicts())
        {
            if (!_ticks.Add(key, TickSource.ByCommand)) _ticks.Remove(key);
        }
        foreach (var key in byHand) _ticks.Remove(key);
        AfterBulkSelectionChange();
    }

    /// <summary>
    /// Decide per conflict which mods should give up the ID. The base game never moves, so
    /// when it is a party every mod has to. Otherwise the oldest mod keeps the ID and the
    /// newer ones are ticked: the older one has had longer for other mods to depend on it.
    /// A conflict with fewer than two loaded parties is skipped -- the game never loads a
    /// disabled mod, so nothing there is actually clashing.
    /// </summary>
    private void SmartSelectButton_Click(object? sender, EventArgs e)
    {
        if (_currentResult == null) return;

        int picked = 0, skippedInactive = 0, vsBaseGame = 0, protectedStandoff = 0, vanillaEdits = 0, sharedKept = 0, dragKept = 0, relationSkipped = 0, awaitingReview = 0, filterDecided = 0, movingKept = 0;

        _ticks.Clear();
        _gateCache.Clear();

        var movingAnyway = MovingAnyway();
        var spriteOwners = new Lazy<Dictionary<string, List<string>>>(ReadSpriteOwners);

        foreach (var conflict in _currentResult.Conflicts)
        {
            var decision = DecideConflict(conflict, movingAnyway, spriteOwners);
            switch (decision.Outcome)
            {
                case SmartOutcome.NotRepairable:
                case SmartOutcome.NothingVisible: continue;
                case SmartOutcome.FewerThanTwoLoaded: skippedInactive++; continue;
                case SmartOutcome.AwaitingReview: awaitingReview++; continue;
                case SmartOutcome.SettledSame: relationSkipped++; continue;
                case SmartOutcome.EditsOfOneVanillaModule: vanillaEdits++; continue;
                case SmartOutcome.ProtectedStandoff: protectedStandoff++; continue;
            }

            if (decision.VsBaseGame) vsBaseGame++;
            protectedStandoff += decision.ProtectedSkipped;
            vanillaEdits += decision.VanillaEdits;
            if (decision.FilterDecided) filterDecided++;
            if (decision.SharedKept) sharedKept++;
            if (decision.DragKept) dragKept++;
            if (decision.MovingKept) movingKept++;

            foreach (var mod in decision.ToTick)
                if (_ticks.Add((mod, conflict.Type, conflict.Id), TickSource.ByCommand)) picked++;
        }

        AfterBulkSelectionChange();
        AppendLog($"[SELECT] SmartSelect: picked {picked}, {vsBaseGame} clashes with the base game, "
                  + $"skipped {skippedInactive} with fewer than two loaded parties");
        if (protectedStandoff > 0)
            AppendLog(string.Format(L.T(_currentLang, "SmartSelectProtectedSkipped"), protectedStandoff));
        if (vanillaEdits > 0)
            AppendLog($"[SELECT] 跳过 {vanillaEdits} 个冲突：这些 mod 修改的是游戏原有的条目，更换 ID 会使修改失效");
        if (sharedKept > 0)
            AppendLog($"[SELECT] {sharedKept} 条冲突中只有一方的内容被多个 mod 完全相同地共用，保留这一方，修改另一方");
        if (movingKept > 0)
            AppendLog($"[SELECT] {movingKept} 条冲突中有一方本来就要因为别的冲突更换 ID，改为更换这一方");
        if (dragKept > 0)
            AppendLog($"[SELECT] {dragKept} 条冲突中只有一方的 SPR_SEL_MD 或 SPR_CMNITM_THMB 条目被其他 mod 完整复制，更换它的 ID 会使那一份遗留在旧名字上，保留这一方");
        // Without this line the same button gives two different answers and says nothing about
        // why. It is the filter, not the mods: a party the filter hides cannot be moved, so it
        // keeps the ID and the visible side yields, even where the release dates would have
        // decided the other way round.
        if (filterDecided > 0)
            AppendLog(string.Format(L.T(_currentLang, "SmartSelectFilterDecided"), filterDecided));
        if (relationSkipped > 0)
            AppendLog($"[SELECT] {relationSkipped} 条冲突的两方已确认为同一个 mod，更换 ID 无法解决，跳过");
        if (awaitingReview > 0)
            AppendLog($"[SELECT] {awaitingReview} 条冲突的两方可能是同一个 mod，在核实窗口定夺之前不做处理");
        _progressLabel.Text = string.Format(L.T(_currentLang, "SmartSelectDone"), picked, vsBaseGame, skippedInactive);
    }

    /// <summary>
    /// Which numbers are going to move whatever else is decided. A clash with the base game
    /// settles itself: the base game never moves, so the mod's side does -- and it takes its
    /// whole run of consecutive numbers with it, so every number of that run is going too.
    ///
    /// Worked out over the whole scan rather than from what has been ticked so far, because that
    /// made the answer depend on the order the conflicts happen to be in -- Mod A's
    /// ID came up before Mod B's, so neither side looked like it was
    /// moving and the release dates decided instead.
    ///
    /// Kept per number rather than per mod. Asking only whether the mod clashes with the base
    /// game somewhere made both sides of Mod B against Mod A
    /// qualify -- Mod A clashes with the base game over sprite sets -- and the rule, which
    /// wants exactly one side, then never applied.
    /// </summary>
    private HashSet<(string Mod, DbIdType Type, int Id)> MovingAnyway()
    {
        var movingAnyway = new HashSet<(string Mod, DbIdType Type, int Id)>();
        if (_currentResult == null) return movingAnyway;

        foreach (var conflict in _currentResult.Conflicts)
        {
            if (!IdTypes.IsRepairable(conflict.Type)) continue;
            if (!conflict.Parties.Any(p => string.Equals(p.ModName, ScanEngine.BaseGameName, StringComparison.Ordinal)))
                continue;
            foreach (var party in conflict.Parties)
            {
                if (string.Equals(party.ModName, ScanEngine.BaseGameName, StringComparison.Ordinal)) continue;
                if (_disabledMods.Contains(party.ModName)) continue;
                var first = party.RunFirst ?? conflict.Id;
                var last = party.RunLast ?? conflict.Id;
                for (var n = first; n <= last; n++)
                    movingAnyway.Add((party.ModName, conflict.Type, n));
            }
        }
        return movingAnyway;
    }

    /// <summary>How DecideConflict left one clash.</summary>
    private enum SmartOutcome
    {
        /// <summary>Looked at; ToTick holds the mods that give up the number, possibly none.</summary>
        Decided,
        /// <summary>Detection only: nothing can act on it, so ticking it would only mislead.</summary>
        NotRepairable,
        /// <summary>Every mod in it is hidden by the filters.</summary>
        NothingVisible,
        /// <summary>Fewer than two sides the game loads, so nothing is actually clashing.</summary>
        FewerThanTwoLoaded,
        AwaitingReview,
        SettledSame,
        /// <summary>Two mods editing the same vanilla module; renumbering either detaches its edit.</summary>
        EditsOfOneVanillaModule,
        /// <summary>More than one protected mod: they cannot all keep the number.</summary>
        ProtectedStandoff
    }

    /// <summary>
    /// Who gives up the number in one clash, and what was passed over on the way. Smart select
    /// adds these up over every clash; the box on a clash under the by-ID arrangement reads one.
    /// </summary>
    private sealed class SmartDecision
    {
        public SmartOutcome Outcome = SmartOutcome.Decided;
        public bool VsBaseGame;
        public readonly List<string> ToTick = new();
        public int ProtectedSkipped, VanillaEdits;
        public bool SharedKept, DragKept, MovingKept, FilterDecided;

        /// <summary>Why nothing is ticked, for the one-clash case where there is no total to report.</summary>
        public string WhyNothing() => Outcome switch
        {
            SmartOutcome.NotRepairable => "这一类冲突只检测，不能修复。",
            SmartOutcome.FewerThanTwoLoaded => "启用且未被忽略的一方不足两个，没有 mod 需要更换 ID。",
            SmartOutcome.AwaitingReview => "两方可能是同一个 mod，在核实窗口定夺之前不做处理。",
            SmartOutcome.SettledSame => "两方已确认为同一个 mod，更换 ID 无法解决。",
            SmartOutcome.EditsOfOneVanillaModule => "这些 mod 修改的是游戏原有的条目，更换 ID 会使修改失效。",
            SmartOutcome.ProtectedStandoff => "其中不止一个 mod 受保护，工具不决定由谁更换 ID。",
            _ => ProtectedSkipped > 0 ? "对方是游戏本体，而这一方受保护。"
               : VanillaEdits > 0 ? "这些 mod 修改的是游戏原有的条目，更换 ID 会使修改失效。"
               : "其余各方受保护或被当前筛选隐藏。"
        };
    }

    /// <summary>
    /// Decide for one clash which mods should give up the number; see SmartSelectButton_Click
    /// for the rule as a whole. Nothing is ticked here: the caller ticks ToTick, and every one of
    /// those ticks still goes through the gate.
    /// </summary>
    private SmartDecision DecideConflict(ConflictItem conflict,
                                         HashSet<(string Mod, DbIdType Type, int Id)> movingAnyway,
                                         Lazy<Dictionary<string, List<string>>> spriteOwners)
    {
        var decision = new SmartDecision();

        // Nothing can act on a detection-only conflict, so ticking it would only mislead.
        if (_currentResult == null || !IdTypes.IsRepairable(conflict.Type))
        {
            decision.Outcome = SmartOutcome.NotRepairable;
            return decision;
        }

        var ignoredSet = _currentResult.Inventory.IgnoredConflicts;
        var meta = _currentResult.Inventory.ModMeta;
        var showIgnored = _showIgnoredCheck.Checked;

        var hasBaseGame = false;
        var anyVisible = false;
        var parties = new List<string>();

        foreach (var party in conflict.Parties)
        {
            if (string.Equals(party.ModName, ScanEngine.BaseGameName, StringComparison.Ordinal))
            {
                hasBaseGame = true;
                continue;
            }

            if (IsRowVisible(party.ModName, conflict.Type, conflict.Id)) anyVisible = true;

            var ignored = ignoredSet.Contains(IgnoredModKey(party.ModName))
                || ignoredSet.Contains(IgnoredConflictKey(party.ModName, conflict.Type.ToString(), conflict.Id));
            if (ignored && !showIgnored) continue;
            if (_disabledMods.Contains(party.ModName)) continue;

            parties.Add(party.ModName);
        }

        // The filters decide what gets ticked, never who keeps the ID. Judging among the
        // visible parties alone would let a filtered-out opponent drop out of the
        // comparison, turning a real clash into "only one loaded" or picking the wrong keeper.
        if (!anyVisible)
        {
            decision.Outcome = SmartOutcome.NothingVisible;
            return decision;
        }

        if (parties.Count + (hasBaseGame ? 1 : 0) < 2)
        {
            decision.Outcome = SmartOutcome.FewerThanTwoLoaded;
            return decision;
        }

        // Two mods that may be one mod twice over are not a clash to repair. Moving
        // Mod A - Variant off the numbers Mod A holds does not
        // give them one working outfit each -- it splits one outfit in half. Whether that is
        // what they are is the review window's question, and an unanswered one is reported
        // separately from an answered one: the first is work left to do, the second is done.
        switch (GateOf(conflict.Type, conflict.Id))
        {
            case ModRelationGate.AwaitingReview: decision.Outcome = SmartOutcome.AwaitingReview; return decision;
            case ModRelationGate.SettledSame: decision.Outcome = SmartOutcome.SettledSame; return decision;
        }

        if (hasBaseGame)
        {
            decision.VsBaseGame = true;
            foreach (var mod in parties)
            {
                // A mod the user marked as protected does not give up its number, and neither
                // does the base game, so this clash is reported rather than decided -- the
                // same answer the gate gives every other command.
                switch (_ticks.GateFor((mod, conflict.Type, conflict.Id), TickSource.ByCommand))
                {
                    case TickGate.Free: break;
                    case TickGate.Protected: decision.ProtectedSkipped++; continue;
                    default: continue;
                }
                // The base game's own entry, edited: renumbering it would undo the edit.
                if (conflict.Parties.FirstOrDefault(p =>
                        string.Equals(p.ModName, mod, StringComparison.OrdinalIgnoreCase)) is { } side
                    && conflict.EditsBaseGame(side))
                {
                    decision.VanillaEdits++;
                    continue;
                }
                decision.ToTick.Add(mod);
            }
            return decision;
        }

        // Two mods editing the same vanilla module: renumbering either would detach its edit
        // from the vanilla module, so neither is ticked.
        if (IdTypes.IsModuleTable(conflict.Type) && conflict.Parties.Any(conflict.EditsBaseGame))
        {
            decision.Outcome = SmartOutcome.EditsOfOneVanillaModule;
            return decision;
        }

        // A protected mod keeps its ID and everyone else moves. Two of them in one clash
        // cannot both be honoured: that is reported rather than decided. One against the base
        // game is settled in the hasBaseGame branch above, which this line is only reached
        // past, so hasBaseGame is false here.
        var protectedHere = parties.Where(IsProtected).ToList();
        if (protectedHere.Count > 1)
        {
            decision.Outcome = SmartOutcome.ProtectedStandoff;
            return decision;
        }

        // A party the filters hide cannot be touched, so it keeps the ID and every visible
        // party yields -- even one older than the mod it yields to. Filtering to a category
        // means "work on these", and waiting for the hidden side to move would leave the
        // clash standing. Without a filter this cannot happen: every loaded party is visible.
        var allVisible = parties.All(m => IsRowVisible(m, conflict.Type, conflict.Id));
        decision.FilterDecided = !allVisible;

        // A missing date is not evidence of being old, so a dated mod always outranks an
        // undated one as the keeper.
        string? keeper = protectedHere.Count == 1 ? protectedHere[0] : null;

        // An entry several mods hold word for word moves as a set (ConflictParty.Copies), so
        // moving it rewrites every one of those mods. When only one side is shared like that, it
        // keeps the number and the others move: fewer files change, and no copy is involved.
        // When more than one side is shared, or none is, the release date decides as before.
        if (keeper == null && allVisible)
        {
            var shared = parties.Where(m => conflict.Parties.Any(p =>
                string.Equals(p.ModName, m, StringComparison.OrdinalIgnoreCase) && p.Copies.Count > 0)).ToList();
            if (shared.Count == 1) { keeper = shared[0]; decision.SharedKept = true; }
        }

        // The copies above are copies of the clashing record itself. A module number also
        // drags its preview pictures: moving it renames SPR_SEL_MD<id>CMN and
        // SPR_CMNITM_THMB<id>, and another mod holding that entry word for word is left
        // behind on the old name -- which is how moving a module pack off
        // its ID put it at odds with a song pack sharing that entry. The side whose
        // pictures nobody else carries is the cheaper one to move, so the other side keeps
        // the number.
        if (keeper == null && allVisible && IdTypes.IsModuleTable(conflict.Type))
        {
            var dragging = parties.Where(m => RenameWouldStrandACopy(m, conflict.Id, spriteOwners)).ToList();
            if (dragging.Count == 1 && dragging.Count < parties.Count)
            {
                keeper = dragging[0];
                decision.DragKept = true;
            }
        }

        // One side already giving up a number in this pass is being rewritten anyway, and its
        // own numbers move as a run, so this clash may well be gone before it is reached.
        // Moving that side again costs nothing; moving the other is a second mod rewritten for
        // nothing. Only with two sides, where which one that leaves is not a guess.
        if (keeper == null && allVisible && parties.Count == 2)
        {
            var moving = parties.Where(m => movingAnyway.Contains((m, conflict.Type, conflict.Id))).ToList();
            if (moving.Count == 1)
            {
                keeper = parties.First(m => !string.Equals(m, moving[0], StringComparison.OrdinalIgnoreCase));
                decision.MovingKept = true;
            }
        }

        if (keeper == null && allVisible)
        {
            keeper = parties[0];
            var keeperDate = ReleaseDateOf(meta, keeper);
            foreach (var mod in parties)
            {
                var d = ReleaseDateOf(meta, mod);
                if (d == null) continue;
                if (keeperDate == null || d < keeperDate) { keeper = mod; keeperDate = d; }
            }
        }

        foreach (var mod in parties)
        {
            if (keeper != null && string.Equals(mod, keeper, StringComparison.OrdinalIgnoreCase)) continue;
            if (_ticks.GateFor((mod, conflict.Type, conflict.Id), TickSource.ByCommand) != TickGate.Free) continue;
            decision.ToTick.Add(mod);
        }
        return decision;
    }

    /// <summary>
    /// List the .bak files a repair left behind and let the user put any of them back. Each
    /// .bak is the state before the first repair touched that file, so restoring one undoes
    /// every repair ever applied to it, not just the last.
    /// </summary>
    /// <summary>
    /// Preset for the restore window's search box, so it can be opened already narrowed to one
    /// pair of mods. Cleared as soon as it is used.
    /// </summary>
    private string? _restorePreset;

    /// <summary>
    /// The mods a restore just put back, to be checked once the rescan that follows has finished.
    /// Putting a mod's files back one by one can leave it worse than before -- the item table
    /// pointing at an object set the restore already moved back -- and nothing said so.
    /// </summary>
    private List<string> _checkAfterScan = new();

    private async void RestoreBackupsButton_Click(object? sender, EventArgs e)
    {
        // Taken at once, so a return below cannot leave it behind for the next opening.
        var preset = _restorePreset;
        _restorePreset = null;
        var root = _modsPathTextBox.Text;
        if (RefuseWhileWorking()) return;
        if (RepairEngine.IsGameRunning())
        {
            MessageBox.Show(this, L.T(_currentLang, "GameRunningBlock"), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        List<RepairEngine.BackupInfo> backups;
        try
        {
            backups = RepairEngine.FindBackups(root);
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] FindBackups: {ex.Message}");
            MessageBox.Show(this, ex.Message, L.T(_currentLang, "RestoreBackups"));
            return;
        }

        if (backups.Count == 0)
        {
            MessageBox.Show(this, L.T(_currentLang, "NoBackupsFound"), L.T(_currentLang, "RestoreBackups"));
            return;
        }

        using var dialog = new Form
        {
            Text = L.T(_currentLang, "RestoreBackups"),
            StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false,
            MaximizeBox = true,
            ShowInTaskbar = false,
            ClientSize = new Size(1100, 640),
            Font = Font
        };

        // Grouped by mod and searchable: after a batch there are hundreds of these, and a flat
        // list of paths is no way to find the one mod you meant to put back.
        var list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            CheckBoxes = true,
            FullRowSelect = true,
            ShowGroups = true,
            HideSelection = false
        };
        list.Columns.Add(L.T(_currentLang, "ColModName"), 200);
        list.Columns.Add(L.T(_currentLang, "ColFile"), 330);
        list.Columns.Add(L.T(_currentLang, "ColState"), 90);
        list.Columns.Add(L.T(_currentLang, "ColBackedUp"), 130);
        list.Columns.Add(L.T(_currentLang, "ColSize"), 90, HorizontalAlignment.Right);

        var groups = new Dictionary<string, ListViewGroup>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<ListViewItem>(backups.Count);

        // A mod is restored whole or not at all, and one whose file was replaced after the repair
        // -- a mod update -- is not restored: that would put the previous release back.
        static bool IsStale(RepairEngine.BackupInfo b) => b.State is RepairFileState.Replaced or RepairFileState.Missing;
        var blockedMods = backups.Where(IsStale).Select(b => b.ModName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var b in backups)
        {
            if (!groups.TryGetValue(b.ModName, out var group))
            {
                var mine = backups.Where(x => string.Equals(x.ModName, b.ModName, StringComparison.OrdinalIgnoreCase)).ToList();
                // Counted off the restore's own answer, not worked out again here. PuttingBack
                // holds one backup per file, so it is files the heading reports -- counting the
                // rows said 18 where 11 files were going back.
                var plan = RepairEngine.PlanRestore(backups, new[] { b.ModName });
                // Folded, a group should still say whether there is anything in it to put back.
                var states = blockedMods.Contains(b.ModName)
                    ? L.T(_currentLang, "RestoreGroupBlocked")
                    : string.Format(L.T(_currentLang, "RestoreGroupStates"),
                        // A file the repair added counts as something the restore can undo; what
                        // it does with it is delete it rather than write a backup back.
                        plan.PuttingBack.Count(x => x.State is RepairFileState.Repaired or RepairFileState.Created),
                        plan.PuttingBack.Count(x => x.State == RepairFileState.Restored));
                group = new ListViewGroup(string.Format(L.T(_currentLang, "RestoreGroupHeader"),
                    b.ModName, mine.Sum(x => x.Changes), plan.PuttingBack.Count) + "  " + states);
                groups[b.ModName] = group;
                list.Groups.Add(group);
            }

            var blocked = blockedMods.Contains(b.ModName);
            var item = new ListViewItem(new[]
            {
                b.ModName,
                PathInsideMod(b.RelativePath, b.ModName)
                    + (b.Archived ? "  " + L.T(_currentLang, "BackupArchived") : ""),
                L.T(_currentLang, IsStale(b) ? "BackupState_" + b.State : blocked ? "BackupState_Blocked" : "BackupState_" + b.State),
                // No backup, no backup time and no backup size: a zero there reads as a fact.
                b.BackupPath.Length == 0 ? "—" : b.BackedUpUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                b.BackupPath.Length == 0 ? "—" : $"{b.BackupSize / 1024.0:N0} KB"
            })
            {
                Group = group,
                // Nothing is ticked until the user ticks it. Ticked by default, a search that left one
                // mod on screen still restored every hidden one -- 488 files, twice.
                Checked = false,
                Tag = b,
                ToolTipText = b.RelativePath
            };
            if (blocked || b.State == RepairFileState.RenamedAway)
                item.ForeColor = Color.FromArgb(0xA0, 0x45, 0x2A);
            else if (b.State == RepairFileState.Restored) item.ForeColor = SystemColors.GrayText;
            rows.Add(item);
        }
        list.ShowItemToolTips = true;
        list.Items.AddRange(rows.ToArray());

        void FitColumns()
        {
            list.BeginUpdate();
            try
            {
                foreach (ColumnHeader column in list.Columns)
                {
                    column.Width = -1;                       // widest cell
                    int content = column.Width;
                    column.Width = -2;                       // widest cell or heading
                    column.Width = Math.Max(content, column.Width);
                }
            }
            finally { list.EndUpdate(); }
        }
        FitColumns();

        // Sort by what a row stands for, not by its text: sizes as numbers, times as times, states
        // in the order that matters. With groups on, WinForms sorts inside each group.
        var headings = list.Columns.Cast<ColumnHeader>().Select(c => c.Text).ToArray();
        var sorter = new BackupRowSorter(blockedMods);
        var groupByMod = new CheckBox
        {
            Text = L.T(_currentLang, "GroupByMod"),
            Checked = true,
            AutoSize = true,
            Dock = DockStyle.Right,
            Padding = new Padding(8, 3, 4, 0)
        };
        groupByMod.CheckedChanged += (_, _) => list.ShowGroups = groupByMod.Checked;
        list.ColumnClick += (_, e) =>
        {
            // Sorting inside each mod's group only orders a handful of rows; sorting is for
            // comparing across mods, so it turns the groups off. Ticking the box brings them back.
            groupByMod.Checked = false;
            sorter.Toggle(e.Column);
            for (int i = 0; i < list.Columns.Count; i++)
                list.Columns[i].Text = i == sorter.Column ? headings[i] + (sorter.Descending ? " ▼" : " ▲") : headings[i];
            list.ListViewItemSorter = sorter;
            list.Sort();
        };

        var rowMenu = new ContextMenuStrip();
        rowMenu.Items.Add(L.T(_currentLang, "OpenFolder"), null, (_, _) =>
        {
            if (list.SelectedItems.Count > 0 && list.SelectedItems[0].Tag is RepairEngine.BackupInfo info)
                OpenInExplorer(info.FullPath);
        });
        rowMenu.Items.Add(L.T(_currentLang, "OpenModFolder"), null, (_, _) =>
        {
            if (list.SelectedItems.Count > 0 && list.SelectedItems[0].Tag is RepairEngine.BackupInfo info)
                OpenInExplorer(Path.Combine(root, info.ModName));
        });
        // Offered only where it can do anything: the file still has to be what this tool last
        // wrote, and the repair has to have written down what it did.
        var revertSeparator = new ToolStripSeparator();
        rowMenu.Items.Add(revertSeparator);
        // What the row's newest repair was decides what the item does: a Module, Customize or
        // Costume ID change rewrote several files and can only be taken back whole.
        RepairEngine.ModuleMove? rowMove = null;
        var revertItem = (ToolStripMenuItem)rowMenu.Items.Add(
            L.T(_currentLang, "RevertByRecord"), null, (_, _) =>
            {
                if (rowMove != null) RevertMoveByRecord(rowMove, dialog, root);
                else RevertSelectedByRecord(list, dialog, root);
            });
        // One place decides what a row offers. Worked out twice -- once here and once wherever
        // the menu is opened from -- the two drift, which is how a command that could not work
        // ended up on every row once already.
        void ShowRowMenu(ListViewItem hit, Point at)
        {
            list.SelectedItems.Clear();
            hit.Selected = true;

            // RevertOfferFor alone decides, whether 还原备份 covers the file included. The menu used
            // to ask the row's state as well, and the two disagreed over a file a repair created.
            var canRevert = hit.Tag is RepairEngine.BackupInfo;
            rowMove = null;
            if (canRevert && hit.Tag is RepairEngine.BackupInfo row)
            {
                try
                {
                    // Offered only where the engine would do it: a step recorded on several files
                    // -- a Texture ID moved in mod_tex_db.bin and in the model archives -- cannot be
                    // put back on one of them, and offering it there failed with a library error.
                    switch (_repairEngine.RevertOfferFor(root, row.RelativePath))
                    {
                        case RepairEngine.RevertOffer.None:
                            canRevert = false;
                            // A file whose .bak is gone and still is not offered: say why, so the
                            // missing item is not a mystery.
                            if (_repairEngine.WhyNotByRecord(root, row.RelativePath) is { } why)
                                AppendLog($"[REVERT] {why}");
                            break;
                        case RepairEngine.RevertOffer.WholeModuleMove:
                            rowMove = _repairEngine.ModuleMoveOf(root, row.RelativePath);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    canRevert = false;
                    AppendLog($"[ERROR] {ex.Message}");
                }
            }
            revertSeparator.Visible = canRevert;
            revertItem.Visible = canRevert;
            revertItem.Text = rowMove == null
                ? L.T(_currentLang, "RevertByRecord")
                : string.Format(L.T(_currentLang, "RevertMoveByRecord"), IdTypes.Label(rowMove.Type),
                                rowMove.OldId, rowMove.NewId, rowMove.Files.Count);

            rowMenu.Show(list, at);
        }

        list.MouseUp += (_, e) =>
        {
            if (e.Button != MouseButtons.Right) return;
            var hit = list.HitTest(e.Location).Item;
            if (hit != null) ShowRowMenu(hit, e.Location);
        };

        // DIVASCANNER_UI_ROWMENU=<text> opens the row menu on the first row whose mod name or
        // file path contains that text, so a screenshot can show what a row actually offers.
        // The path form is what reaches a particular row of a mod that has several hundred.
        if (Environment.GetEnvironmentVariable("DIVASCANNER_UI_ROWMENU") is { Length: > 0 } wantMenu)
            dialog.Shown += (_, _) =>
            {
                var first = rows.FirstOrDefault(r =>
                    ((RepairEngine.BackupInfo)r.Tag!).RelativePath.Contains(wantMenu, StringComparison.OrdinalIgnoreCase));
                if (first == null) return;
                first.EnsureVisible();
                ShowRowMenu(first, new Point(280, Math.Max(8, first.Bounds.Top + 8)));
                // The menu is a window of its own and closes the moment anything else takes
                // focus, so what it offers is written down rather than photographed.
                var info = (RepairEngine.BackupInfo)first.Tag!;
                AppendLog($"[UI] {info.RelativePath}（{info.State}，{info.Changes} 处修复）右键菜单：" +
                          string.Join(" / ", rowMenu.Items.Cast<ToolStripItem>()
                              .Where(x => x.Available && x.Text is { Length: > 0 })
                              .Select(x => x.Text)));
            };
        dialog.FormClosed += (_, _) => rowMenu.Dispose();

        // A repair rewrites the database and the archives together, so putting one back
        // without the others leaves the mod disagreeing with itself: the database holds the
        // old ID while the models still name the new one. Tick one, tick the set.
        // ItemChecked also fires while the list is being filled -- when the dialog's handle is
        // created, and whenever the search refills it -- and a sibling that is only half inserted
        // has no index yet; ticking it then threw. So nothing is synced until the dialog is up,
        // refills are fenced off, and a row still being inserted is skipped.
        var syncing = false;
        var ready = false;
        dialog.Shown += (_, _) => ready = true;

        // DIVASCANNER_UI_TICK=<mod name> ticks that mod's first row once the dialog is up, so a
        // screenshot shows which rows a tick carries with it rather than an untouched list.
        if (Environment.GetEnvironmentVariable("DIVASCANNER_UI_TICK") is { Length: > 0 } wanted)
            dialog.Shown += (_, _) =>
            {
                var first = rows.FirstOrDefault(r =>
                    ((RepairEngine.BackupInfo)r.Tag!).ModName.Contains(wanted, StringComparison.OrdinalIgnoreCase));
                if (first != null) { first.EnsureVisible(); first.Checked = true; }
            };
        list.ItemChecked += (_, e) =>
        {
            if (!ready || syncing || e.Item.Tag is not RepairEngine.BackupInfo info) return;
            syncing = true;
            try
            {
                var tick = e.Item.Checked && !blockedMods.Contains(info.ModName);
                // The rows a tick carries are the ones the restore will be handed -- asked of it
                // rather than decided again here. Deciding it here is how rows that could not be
                // ticked were restored anyway: this side had learned to leave archived backups
                // out and the restore had not.
                var taking = RepairEngine.PlanRestore(backups, new[] { info.ModName }).Taking.ToHashSet();
                foreach (var row in rows)
                {
                    var one = (RepairEngine.BackupInfo)row.Tag!;
                    if (!string.Equals(one.ModName, info.ModName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (row.ListView != null && row.Index < 0) continue;
                    var wanted = tick && taking.Contains(one);
                    if (row.Checked != wanted) row.Checked = wanted;
                }
            }
            finally { syncing = false; }
        };

        var search = new TextBox { Dock = DockStyle.Fill, PlaceholderText = L.T(_currentLang, "SearchBackups") };
        search.TextChanged += (_, _) =>
        {
            var needle = search.Text.Trim();
            // The preset names one mod, so it keeps that mod's rows and no other: matched as text,
            // "Mod A" also kept "Mod A - Variant", and 全选 ticked both.
            var oneMod = preset is { Length: > 0 } && string.Equals(needle, preset, StringComparison.OrdinalIgnoreCase);
            list.BeginUpdate();
            syncing = true;
            try
            {
                list.Items.Clear();
                list.Items.AddRange(rows
                    .Where(r =>
                    {
                        var info = (RepairEngine.BackupInfo)r.Tag!;
                        return needle.Length == 0
                               || (oneMod
                                   ? string.Equals(info.ModName, needle, StringComparison.OrdinalIgnoreCase)
                                   : info.RelativePath.Contains(needle, StringComparison.OrdinalIgnoreCase));
                    })
                    .ToArray());
            }
            finally
            {
                syncing = false;
                list.EndUpdate();
            }
            FitColumns();
        };
        // Set after the handler above is attached, so setting it filters the list. Set before it,
        // the box showed one mod's name over every mod's rows, and 全选 ticked them all.
        if (preset is { Length: > 0 }) search.Text = preset;

        var hint = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = 46,
            Padding = new Padding(6, 6, 6, 0),
            Text = L.T(_currentLang, "RestoreBackupsHint")
        };

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Padding = new Padding(6)
        };
        var okButton = new Button { Text = L.T(_currentLang, "RestoreSelected"), AutoSize = true, DialogResult = DialogResult.OK };
        var cancelButton = new Button { Text = L.T(_currentLang, "Cancel"), AutoSize = true, DialogResult = DialogResult.Cancel };
        var noneButton = new Button { Text = L.T(_currentLang, "ClearSelection"), AutoSize = true };
        var allButton = new Button { Text = L.T(_currentLang, "SelectAll"), AutoSize = true };
        // These act on what the search has left on screen, which is the point of the search.
        allButton.Click += (_, _) => { foreach (ListViewItem i in list.Items) i.Checked = true; };
        noneButton.Click += (_, _) => { foreach (ListViewItem i in list.Items) i.Checked = false; };
        buttons.Controls.Add(cancelButton);
        buttons.Controls.Add(okButton);
        buttons.Controls.Add(noneButton);
        buttons.Controls.Add(allButton);

        // One button for both ways a row can be beyond restoring: a backup whose file changed
        // since, and a record whose backup is gone altogether. They are cleared differently --
        // one backup to the Recycle Bin, one line in the history -- but to the user they are the
        // same thing, so the count is the sum and the confirmation says which is which.
        var staleCount = backups.Count(IsStale);
        var noBackupCount = backups.Count(b => b.State == RepairFileState.NoBackup);
        if (staleCount + noBackupCount > 0)
        {
            var clearButton = new Button
            {
                Text = string.Format(L.T(_currentLang, "ClearUnrestorable"), staleCount + noBackupCount),
                AutoSize = true
            };
            clearButton.Click += (_, _) =>
            {
                if (RepairEngine.IsGameRunning())
                {
                    MessageBox.Show(dialog, L.T(_currentLang, "GameRunningBlock"),
                                    L.T(_currentLang, "RestoreBackups"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                var answer = MessageBox.Show(dialog,
                    string.Format(L.T(_currentLang, "ClearUnrestorableConfirm"),
                                  staleCount + noBackupCount, staleCount, noBackupCount),
                    L.T(_currentLang, "RestoreBackups"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (answer != DialogResult.Yes) return;
                try
                {
                    var gone = RepairEngine.DiscardStaleBackups(_modsPathTextBox.Text, backups);
                    var cleared = RepairEngine.ClearRecordsWithoutBackup(_modsPathTextBox.Text, backups);
                    AppendLog($"[RESTORE] 已清理 {gone + cleared} 条无法还原的记录：" +
                              $"{gone} 个备份移入回收站，{cleared} 条修复记录标记为已清除");
                }
                catch (Exception ex)
                {
                    AppendLog($"[ERROR] ClearUnrestorable: {ex.Message}");
                    MessageBox.Show(dialog, ex.Message, L.T(_currentLang, "RestoreBackups"));
                }
                dialog.DialogResult = DialogResult.Abort;
            };
            buttons.Controls.Add(clearButton);
        }

        dialog.Controls.Add(list);
        var searchBar = new Panel { Dock = DockStyle.Top, Height = search.PreferredHeight + 4 };
        searchBar.Controls.Add(search);
        searchBar.Controls.Add(groupByMod);
        dialog.Controls.Add(searchBar);
        dialog.Controls.Add(hint);
        dialog.Controls.Add(buttons);
        dialog.AcceptButton = okButton;
        dialog.CancelButton = cancelButton;

        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        var chosenMods = rows.Where(r => r.Checked)
                             .Select(r => ((RepairEngine.BackupInfo)r.Tag!).ModName)
                             .Where(m => !blockedMods.Contains(m))
                             .Distinct(StringComparer.OrdinalIgnoreCase)
                             .ToList();

        if (chosenMods.Count == 0) return;

        // Say exactly what is about to be undone. Ticks survive a search, so the list can hold mods
        // the screen no longer shows; this is the last point where that can be seen.
        // Files, not backups. One file can have several -- the plain .bak plus the ones set
        // aside as .bak.<when>.old -- and the restore puts back the earliest of each, so counting
        // the rows said 18 where 11 files were going back.
        var fileCount = RepairEngine.PlanRestore(backups, chosenMods).PuttingBack.Count;
        var shown = string.Join(Environment.NewLine, chosenMods.Take(15).Select(m => "  " + m));
        if (chosenMods.Count > 15) shown += Environment.NewLine + string.Format(L.T(_currentLang, "RestoreConfirmMore"), chosenMods.Count - 15);

        var ask = string.Format(L.T(_currentLang, "RestoreConfirm"), chosenMods.Count, fileCount, shown);

        // What the repair changed and the restore cannot reach. Said before it runs, not after:
        // a file with no backup stays exactly as the repair left it, and the mod comes out half
        // one thing and half the other.
        try
        {
            var (changed, without, unknown, created) = RepairEngine.ChangedFiles(root, chosenMods);
            void Tell(string key, List<string> files)
            {
                if (files.Count == 0) return;
                ask += Environment.NewLine + Environment.NewLine
                     + string.Format(L.T(_currentLang, key), changed.Count, files.Count)
                     + Environment.NewLine
                     + string.Join(Environment.NewLine, files.Take(10).Select(f => "    " + f));
                if (files.Count > 10)
                    ask += Environment.NewLine + string.Format(L.T(_currentLang, "RestoreConfirmMore"), files.Count - 10);
            }
            Tell("RestoreCreatedWarn", created);
            Tell("RestoreNoBackupWarn", without);
            Tell("RestoreUnknownWarn", unknown);
        }
        catch (RepairStateUnreadableException ex)
        {
            AppendLog($"[ERROR] {ex.Message}");
            MessageBox.Show(this, ex.Message, L.T(_currentLang, "RestoreBackups"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] ChangedFiles: {ex.Message}");
        }

        var confirm = MessageBox.Show(this, ask,
            L.T(_currentLang, "RestoreBackups"), MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (confirm != DialogResult.Yes) return;

        int done = 0;
        int needManual = 0;
        var putBack = new List<string>();
        var failures = new List<string>();
        var stopped = false;
        _stopCancel = new CancellationTokenSource();
        var token = _stopCancel.Token;
        SetBusy(true);
        _stopButton.Text = L.T(_currentLang, "StopWork");
        _stopButton.Enabled = true;
        _stopButton.Visible = true;
        _progressBar.Style = ProgressBarStyle.Continuous;
        _progressBar.Maximum = chosenMods.Count;
        _progressBar.Value = 0;
        try
        {
            // Off the UI thread: a few hundred mods take minutes, and the window has to keep
            // answering -- to show where it is and to take the stop button.
            await Task.Run(() =>
            {
                foreach (var mod in chosenMods)
                {
                    if (token.IsCancellationRequested) { stopped = true; break; }
                    // Every backup of the mod, not just the rows the search left visible, and
                    // the same answer the list ticked and the confirmation counted. NeedsHand is
                    // set aside rather than dropped: the file is not under the name the backup
                    // belongs to and nothing records where it went, so the rest of the mod goes
                    // back and these are counted out loud instead of disappearing.
                    var plan = RepairEngine.PlanRestore(backups, new[] { mod });
                    var manual = plan.NeedsHand;
                    var files = plan.Taking;
                    if (files.Count == 0)
                    {
                        needManual += manual.Count;
                        AppendLog($"[RESTORE] {mod}: 0 个文件可以还原，{manual.Count} 个需要手动确认");
                        continue;
                    }
                    try
                    {
                        var kept = _repairEngine.RestoreMod(root, files,
                            backups.Where(b => string.Equals(b.ModName, mod, StringComparison.OrdinalIgnoreCase)).ToList());
                        needManual += manual.Count + kept.Count;
                        AppendLog($"[RESTORE] {mod}: 还原 {plan.PuttingBack.Count} 个文件"
                                  + (manual.Count > 0 ? $"，另有 {manual.Count} 个需要手动确认" : "")
                                  + (kept.Count > 0 ? $"，{kept.Count} 个文件与修复记录对不上，已保留未删除" : ""));
                        foreach (var one in kept) AppendLog($"[RESTORE]     保留: {one}");
                        putBack.Add(mod);
                        done++;
                    }
                    catch (GameRunningException)
                    {
                        // Same as a batch repair: the game was started, and every mod after this one
                        // would be refused too. Nothing of this mod was touched.
                        failures.Add(L.T(_currentLang, "GameRunningBlock"));
                        AppendLog($"[STOP] Mega Mix+ started during the restore; {chosenMods.Count - done} mod(s) not restored");
                        break;
                    }
                    catch (Exception ex)
                    {
                        failures.Add($"{mod}: {ex.Message}");
                        AppendLog($"[ERROR] Restore {mod}: {ex.Message}");
                    }
                    var position = done + failures.Count;
                    BeginInvoke(() =>
                    {
                        _progressBar.Value = Math.Min(position, _progressBar.Maximum);
                        _progressLabel.Text = string.Format(L.T(_currentLang, "RestoreProgress"), position, chosenMods.Count);
                    });
                }
            });
        }
        finally
        {
            _stopButton.Visible = false;
            _stopCancel?.Dispose();
            _stopCancel = null;
            SetBusy(false);
        }
        if (stopped) AppendLog($"[STOP] Restore stopped by the user after {done} mod(s); {chosenMods.Count - done - failures.Count} not restored");

        // On the UI thread, because it clears the gate cache the conflict tree reads and saves
        // the inventory. The restore loop above runs on a worker thread and only collects names.
        foreach (var name in putBack) ForgetRelationDecisionsAbout(name);

        var summary = string.Format(L.T(_currentLang, "RestoreModsDone"), done, failures.Count);
        // Never let the count read as "everything went back" when some of it did not.
        if (needManual > 0)
            summary += Environment.NewLine + string.Format(L.T(_currentLang, "RestoreNeedsHand"), needManual);
        if (stopped) summary += Environment.NewLine + string.Format(L.T(_currentLang, "RestoreStopped"), chosenMods.Count - done - failures.Count);
        if (failures.Count > 0)
            summary += Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, failures.Take(10));
        if (done > 0) Chime.RestoreFinished();
        MessageBox.Show(this, summary, L.T(_currentLang, "RestoreBackups"));

        // The inventory now describes files that no longer exist in that form. The scan also
        // recomputes the module chains, which is what says whether these mods came back whole.
        if (done > 0)
        {
            _checkAfterScan = chosenMods.ToList();
            ScanButton_Click(null, EventArgs.Empty);
        }
    }

    /// <summary>Orders restore rows by the backup behind them rather than by the text shown.</summary>
    private sealed class BackupRowSorter : System.Collections.IComparer
    {
        private readonly HashSet<string> _blockedMods;
        public int Column { get; private set; } = -1;
        public bool Descending { get; private set; }

        public BackupRowSorter(HashSet<string> blockedMods) => _blockedMods = blockedMods;

        public void Toggle(int column)
        {
            Descending = column == Column && !Descending;
            Column = column;
        }

        /// <summary>The order worth reading in: what can be restored, what already is, what cannot.</summary>
        private int Rank(RepairEngine.BackupInfo b) =>
            b.State is RepairFileState.Replaced or RepairFileState.Missing ? 4
            : b.State == RepairFileState.RenamedAway ? 3
            : _blockedMods.Contains(b.ModName) ? 2
            : b.State == RepairFileState.Restored ? 1
            : 0;

        public int Compare(object? x, object? y)
        {
            if (x is not ListViewItem { Tag: RepairEngine.BackupInfo a } || y is not ListViewItem { Tag: RepairEngine.BackupInfo b })
                return 0;
            int result = Column switch
            {
                0 => string.Compare(a.ModName, b.ModName, StringComparison.OrdinalIgnoreCase),
                2 => Rank(a).CompareTo(Rank(b)),
                3 => a.BackedUpUtc.CompareTo(b.BackedUpUtc),
                4 => a.BackupSize.CompareTo(b.BackupSize),
                _ => string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase)
            };
            if (result == 0) result = string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase);
            return Descending ? -result : result;
        }
    }

    private static DateTime? ReleaseDateOf(Dictionary<string, ModMeta> meta, string modName)
        => meta.TryGetValue(modName, out var m) ? m.ReleaseDate : null;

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

    /// <summary>
    /// Whether a scan, a repair, a restore or a refresh is under way. SetBusy greys out the main
    /// window's buttons, but the review window is not modal and stays usable, so every entry that
    /// writes a mod's files asks this as well: from it, a restore once started in the middle of a
    /// batch repair, both writing the same mod, and Stop could no longer stop the batch.
    /// </summary>
    private bool _busy;

    /// <returns>True, having said so, when other work is under way and this entry must not start.</returns>
    private bool RefuseWhileWorking()
    {
        if (!_busy && !_scanRunning) return false;
        var text = L.T(_currentLang, "WaitForOtherWork");
        AppendLog("[BUSY] " + text);
        MessageBox.Show(this, text, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        return true;
    }

    private void SetBusy(bool busy, string? status = null)
    {
        if (InvokeRequired) { BeginInvoke(() => SetBusy(busy, status)); return; }

        _busy = busy;

        UseWaitCursor = busy;
        _progressPanel.Visible = busy || _currentResult != null;
        _scanButton.Enabled = !busy;
        _batchFixButton.Enabled = !busy && _checkedCount > 0;
        _batchIgnoreButton.Enabled = !busy && _checkedCount > 0;
        _batchRestoreButton.Enabled = !busy && _checkedCount > 0;
        _sortCombo.Enabled = !busy;
        _viewByModRadio.Enabled = !busy;
        _viewByIdRadio.Enabled = !busy;
        _tabs.Enabled = !busy;
        _includeDisabledCheck.Enabled = !busy;
        _showIgnoredCheck.Enabled = !busy;
        _hideVanillaCopiesCheck.Enabled = !busy;
        _relationButton.Enabled = !busy && _currentResult is { ModRelations.Count: > 0 };
        _typeFilterCombo.Enabled = !busy;
        _categoryFilterCombo.Enabled = !busy;
        _nameSearchBox.Enabled = !busy;
        _nameSearchClear.Enabled = !busy;
        _fileSearchBox.Enabled = !busy;
        _fileSearchClear.Enabled = !busy;
        _selectAllButton.Enabled = !busy;
        _clearVisibleButton.Enabled = !busy;
        _invertSelectionButton.Enabled = !busy;
        _clearSelectionButton.Enabled = !busy;
        _smartSelectButton.Enabled = !busy;
        _restoreBackupsButton.Enabled = !busy;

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
    /// Lines that are about the tool working rather than about the mods. They belong in the log
    /// for diagnosis and nowhere near the one line the user actually reads.
    /// </summary>
    private static bool WorthShowing(string line) =>
        !line.Contains("[PERF]", StringComparison.Ordinal)
        && !line.Contains("[BASE]", StringComparison.Ordinal)
        && !line.Contains("[DATE]", StringComparison.Ordinal);

    /// <summary>
    /// Put a line on the strip along the bottom. Null leaves whatever is there and only refreshes
    /// the unread count, which is what clicking through to the log does.
    /// </summary>
    private void ShowMessage(string? line)
    {
        if (line != null)
        {
            _messageLabel.Text = line;
            _messageLabel.ForeColor = line.Contains("[ERROR]", StringComparison.Ordinal)
                ? TagIgnoredColor
                : line.Contains("[SELECT]", StringComparison.Ordinal)
                  || line.Contains("[RELATION]", StringComparison.Ordinal)
                    ? SystemColors.GrayText : SystemColors.ControlText;
        }
        _messageMore.Text = _unreadMessages > 1
            ? string.Format(L.T(_currentLang, "MessagesMore"), _unreadMessages - 1) : "";
        _messageStrip.Visible = _messageLabel.Text.Length > 0;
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

        // The strip shows the last line worth reading; the ones before it are counted, not shown.
        var worth = pending.Where(WorthShowing).ToList();
        if (worth.Count > 0)
        {
            if (_mainSplit.Panel2Collapsed) _unreadMessages += worth.Count;
            ShowMessage(worth[^1]);
        }

        var text = string.Join(Environment.NewLine, pending) + Environment.NewLine;

        // Decide before appending: once the new text is in, the old view position is gone.
        // Scrolled up to read something, or with a selection waiting to be copied, the view
        // stays put; sitting at the bottom means the user is watching the tail, so follow it.
        var follow = _logBox.SelectionLength == 0 && IsTailVisible(_logBox);

        // Keep the box bounded; a full scan can emit far more lines than anyone reads
        if (_logBox.Lines.Length > LogBoxLineLimit) _logBox.Clear();
        _logBox.AppendText(text);

        if (follow)
        {
            _logBox.SelectionStart = _logBox.TextLength;
            _logBox.SelectionLength = 0;
            _logBox.ScrollToCaret();
        }
    }

    /// <summary>
    /// True when the last line is already on screen. AppendText moves the caret but does not
    /// bring it into view, so without this the log silently stops following after one screenful.
    /// </summary>
    private static bool IsTailVisible(RichTextBox box)
    {
        if (box.TextLength == 0) return true;
        var bottomEdge = new Point(1, Math.Max(1, box.ClientSize.Height - 2));
        var lastLine = box.GetLineFromCharIndex(box.TextLength - 1);
        // One line of slack: the text ends with a newline, so the final visual line is empty.
        return box.GetLineFromCharIndex(box.GetCharIndexFromPosition(bottomEdge)) >= lastLine - 1;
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
                $"ConflictMap={_conflictMap?.Count ?? 0}, CheckedKeys={_ticks.Count}, TreeNodes={_modTree.Nodes.Count}");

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
        _selectAllButton.Text = L.T(_currentLang, "SelectAll");
        _clearVisibleButton.Text = L.T(_currentLang, "ClearVisible");
        _invertSelectionButton.Text = L.T(_currentLang, "InvertSelection");
        _clearSelectionButton.Text = L.T(_currentLang, "ClearSelection");
        _smartSelectButton.Text = L.T(_currentLang, "SmartSelect");
        _restoreBackupsButton.Text = L.T(_currentLang, "RestoreBackups");
        _hideVanillaCopiesCheck.Text = L.T(_currentLang, "HideVanillaCopies");
        _staleRescanButton.Text = L.T(_currentLang, "StaleRescan");
        UpdateReportLink();
        _tips.SetToolTip(_staleDismissButton, L.T(_currentLang, "StaleDismiss"));
        _tips.SetToolTip(_relationButton, L.T(_currentLang, "RelationOpenTip"));
        UpdateRelationButton();
        _tips.SetToolTip(_hideVanillaCopiesCheck, L.T(_currentLang, "HideVanillaCopiesTip"));
        _sortLabel.Text = L.T(_currentLang, "SortLabel");
        _filterLabel.Text = L.T(_currentLang, "FilterLabel");
        // The box searches different things on the two pages, so it says which.
        _nameSearchBox.PlaceholderText = L.T(_currentLang, "NameSearchPlaceholder");
        _fileSearchBox.PlaceholderText = L.T(_currentLang, "FileSearchPlaceholder");
        _tips.SetToolTip(_nameSearchBox, L.T(_currentLang, "NameSearchTip"));
        _tips.SetToolTip(_nameSearchClear, L.T(_currentLang, "NameSearchClear"));
        _tips.SetToolTip(_fileSearchBox, L.T(_currentLang, "NameSearchTip"));
        _tips.SetToolTip(_fileSearchClear, L.T(_currentLang, "NameSearchClear"));
        UpdateNameSearchStatus();
        _logLabel.Text = L.T(_currentLang, "LogLabel");
        _logLevelLabel.Text = L.T(_currentLang, "LogLevelLabel");
        _copyLogButton.Text = L.T(_currentLang, "CopyAll");
        _clearLogButton.Text = L.T(_currentLang, "ClearLog");
        _dumpDiagButton.Text = L.T(_currentLang, "DumpDiag");
        _openLogButton.Text = L.T(_currentLang, "OpenLogFile");
        _viewLabel.Text = L.T(_currentLang, "ViewLabel");
        _viewByModRadio.Text = L.T(_currentLang, "ViewByMod");
        _viewByIdRadio.Text = L.T(_currentLang, FilesTabActive ? "ViewByFile" : "ViewById");
        UpdateTabCounts();
        _tabFiles.ToolTipText = L.T(_currentLang, "TabFilesTip");
        UpdateLogToggleText();

        // Every button says what it acts on, because the word on it cannot.
        _scanTip.SetToolTip(_scanButton, L.T(_currentLang, "TipScan"));
        _scanTip.SetToolTip(_clearVisibleButton, L.T(_currentLang, "TipClearVisible"));
        _scanTip.SetToolTip(_includeDisabledCheck, L.T(_currentLang, "TipIncludeDisabled"));
        _scanTip.SetToolTip(_hideVanillaCopiesCheck, L.T(_currentLang, "TipHideVanillaCopies"));
        _scanTip.SetToolTip(_restoreBackupsButton, L.T(_currentLang, "TipRestoreBackups"));
        _scanTip.SetToolTip(_reportButton, L.T(_currentLang, "TipReport"));
        _scanTip.SetToolTip(_batchFixButton, L.T(_currentLang, "TipBatchFix"));
        _scanTip.SetToolTip(_batchIgnoreButton, L.T(_currentLang, "TipBatchIgnore"));
        _scanTip.SetToolTip(_batchRestoreButton, L.T(_currentLang, "TipBatchRestore"));
        _scanTip.SetToolTip(_smartSelectButton, L.T(_currentLang, "TipSmartSelect"));

        // Keeps the current selection and the live checked count
        RefillSortCombo();
        RefillFilterCombos();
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
            _sortCombo.Items.Add(L.T(_currentLang, "SortByDateNewest"));
            _sortCombo.Items.Add(L.T(_currentLang, "SortByDateOldest"));
            _sortCombo.SelectedIndex = Math.Min(previous, _sortCombo.Items.Count - 1);
        }
        finally
        {
            _suppressSortEvent = false;
        }
    }

    /// <summary>
    /// Size a drop-down to its longest entry. A fixed width was fine for one language and
    /// clipped in the next: "Songs + modules" is half again as wide as 歌曲+模组.
    /// </summary>
    private static void FitComboWidth(ComboBox combo)
    {
        int widest = 0;
        foreach (var item in combo.Items)
            widest = Math.Max(widest, TextRenderer.MeasureText(item?.ToString() ?? "", combo.Font).Width);

        combo.Width = widest + SystemInformation.VerticalScrollBarWidth + 12;
    }

    private void RefillFilterCombos()
    {
        var previousType = Math.Max(0, _typeFilterCombo.SelectedIndex);
        var previousCategory = Math.Max(0, _categoryFilterCombo.SelectedIndex);
        _suppressFilterEvent = true;
        try
        {
            _typeFilterCombo.Items.Clear();
            _typeFilterCombo.Items.Add(L.T(_currentLang, "AllTypes"));
            foreach (var type in ColumnTypes) _typeFilterCombo.Items.Add(IdTypes.ColumnLabel(type));
            _typeFilterCombo.SelectedIndex = Math.Min(previousType, _typeFilterCombo.Items.Count - 1);

            _categoryFilterCombo.Items.Clear();
            _categoryFilterCombo.Items.Add(L.T(_currentLang, "AllCategories"));
            foreach (var category in Enum.GetValues<ModCategory>())
                _categoryFilterCombo.Items.Add(L.T(_currentLang, "Cat_" + category));
            _categoryFilterCombo.SelectedIndex = Math.Min(previousCategory, _categoryFilterCombo.Items.Count - 1);

            // After filling, never before: the widest entry is what has to fit, and it
            // changes with the language.
            FitComboWidth(_typeFilterCombo);
            FitComboWidth(_categoryFilterCombo);
            FitComboWidth(_sortCombo);
        }
        finally
        {
            _suppressFilterEvent = false;
        }
    }

    private void FilterCombo_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_suppressFilterEvent) return;

        // Index 0 is "all" in both menus; the rest follow ColumnTypes and ModCategory.
        var t = _typeFilterCombo.SelectedIndex;
        _typeFilter = t >= 1 && t <= ColumnTypes.Length ? ColumnTypes[t - 1] : null;
        var c = _categoryFilterCombo.SelectedIndex;
        _categoryFilter = c >= 1 ? (ModCategory)(c - 1) : null;

        if (_currentResult == null) return;

        // Filtering is a way of looking, not a way of choosing: the ticks stay. They used to be
        // dropped here so that the batch count could never include a row off screen, which meant
        // narrowing to one mod after a smart select threw away everything it had picked for the
        // other six hundred. The batch buttons say how many of their ticks are out of sight
        // instead, so nothing is armed invisibly.
        AfterBulkSelectionChange();
    }

    /// <summary>
    /// The mods whose folder name, or a module or accessory name they define, contains the text;
    /// null when the box is empty, which means no filtering at all.
    /// </summary>
    private HashSet<string>? MatchNameSearch(string text)
    {
        _nameHits = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var term = FoldForSearch(text.Trim());
        if (term.Length == 0) return null;

        var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var modsRoot = _modsPathTextBox.Text;
        if (Directory.Exists(modsRoot))
            foreach (var dir in Directory.EnumerateDirectories(modsRoot))
            {
                var name = Path.GetFileName(dir);
                if (FoldForSearch(name).Contains(term, StringComparison.Ordinal)) matched.Add(name);
            }
        foreach (var (mod, names) in _moduleNames)
        {
            var hits = names.Where(n => FoldForSearch(n).Contains(term, StringComparison.Ordinal)).ToList();
            if (hits.Count == 0) continue;
            matched.Add(mod);
            _nameHits[mod] = hits;
        }
        return matched;
    }

    /// <summary>
    /// Text as the search compares it: case, full-width letters and the several apostrophes and
    /// quotes an input method may type all read as their plain form. Each character maps to one
    /// character, so a position found in the folded text is the same position in the original --
    /// which is what lets the match be highlighted where it is.
    /// </summary>
    private static string FoldForSearch(string text)
    {
        var chars = text.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (c >= '\uFF01' && c <= '\uFF5E') c = (char)(c - 0xFEE0);
            else if (c == '\u3000') c = ' ';
            else if (c is '\u2018' or '\u2019' or '\u201B' or '\u2032' or '\u00B4' or '`') c = '\'';
            else if (c is '\u201C' or '\u201D' or '\u201E' or '\u2033') c = '"';
            chars[i] = char.ToLowerInvariant(c);
        }
        return new string(chars);
    }

    /// <summary>The text split so the parts matching the current search are marked.</summary>
    private List<RowSegment> HighlightSearch(string text, Color? color)
    {
        var segments = new List<RowSegment>();
        var term = _nameFilter == null ? "" : FoldForSearch(SearchBox.Text.Trim());
        if (term.Length == 0) { segments.Add(new RowSegment(text, color)); return segments; }

        var folded = FoldForSearch(text);
        int at = 0;
        while (at < text.Length)
        {
            var hit = folded.IndexOf(term, at, StringComparison.Ordinal);
            if (hit < 0) break;
            if (hit > at) segments.Add(new RowSegment(text[at..hit], color));
            segments.Add(new RowSegment(text.Substring(hit, term.Length), color, Highlight: true));
            at = hit + term.Length;
        }
        if (at < text.Length) segments.Add(new RowSegment(text[at..], color));
        return segments;
    }

    /// <summary>
    /// "« module name »" after a mod the search found by a name it defines: the tree shows folder
    /// names only, so without this a hit on "Isn't it B" would show a row that seems unrelated.
    /// </summary>
    private List<RowSegment> NameHitSegments(string modName)
    {
        var segments = new List<RowSegment>();
        if (_nameFilter == null || !_nameHits.TryGetValue(modName, out var hits) || hits.Count == 0) return segments;

        segments.Add(new RowSegment("  « ", SearchNoteColor));
        for (int i = 0; i < Math.Min(2, hits.Count); i++)
        {
            if (i > 0) segments.Add(new RowSegment(" / ", SearchNoteColor));
            segments.AddRange(HighlightSearch(hits[i], SearchNoteColor));
        }
        if (hits.Count > 2) segments.Add(new RowSegment(string.Format(L.T(_currentLang, "NameSearchMoreNames"), hits.Count - 2), SearchNoteColor));
        segments.Add(new RowSegment(" »", SearchNoteColor));
        return segments;
    }

    /// <summary>
    /// Rows for what the search found beyond the conflict rows: a mod with no conflict to list
    /// still gets a row saying so, and a search that found nothing says that instead of leaving
    /// the list blank.
    /// </summary>
    private void AddSearchResultRows()
    {
        if (_nameFilter == null) return;

        var rows = new List<TreeNode>();
        if (_nameFilter.Count == 0)
        {
            var text = string.Format(L.T(_currentLang, "NameSearchNone"), SearchBox.Text.Trim());
            var empty = new TreeNode(text) { Tag = $"{TagSearchEmpty}|*" };
            _rowSegments[empty] = new List<RowSegment> { new(text, SearchNoteColor) };
            rows.Add(empty);
        }

        var map = _conflictMap ?? new Dictionary<string, List<ConflictDetail>>();
        foreach (var mod in _nameFilter.OrderBy(m => m, StringComparer.OrdinalIgnoreCase))
        {
            var hasConflicts = map.TryGetValue(mod, out var details) && details.Count > 0;
            if (hasConflicts && VisibleDetails(mod, details!).Count > 0) continue;

            var segments = ModSegments(mod);
            segments.AddRange(NameHitSegments(mod));
            segments.Add(new RowSegment("  " + L.T(_currentLang, hasConflicts ? "NameSearchHiddenConflicts" : "NameSearchNoConflicts"), TagDisabledColor));
            var node = new TreeNode(SegmentText(segments)) { Tag = $"{TagSearchHit}|{mod}" };
            _rowSegments[node] = segments;
            rows.Add(node);
        }
        AddTopLevelNodes(rows);
    }

    /// <summary>How many mods the file page is left with, in the same place the other page counts.</summary>
    /// <summary>Files the whole-library search turned up, in the order their rows are shown.</summary>
    private List<ScanEngine.FoundFile> _foundFiles = new();

    /// <summary>
    /// When the search matches nothing on this page, look through every mod's rom folder for the
    /// text and show what is there. The page lists contested paths, so a file only one enabled mod
    /// ships is not on it -- and coming back empty for a file the user can see on disk reads as a
    /// broken search rather than as "nothing is fighting over it".
    ///
    /// The rows carry the same tag shape the other file rows do, so double-click, Enter and the
    /// right-click menu's "open containing folder" already work on them.
    /// </summary>
    /// <param name="matched">
    /// What the search found on this page. Not the number of rows in the tree: the file page's
    /// headings are there at zero as well, so the tree is never empty.
    /// </param>
    private void AddWholeLibrarySearch(FileRowArrangement arrangement, int matched)
    {
        _foundFiles = new List<ScanEngine.FoundFile>();
        if (_fileSearchTerm.Length == 0 || matched > 0) return;
        // On the conflict page, matching a mod is not a dead end even when the filters then hide
        // every row it has.
        if (!FilesTabActive && _nameFilter is { Count: > 0 }) return;

        try
        {
            var root_ = _modsPathTextBox.Text;
            var loaded = LoadedPaths.Read(root_);
            _foundFiles = ScanEngine.FindFilesNamed(root_, _fileSearchTerm, loaded.IsActive);
        }
        catch (Exception ex)
        {
            AppendLog($"[SEARCH] 全库查找失败: {ex.Message}");
            return;
        }
        if (_foundFiles.Count == 0) return;

        var mods = _foundFiles.Select(f => f.Mod).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var root = new TreeNode(string.Format(L.T(_currentLang, "FoundElsewhereHeader"),
            _fileSearchTerm, mods, _foundFiles.Count))
        {
            Tag = $"{TagFoundFile}|-1",
            ForeColor = OverlapWarnColour
        };

        for (int i = 0; i < _foundFiles.Count; i++)
        {
            var found = _foundFiles[i];
            var node = new TreeNode("") { Tag = $"{TagFoundFile}|{i}" };
            var segments = new List<RowSegment>
            {
                new(found.Mod, found.Enabled ? null : RowPainter.Disabled)
            };
            if (!found.Enabled)
                segments.Add(new RowSegment(L.T(_currentLang, "RelationOffSuffix"), RowPainter.Disabled));
            segments.Add(new RowSegment("    ", null));
            segments.Add(new RowSegment(found.RelativePath, LostColour));
            _rowSegments[node] = segments;
            node.Text = SegmentText(segments);
            root.Nodes.Add(node);
        }

        _modTree.Nodes.Add(root);
        root.Expand();
        SearchStatus.Text = string.Format(L.T(_currentLang, "FoundElsewhereStatus"), _foundFiles.Count);
        SearchStatus.ForeColor = SystemColors.ControlText;
    }

    /// <summary>
    /// Open the folder holding the file this row found, with the file itself selected. Returns
    /// whether the row was one of those, so Enter falls through to its usual meaning elsewhere.
    /// </summary>
    private bool OpenFoundFile(TreeNode? node)
    {
        if (node == null) return false;
        var tags = ParseNodeTag(node);
        if (tags.Length < 2 || tags[0] != TagFoundFile) return false;
        if (!int.TryParse(tags[1], out var i) || i < 0 || i >= _foundFiles.Count) return false;

        OpenInExplorer(Path.Combine(_modsPathTextBox.Text, _foundFiles[i].Mod, _foundFiles[i].RelativePath));
        return true;
    }

    /// <summary>
    /// The line beside the search box, written once after every section of the file page has
    /// been built, from what all of them showed. Written by whichever section ran last, it said
    /// 没有结果 while three other sections were showing rows.
    /// </summary>
    private void UpdateFileSearchStatus(FileRowArrangement arrangement, int hits)
    {
        if (_fileSearchTerm.Length == 0) { SearchStatus.Text = ""; return; }
        SearchStatus.Text = hits == 0
            ? L.T(_currentLang, "NameSearchStatusNone")
            : string.Format(L.T(_currentLang, arrangement == FileRowArrangement.ByFile
                                              ? "FileSearchStatusByFile" : "FileSearchStatus"), hits);
        SearchStatus.ForeColor = hits == 0 ? TagIgnoredColor : SystemColors.ControlText;
    }

    private void UpdateNameSearchStatus()
    {
        if (_nameFilter == null) { SearchStatus.Text = ""; return; }
        if (_nameFilter.Count == 0)
        {
            SearchStatus.Text = L.T(_currentLang, "NameSearchStatusNone");
            SearchStatus.ForeColor = TagIgnoredColor;
            return;
        }
        var map = _conflictMap ?? new Dictionary<string, List<ConflictDetail>>();
        var withConflicts = _nameFilter.Count(m => map.TryGetValue(m, out var d) && d.Count > 0);
        SearchStatus.Text = string.Format(L.T(_currentLang, "NameSearchStatus"), _nameFilter.Count, withConflicts);
        SearchStatus.ForeColor = SystemColors.ControlText;
    }

    /// <summary>Ctrl+F goes to the search box, as it does in nearly every program with one.</summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.F))
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    /// <summary>
    /// What the file page searches by: the mod's folder name, the file's name, and the path it
    /// sits at. Empty means everything matches, so the tree builders can call it unconditionally.
    /// </summary>
    private string _fileSearchTerm = "";

    private bool FileSearchMatches(params string?[] fields)
    {
        if (_fileSearchTerm.Length == 0) return true;
        foreach (var field in fields)
            if (field != null && FoldForSearch(field).Contains(_fileSearchTerm, StringComparison.Ordinal))
                return true;
        return false;
    }

    private void ApplyNameSearch()
    {
        var text = SearchBox.Text.Trim();
        _fileSearchTerm = FoldForSearch(text);
        if (FilesTabActive)
        {
            _nameFilter = null;
            if (_currentResult != null) Timed("PopulateConflictTree", PopulateConflictTree);
            return;
        }
        _nameFilter = MatchNameSearch(text);
        UpdateNameSearchStatus();
        if (_currentResult == null) return;

        if (_nameFilter != null)
        {
            var map = _conflictMap ?? new Dictionary<string, List<ConflictDetail>>();
            var withConflicts = _nameFilter.Count(m => map.TryGetValue(m, out var d) && d.Count > 0);
            AppendLog(string.Format(L.T(_currentLang, "NameSearchResult"), text, _nameFilter.Count, withConflicts));
        }

        // Searching does not unpick anything either; see the note by the type filter.
        AfterBulkSelectionChange();
    }
}
