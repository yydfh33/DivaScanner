namespace DivaScanner.WinForms;

[Obsolete("Replaced by TreeView inline buttons in MainForm. Will be removed in a future release.")]
public sealed class ConflictResolveDialog : Form
{
    private readonly ListBox _list = new() { Dock = DockStyle.Fill };
    private readonly Button _ok = new() { Text = "修复选中项", Dock = DockStyle.Bottom, Height = 36 };
    private readonly Button _cancel = new() { Text = "取消", Dock = DockStyle.Bottom, Height = 36 };
    private readonly List<ConflictParty> _parties = new();

    public ConflictParty? SelectedParty { get; private set; }

    public ConflictResolveDialog(ConflictItem item)
    {
        Text = $"修复冲突: {item.Type} #{item.Id}";
        Width = 640;
        Height = 420;

        _parties = item.Parties.ToList();
        foreach (var p in _parties)
            _list.Items.Add($"{p.ModName} | {p.RelativePath}");

        Controls.Add(_list);
        Controls.Add(_cancel);
        Controls.Add(_ok);

        _ok.Click += (_, _) =>
        {
            if (_list.SelectedIndex < 0)
            {
                MessageBox.Show(this, "请先选择要修复的 Mod。");
                return;
            }
            SelectedParty = _parties[_list.SelectedIndex];
            DialogResult = DialogResult.OK;
            Close();
        };
        _cancel.Click += (_, _) =>
        {
            DialogResult = DialogResult.Cancel;
            Close();
        };
    }
}
