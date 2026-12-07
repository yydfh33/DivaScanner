namespace DivaScanner.WinForms;

/// <summary>
/// Two mods publishing modules under one name leave the game's list saying the same thing twice.
/// This asks for a suffix to put on each side, and shows what every line will read as before
/// anything is written.
///
/// A suffix rather than a new name: the name is the author's and so are the translations -- a
/// module pack can give one module eight of them. And typed rather than taken from the mod folder,
/// because a folder's name is not always anything to do with the mod; the suggestion is only a
/// starting point.
/// </summary>
public sealed class TellApartForm : Form
{
    /// <summary>What the user settled on: mod, then language ("" for a key with no prefix).</summary>
    public Dictionary<string, IReadOnlyDictionary<string, string>> Suffixes { get; } = new();

    private readonly UiLanguage _lang;
    private readonly string _modsRoot, _modA, _modB;

    private readonly RadioButton _sameForAll = new() { AutoSize = true, Checked = true, Margin = new Padding(3, 3, 18, 3) };
    private readonly RadioButton _perLanguage = new() { AutoSize = true, Margin = new Padding(3) };
    private readonly Panel _inputs = new() { Dock = DockStyle.Fill, AutoScroll = true };
    private readonly TextBox _preview = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
        BackColor = SystemColors.Control, BorderStyle = BorderStyle.FixedSingle
    };
    private readonly Button _ok = new() { AutoSize = true, DialogResult = DialogResult.OK, Margin = new Padding(3) };
    private readonly Button _cancel = new() { AutoSize = true, DialogResult = DialogResult.Cancel, Margin = new Padding(3) };

    /// <summary>The lines each mod would rename, read once so typing does not go back to disk.</summary>
    private readonly Dictionary<string, List<RepairEngine.InGameModuleName>> _lines = new();

    /// <summary>The box for each (mod, language). The unified mode uses the "" language alone.</summary>
    private readonly Dictionary<(string Mod, string Language), TextBox> _boxes = new();

    /// <summary>What was last typed for each (mod, language), so switching modes does not lose it.</summary>
    private readonly Dictionary<(string Mod, string Language), string> _typed = new();

    private bool _filling;

    public TellApartForm(UiLanguage lang, string modsRoot, string modA, string modB)
    {
        _lang = lang;
        _modsRoot = modsRoot;
        _modA = modA;
        _modB = modB;

        foreach (var mod in new[] { modA, modB })
            _lines[mod] = RepairEngine.SharedModuleLines(modsRoot, mod, mod == modA ? modB : modA);

        // The suggestion is whatever one folder name has that the other does not. When the two
        // names have nothing to tell them apart, it is left blank rather than filled with
        // something arbitrary.
        _typed[(modA, "")] = Suggestion(modA, modB);
        _typed[(modB, "")] = Suggestion(modB, modA);

        Text = L.T(lang, "RelationTellApartTitle");
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(620, 460);
        ClientSize = new Size(760, 560);
        Font = SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont;

        Build();
        // For a screenshot of the other mode: DIVASCANNER_UI_TELLAPART=lang starts on it.
        if (Environment.GetEnvironmentVariable("DIVASCANNER_UI_TELLAPART") == "lang")
            _perLanguage.Checked = true;
        FillInputs();
        UpdatePreview();
    }

    /// <summary>
    /// A suffix to start from: the part of one mod's folder name the other's does not have, or
    /// the whole folder name when the two names have no common opening to strip. Only a
    /// suggestion -- a folder's name is not always anything to do with the mod, which is why it
    /// lands in an editable box with the result shown underneath rather than being written.
    /// </summary>
    private string Suggestion(string mine, string theirs)
    {
        int head = 0;
        while (head < mine.Length && head < theirs.Length
               && char.ToLowerInvariant(mine[head]) == char.ToLowerInvariant(theirs[head])) head++;
        var rest = mine[head..].Trim(' ', '-', '_', '(', ')', '[', ']', '.');
        if (rest.Length == 0 || rest.Length == mine.Length) rest = mine;

        // A suffix the name already carries adds nothing: Hatsune Miku V6's module is called
        // "Hatsune Miku V6", so suggesting that as its suffix would read "Hatsune Miku V6
        // (Hatsune Miku V6)". The side whose folder name is already in the module name is left
        // blank, which leaves the marking to the side that has something of its own to say.
        if (_lines[mine].All(l => l.Name.Contains(rest, StringComparison.OrdinalIgnoreCase)))
            return "";

        return "（" + rest + "）";
    }

    private void Build()
    {
        var intro = new Label
        {
            Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(2, 2, 2, 8),
            MaximumSize = new Size(ClientSize.Width - 24, 0),
            Text = string.Format(L.T(_lang, "TellApartIntro"),
                                 _lines[_modA].Select(l => l.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count())
        };

        _sameForAll.Text = L.T(_lang, "TellApartSameForAll");
        _perLanguage.Text = L.T(_lang, "TellApartPerLanguage");
        _sameForAll.CheckedChanged += (_, _) => { if (!_filling) { Remember(); FillInputs(); UpdatePreview(); } };

        var modes = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(0, 0, 0, 6) };
        modes.Controls.Add(_sameForAll);
        modes.Controls.Add(_perLanguage);

        var previewLabel = new Label { Dock = DockStyle.Top, AutoSize = true, Text = L.T(_lang, "TellApartPreview"), Padding = new Padding(2, 6, 2, 2) };

        _ok.Text = L.T(_lang, "TellApartApply");
        _cancel.Text = L.T(_lang, "DialogCancel");
        _ok.Click += (_, _) => Remember();
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Margin = new Padding(0)
        };
        buttons.Controls.Add(_cancel);
        buttons.Controls.Add(_ok);

        // A table rather than nested docks: every row's height is declared here, so no child can
        // size itself out of the window the way an AutoSize panel of docked children does.
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(12) };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 55F));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 45F));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var top = new Panel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        top.Controls.Add(modes);
        top.Controls.Add(intro);

        var middle = new Panel { Dock = DockStyle.Fill };
        middle.Controls.Add(_inputs);

        var lower = new Panel { Dock = DockStyle.Fill };
        lower.Controls.Add(_preview);
        lower.Controls.Add(previewLabel);

        layout.Controls.Add(top, 0, 0);
        layout.Controls.Add(new Label { Height = 1, Dock = DockStyle.Top, BorderStyle = BorderStyle.Fixed3D }, 0, 1);
        layout.Controls.Add(middle, 0, 2);
        layout.Controls.Add(lower, 0, 3);
        layout.Controls.Add(buttons, 0, 4);

        Controls.Add(layout);
        AcceptButton = _ok;
        CancelButton = _cancel;
    }

    /// <summary>Which languages this mod's shared lines are written in; "" for keys with no prefix.</summary>
    private List<string> LanguagesOf(string mod) =>
        _lines[mod].Select(l => l.Language).Distinct(StringComparer.Ordinal)
                   .OrderBy(l => l, StringComparer.Ordinal).ToList();

    /// <summary>Put what is on screen into <see cref="_typed"/> before the boxes are rebuilt.</summary>
    private void Remember()
    {
        foreach (var ((mod, language), box) in _boxes) _typed[(mod, language)] = box.Text;
    }

    private void FillInputs()
    {
        _filling = true;
        try
        {
            _inputs.Controls.Clear();
            _boxes.Clear();

            var rows = new TableLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2, Padding = new Padding(0, 4, 0, 4)
            };
            rows.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            rows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));

            foreach (var mod in new[] { _modA, _modB })
            {
                if (_lines[mod].Count == 0) continue;

                rows.Controls.Add(new Label
                {
                    Text = mod, AutoSize = true, Font = new Font(Font, FontStyle.Bold),
                    Margin = new Padding(0, 10, 8, 2)
                }, 0, rows.RowCount);
                rows.Controls.Add(new Label { Text = "", AutoSize = true }, 1, rows.RowCount);
                rows.RowCount++;

                if (_sameForAll.Checked)
                {
                    AddBox(rows, mod, "", L.T(_lang, "TellApartSuffixLabel"));
                }
                else
                {
                    foreach (var language in LanguagesOf(mod))
                        AddBox(rows, mod, language,
                               language.Length == 0 ? L.T(_lang, "TellApartNoLanguage") : language);
                }
            }

            _inputs.Controls.Add(rows);
        }
        finally { _filling = false; }
    }

    private void AddBox(TableLayoutPanel rows, string mod, string language, string label)
    {
        // Switching to per-language starts from whatever the shared box held, so the work of
        // typing it once is not thrown away by changing your mind about the mode.
        if (!_typed.TryGetValue((mod, language), out var start))
            start = _typed.TryGetValue((mod, ""), out var shared) ? shared : "";

        var box = new TextBox { Text = start, Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 2) };
        box.TextChanged += (_, _) => { if (!_filling) UpdatePreview(); };

        rows.Controls.Add(new Label
        {
            Text = label, AutoSize = true, TextAlign = ContentAlignment.MiddleLeft,
            Margin = new Padding(16, 6, 8, 2)
        }, 0, rows.RowCount);
        rows.Controls.Add(box, 1, rows.RowCount);
        rows.RowCount++;
        _boxes[(mod, language)] = box;
    }

    private string SuffixFor(string mod, string language)
    {
        if (_boxes.TryGetValue((mod, language), out var exact)) return exact.Text;
        return _boxes.TryGetValue((mod, ""), out var shared) ? shared.Text : "";
    }

    private void UpdatePreview()
    {
        var lines = new List<string>();
        var any = false;

        foreach (var mod in new[] { _modA, _modB })
        {
            foreach (var entry in _lines[mod].OrderBy(l => l.Id).ThenBy(l => l.Language, StringComparer.Ordinal))
            {
                var suffix = SuffixFor(mod, entry.Language);
                var became = string.IsNullOrWhiteSpace(suffix) ? entry.Name : entry.Name + suffix;
                if (became != entry.Name) any = true;

                var key = entry.Language.Length > 0 ? $"{entry.Language}.module.{entry.Id}" : $"module.{entry.Id}";
                lines.Add($"{mod}    {key} = \"{became}\"");
            }
        }

        _preview.Lines = lines.ToArray();
        _ok.Enabled = any;
    }

    /// <summary>Hand back what was typed, dropping the sides and languages left blank.</summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (DialogResult != DialogResult.OK) return;

        Suffixes.Clear();
        foreach (var mod in new[] { _modA, _modB })
        {
            var byLanguage = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var ((owner, language), box) in _boxes)
            {
                if (!string.Equals(owner, mod, StringComparison.Ordinal)) continue;
                if (string.IsNullOrWhiteSpace(box.Text)) continue;
                byLanguage[language] = box.Text;
            }
            if (byLanguage.Count > 0) Suffixes[mod] = byLanguage;
        }
    }
}
