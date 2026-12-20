using System.Diagnostics;

namespace NfsMonitor;

/// <summary>
/// WinForms front-end: pick a game executable and a monitor, create a desktop
/// shortcut that launches nfs-monitor with those arguments. Launching games
/// always happens through the created shortcuts, not from here.
/// </summary>
internal sealed class MainForm : Form
{
    private sealed class MonitorItem
    {
        public required Program.Display Display { get; init; }
        public required string Tag { get; init; }
        public required string Position { get; init; }
        public override string ToString() =>
            $"{Tag} — {Display.Width}x{Display.Height}, {Position}{(Display.IsPrimary ? " (current primary)" : "")}";
    }

    private readonly ComboBox _monitors = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _gamePath = new();
    private readonly TextBox _lnkName = new();
    private readonly Button _save = new() { Text = "Create shortcut on desktop" };
    private readonly Label _status = new() { AutoEllipsis = true, ForeColor = SystemColors.GrayText };
    private bool _nameEditedManually;
    private bool _updatingName;

    public MainForm()
    {
        Text = "nfs-monitor — game launcher";
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(580, 240);

        var lblGame = new Label { Text = "Game &executable:", AutoSize = true, Location = new Point(12, 15) };
        _gamePath.SetBounds(12, 35, 458, 23);
        _gamePath.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        var browse = new Button { Text = "&Browse…", Location = new Point(478, 33), Width = 90 };
        browse.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        browse.Click += (_, _) => BrowseForGame();

        var lblMonitor = new Label { Text = "&Monitor for this game:", AutoSize = true, Location = new Point(12, 70) };
        _monitors.SetBounds(12, 90, 556, 23);
        _monitors.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _monitors.SelectedIndexChanged += (_, _) => RefreshDefaultName();

        var lblName = new Label { Text = "Shortcut &name:", AutoSize = true, Location = new Point(12, 125) };
        _lnkName.SetBounds(12, 145, 556, 23);
        _lnkName.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _lnkName.TextChanged += (_, _) =>
        {
            if (!_updatingName)
                _nameEditedManually = true;
        };

        _save.SetBounds(12, 180, 200, 30);
        _save.Click += (_, _) => CreateShortcut();
        _status.SetBounds(225, 188, 343, 20);
        _status.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

        Controls.AddRange(new Control[] { lblGame, _gamePath, browse, lblMonitor, _monitors, lblName, _lnkName, _save, _status });

        LoadMonitors();
        var cfg = Program.LoadConfig();
        if (File.Exists(cfg.GamePath))
            _gamePath.Text = cfg.GamePath;
        _gamePath.TextChanged += (_, _) => RefreshDefaultName();
        RefreshDefaultName();
    }

    private void LoadMonitors()
    {
        var displays = Program.EnumerateDisplays().OrderBy(d => d.X).ToList();
        for (int i = 0; i < displays.Count; i++)
        {
            var d = displays[i];
            var position = displays.Count == 1 ? "only display"
                : i == 0 ? "leftmost"
                : i == displays.Count - 1 ? "rightmost"
                : displays.Count == 3 && i == 1 ? "middle"
                : $"X={d.X}";
            _monitors.Items.Add(new MonitorItem { Display = d, Tag = Program.MonitorTag(d), Position = position });
        }

        // Preselect whatever the config selector resolves to. An unresolvable or
        // ambiguous selector (e.g. identical monitors) is not guessed - the monitor
        // list stays unselected so the user picks the exact display manually.
        var cfg = Program.LoadConfig();
        Program.Display? selected;
        try
        {
            selected = Program.SelectMonitor(displays, cfg.Monitor);
        }
        catch (InvalidOperationException ex)
        {
            ShowStatus(ex.Message, error: true);
            return;
        }
        var idx = displays.FindIndex(d => selected != null && d.MonitorId == selected.MonitorId);
        if (idx >= 0)
            _monitors.SelectedIndex = idx;
    }

    private void BrowseForGame()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Select game executable",
            Filter = "Executable (*.exe)|*.exe|All files (*.*)|*.*",
        };
        var dir = Path.GetDirectoryName(_gamePath.Text.Trim());
        if (Directory.Exists(dir))
            dlg.InitialDirectory = dir;
        if (dlg.ShowDialog(this) == DialogResult.OK)
            _gamePath.Text = dlg.FileName;
    }

    private string DefaultName()
    {
        var game = _gamePath.Text.Trim();
        var tag = (_monitors.SelectedItem as MonitorItem)?.Tag;
        if (game.Length == 0 || tag == null)
            return string.Empty;
        return $"{Path.GetFileNameWithoutExtension(game)} — {tag}";
    }

    /// <summary>Keep the shortcut name in sync with the inputs unless the user edited it.</summary>
    private void RefreshDefaultName()
    {
        if (_nameEditedManually || string.IsNullOrEmpty(DefaultName()))
            return;
        _updatingName = true;
        _lnkName.Text = DefaultName();
        _updatingName = false;
    }

    private void CreateShortcut()
    {
        var game = _gamePath.Text.Trim();
        if (game.Length == 0 || !File.Exists(game))
        {
            ShowStatus($"Game executable not found: {game}", error: true);
            return;
        }
        if (_monitors.SelectedItem is not MonitorItem item)
        {
            ShowStatus("Select a monitor.", error: true);
            return;
        }
        var name = _lnkName.Text.Trim();
        if (name.Length == 0)
        {
            ShowStatus("Enter a shortcut name.", error: true);
            return;
        }
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            ShowStatus("Shortcut name contains characters not allowed in file names.", error: true);
            return;
        }

        var lnkPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), name + ".lnk");
        if (File.Exists(lnkPath) &&
            MessageBox.Show(this, $"'{name}.lnk' already exists on the desktop.\nOverwrite it?",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
        {
            return;
        }

        try
        {
            Program.CreateDesktopShortcut(game, Program.MonitorSelector(item.Display), name);
            ShowStatus($"Created: {lnkPath}", error: false);
        }
        catch (Exception ex)
        {
            ShowStatus(ex.Message, error: true);
        }
    }

    private void ShowStatus(string message, bool error)
    {
        _status.Text = message;
        _status.ForeColor = error ? Color.Firebrick : Color.Green;
    }
}
