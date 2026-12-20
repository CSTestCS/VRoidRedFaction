using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using VRoidMasonSwap.Core.Install;
using VRoidMasonSwap.Core.Mesh;
using VRoidMasonSwap.Core.Retarget;
using VRoidMasonSwap.Core.Vrm;

namespace VRoidMasonSwap;

public sealed class MainForm : Form
{
    private readonly TextBox _gameBox = new() { Dock = DockStyle.Fill };
    private readonly TextBox _vrmBox = new() { Dock = DockStyle.Fill };
    private readonly Label _avatarInfo = new() { Dock = DockStyle.Fill, AutoSize = false, Height = 64, Text = "Choose a .vrm file (export it from VRoid Studio: Camera/Exporter → Export → VRM).", ForeColor = SystemColors.GrayText };
    private readonly RadioButton _keepProportions = new() { Text = "Keep the avatar's own proportions (recommended)", AutoSize = true, Checked = true };
    private readonly RadioButton _fitMason = new() { Text = "Fit the avatar onto Mason's skeleton (use if animations look wrong)", AutoSize = true };
    private readonly ComboBox _detail = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    private readonly NumericUpDown _height = new() { Minimum = 70, Maximum = 130, Value = 100, Width = 70, DecimalPlaces = 0 };
    private readonly Button _previewButton = new() { Text = "Preview", AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
    private readonly Button _installButton = new() { Text = "Install avatar into the game", AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
    private readonly Button _restoreButton = new() { Text = "Restore original Mason", AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
    private readonly PictureBox _preview = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.FromArgb(30, 24, 24) };
    private readonly TextBox _log = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Font = new Font(FontFamily.GenericMonospace, 8.5f), BackColor = SystemColors.Window };
    private readonly ProgressBar _progress = new() { Dock = DockStyle.Bottom, Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 0, Height = 6 };
    private readonly Label _status = new() { Dock = DockStyle.Bottom, Height = 22, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(6, 0, 0, 0) };

    private static readonly (string label, int vertices)[] DetailLevels =
    {
        ("Low (5,000 vertices, safest)", 5000),
        ("Balanced (9,000 vertices)", 9000),
        ("High (15,000 vertices)", 15000),
        ("Maximum (30,000 vertices, may not load)", 30000),
    };

    private readonly string _appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VRoidMasonSwap");
    private readonly StringWriter _logText = new();
    private bool _busy;

    // last build, reused by Install when nothing changed since the preview
    private BuildResult? _lastBuild;
    private string _lastBuildKey = "";

    public MainForm()
    {
        Text = "VRoid Mason Swap — Red Faction Guerrilla Re-Mars-tered";
        Width = 1100;
        Height = 760;
        MinimumSize = new Size(900, 620);
        StartPosition = FormStartPosition.CenterScreen;
        AllowDrop = true;
        Font = new Font("Segoe UI", 9f);
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        foreach (var (label, _) in DetailLevels) _detail.Items.Add(label);
        _detail.SelectedIndex = 1;

        BuildLayout();
        LoadSettings();

        DragEnter += (_, e) => e.Effect = DroppedVrm(e) != null ? DragDropEffects.Copy : DragDropEffects.None;
        DragDrop += (_, e) => { if (DroppedVrm(e) is { } f) SetVrm(f); };
        _previewButton.Click += async (_, _) => await RunBuild(install: false);
        _installButton.Click += async (_, _) => await RunBuild(install: true);
        _restoreButton.Click += async (_, _) => await RunRestore();
        FormClosing += (_, e) =>
        {
            if (_busy) { e.Cancel = true; MessageBox.Show(this, "Please wait until the current step has finished.", Text); return; }
            SaveSettings();
        };
        Shown += (_, _) => { UpdateInstalledStatus(); if (string.IsNullOrWhiteSpace(_gameBox.Text)) AutoDetectGame(); };
    }

    // ------------------------------------------------------------------ layout

    private void BuildLayout()
    {
        var left = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(10), AutoScroll = true };
        left.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        left.Controls.Add(Header("1. Game folder"));
        left.Controls.Add(Row(_gameBox, Btn("Browse...", BrowseGame), Btn("Find automatically", AutoDetectGame)));
        left.Controls.Add(Header("2. VRoid avatar (.vrm)"));
        left.Controls.Add(Row(_vrmBox, Btn("Browse...", BrowseVrm)));
        left.Controls.Add(_avatarInfo);
        left.Controls.Add(Header("3. Options"));
        var opts = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Dock = DockStyle.Fill };
        opts.Controls.Add(_keepProportions);
        opts.Controls.Add(_fitMason);
        var detailRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        detailRow.Controls.Add(new Label { Text = "Detail:", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        detailRow.Controls.Add(_detail);
        opts.Controls.Add(detailRow);
        var heightRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        heightRow.Controls.Add(new Label { Text = "Height (% of Mason's height):", AutoSize = true, Padding = new Padding(0, 6, 4, 0) });
        heightRow.Controls.Add(_height);
        opts.Controls.Add(heightRow);
        left.Controls.Add(opts);
        left.Controls.Add(Header("4. Install"));
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.Add(_previewButton);
        buttons.Controls.Add(_installButton);
        buttons.Controls.Add(_restoreButton);
        left.Controls.Add(buttons);
        left.Controls.Add(new Label
        {
            AutoSize = true, MaximumSize = new Size(430, 0), ForeColor = SystemColors.GrayText, Padding = new Padding(0, 6, 0, 0),
            Text = "Close the game before installing. The original files are backed up inside the game's data folder and " +
                   "\"Restore original Mason\" puts them back. Steam's \"Verify integrity of game files\" also undoes the mod.",
        });
        left.Controls.Add(new Label { Text = "Log", AutoSize = true, Font = new Font(Font, FontStyle.Bold), Padding = new Padding(0, 8, 0, 2) });
        left.RowStyles.Clear();
        for (var i = 0; i < left.Controls.Count; i++) left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var logHost = new Panel { Dock = DockStyle.Fill, Height = 180 };
        logHost.Controls.Add(_log);
        left.Controls.Add(logHost);
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var split = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1 };
        split.Panel1.Controls.Add(left);
        var previewPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(6) };
        previewPanel.Controls.Add(_preview);
        previewPanel.Controls.Add(new Label { Text = "Preview (front and side, with the skeleton the game will animate)", Dock = DockStyle.Top, Height = 22 });
        split.Panel2.Controls.Add(previewPanel);

        Controls.Add(split);
        Controls.Add(_progress);
        Controls.Add(_status);
        Load += (_, _) => { try { split.SplitterDistance = 470; } catch { } };
    }

    private Label Header(string text) => new()
    {
        Text = text, AutoSize = true, Font = new Font(Font.FontFamily, 10.5f, FontStyle.Bold), Padding = new Padding(0, 10, 0, 4),
    };

    private static Button Btn(string text, Action onClick)
    {
        var b = new Button { Text = text, AutoSize = true };
        b.Click += (_, _) => onClick();
        return b;
    }

    private static Control Row(Control fill, params Control[] right)
    {
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1 + right.Length, AutoSize = true, Margin = new Padding(0) };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var _ in right) t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        t.Controls.Add(fill, 0, 0);
        for (var i = 0; i < right.Length; i++) t.Controls.Add(right[i], i + 1, 0);
        return t;
    }

    // ------------------------------------------------------------------ inputs

    private void BrowseGame()
    {
        using var d = new FolderBrowserDialog { Description = "Select the Red Faction Guerrilla Re-Mars-tered folder (it contains rfg.exe)", UseDescriptionForTitle = true };
        if (Directory.Exists(_gameBox.Text)) d.SelectedPath = _gameBox.Text;
        if (d.ShowDialog(this) != DialogResult.OK) return;
        var path = d.SelectedPath;
        // Accept the data folder or rfg.exe's folder.
        if (!GameFolder.IsGameFolder(path) && GameFolder.IsGameFolder(Path.GetDirectoryName(path))) path = Path.GetDirectoryName(path)!;
        _gameBox.Text = path;
        if (!GameFolder.IsGameFolder(path))
            MessageBox.Show(this, "That folder does not contain rfg.exe and a data folder. Pick the folder Steam installed the game into " +
                                  "(Steam → right-click the game → Manage → Browse local files).", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        UpdateInstalledStatus();
    }

    private void AutoDetectGame()
    {
        var found = GameFolder.AutoDetect();
        if (found != null)
        {
            _gameBox.Text = found;
            Log($"Found the game at {found}");
        }
        else Log("Could not find the game automatically. Use Browse... to pick the folder that contains rfg.exe.");
        UpdateInstalledStatus();
    }

    private void BrowseVrm()
    {
        using var d = new OpenFileDialog { Filter = "VRM avatar (*.vrm)|*.vrm|All files (*.*)|*.*", Title = "Choose your VRoid avatar" };
        if (File.Exists(_vrmBox.Text)) d.InitialDirectory = Path.GetDirectoryName(_vrmBox.Text);
        if (d.ShowDialog(this) == DialogResult.OK) SetVrm(d.FileName);
    }

    private static string? DroppedVrm(DragEventArgs e) =>
        e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files && files[0].EndsWith(".vrm", StringComparison.OrdinalIgnoreCase) ? files[0] : null;

    private async void SetVrm(string path)
    {
        _vrmBox.Text = path;
        _avatarInfo.ForeColor = SystemColors.ControlText;
        _avatarInfo.Text = "Reading avatar...";
        try
        {
            var vrm = await Task.Run(() => VrmModel.Load(path));
            var title = string.IsNullOrWhiteSpace(vrm.Title) ? Path.GetFileNameWithoutExtension(path) : vrm.Title;
            var lines = new List<string> { $"{title}{(string.IsNullOrWhiteSpace(vrm.Author) ? "" : " by " + vrm.Author)} — VRM {(vrm.SpecVersion == 0 ? "0.x" : "1.0")}, {vrm.VertexCount:N0} vertices, {vrm.Materials.Count} materials" };
            lines.AddRange(vrm.LicenseNotes.Take(3));
            _avatarInfo.Text = string.Join(Environment.NewLine, lines);
            if (vrm.LicenseNotes.Count > 0) Log("Avatar license: " + string.Join("; ", vrm.LicenseNotes) + " — make sure it allows this use.");
        }
        catch (Exception ex)
        {
            _avatarInfo.ForeColor = Color.Firebrick;
            _avatarInfo.Text = "This file could not be read as a VRM avatar: " + ex.Message;
        }
    }

    private SwapOptions Options() => new()
    {
        Proportions = _keepProportions.Checked ? ProportionMode.KeepAvatarProportions : ProportionMode.MatchMasonSkeleton,
        HeightScale = (float)_height.Value / 100f,
        MaxVertices = DetailLevels[Math.Max(0, _detail.SelectedIndex)].vertices,
    };

    private string BuildKey()
    {
        var o = Options();
        var stamp = File.Exists(_vrmBox.Text) ? File.GetLastWriteTimeUtc(_vrmBox.Text).Ticks : 0;
        return $"{_gameBox.Text}|{_vrmBox.Text}|{stamp}|{o.Proportions}|{o.HeightScale}|{o.MaxVertices}";
    }

    // ------------------------------------------------------------------ actions

    private async Task RunBuild(bool install)
    {
        if (_busy) return;
        if (!GameFolder.IsGameFolder(_gameBox.Text)) { MessageBox.Show(this, "Choose the game folder first (step 1).", Text, MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        if (!File.Exists(_vrmBox.Text)) { MessageBox.Show(this, "Choose a .vrm avatar first (step 2).", Text, MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        if (install && GameIsRunning())
        {
            MessageBox.Show(this, "Red Faction Guerrilla is running. Close the game, then click Install again.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var key = BuildKey();
        var options = Options();
        _previewSize = _preview.ClientSize;
        var gamePath = _gameBox.Text;
        var vrmPath = _vrmBox.Text;
        SaveSettings();
        await Busy(install ? "Installing avatar..." : "Building preview...", () =>
        {
            BuildResult result;
            if (install && _lastBuild != null && _lastBuildKey == key) result = _lastBuild;
            else
            {
                var game = new GameFolder(gamePath);
                Log("Loading avatar...");
                var vrm = VrmModel.Load(vrmPath);
                var swap = new MasonSwap(game, Log);
                swap.Analyze();
                result = swap.Build(vrm, options);
                _lastBuild = result;
                _lastBuildKey = key;
            }
            ShowPreview(result.Preview);
            if (!install)
            {
                Log("Preview ready. Click \"Install avatar into the game\" to apply it.");
                return;
            }
            new MasonSwap(new GameFolder(gamePath), Log).Install(result);
            _lastBuild = null; // the originals are now in the backup; always rebuild from them next time
            Log($"Done! {result.AvatarName} replaces Mason. Start the game from Steam as usual.");
            BeginInvoke(() => MessageBox.Show(this, $"{result.AvatarName} is installed.\n\nStart the game from Steam as usual. To undo, click \"Restore original Mason\".",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Information));
        });
        UpdateInstalledStatus();
    }

    private async Task RunRestore()
    {
        if (_busy) return;
        if (!GameFolder.IsGameFolder(_gameBox.Text)) { MessageBox.Show(this, "Choose the game folder first (step 1).", Text); return; }
        if (GameIsRunning()) { MessageBox.Show(this, "Close the game first.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
        var gamePath = _gameBox.Text;
        await Busy("Restoring original Mason...", () =>
        {
            new GameFolder(gamePath).Restore(Log);
            _lastBuild = null;
        });
        UpdateInstalledStatus();
    }

    private async Task Busy(string what, Action work)
    {
        _busy = true;
        SetEnabled(false);
        _progress.MarqueeAnimationSpeed = 30;
        _status.Text = what;
        Log("");
        Log("== " + what);
        try
        {
            await Task.Run(work);
        }
        catch (UnauthorizedAccessException ex)
        {
            Log("ERROR: " + ex.Message);
            MessageBox.Show(this, "Windows did not allow writing to the game folder.\n\nClose the game and Steam, or right-click VRoidMasonSwap.exe and choose \"Run as administrator\".\n\n" + ex.Message,
                Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        catch (IOException ex) when (ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021))
        {
            Log("ERROR: " + ex.Message);
            MessageBox.Show(this, "A game file is in use. Close the game (and any modding tools), then try again.\n\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        catch (Exception ex)
        {
            Log("ERROR: " + ex.Message);
            Log(ex.ToString());
            MessageBox.Show(this, ex.Message + "\n\nNothing in the game was changed unless the log says \"Writing ...\". The full log is saved in " + LogPath, Text,
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _busy = false;
            SetEnabled(true);
            _progress.MarqueeAnimationSpeed = 0;
            _status.Text = "";
            SaveLog();
        }
    }

    private void SetEnabled(bool on)
    {
        foreach (var c in new Control[] { _previewButton, _installButton, _restoreButton, _gameBox, _vrmBox, _keepProportions, _fitMason, _detail, _height })
            c.Enabled = on;
    }

    private static bool GameIsRunning()
    {
        try { return Process.GetProcessesByName("rfg").Length > 0; } catch { return false; }
    }

    private void UpdateInstalledStatus()
    {
        try
        {
            if (!GameFolder.IsGameFolder(_gameBox.Text)) { _status.Text = "Game folder not set."; return; }
            var g = new GameFolder(_gameBox.Text);
            _status.Text = g.IsInstalled ? $"Installed: {g.InstalledAvatar} replaces Mason." : "The original Mason is installed.";
            _restoreButton.Enabled = g.IsInstalled && !_busy;
        }
        catch { }
    }

    private Size _previewSize = new(800, 600);

    private void ShowPreview(PreviewData data)
    {
        var size = _previewSize;
        int w = Math.Max(400, size.Width), h = Math.Max(300, size.Height);
        var img = PreviewRenderer.Render(data, w, h);
        var bmp = new Bitmap(img.Width, img.Height, PixelFormat.Format32bppArgb);
        var bd = bmp.LockBits(new Rectangle(0, 0, img.Width, img.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        var bgra = new byte[img.Pixels.Length];
        for (var i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = img.Pixels[i + 2];
            bgra[i + 1] = img.Pixels[i + 1];
            bgra[i + 2] = img.Pixels[i];
            bgra[i + 3] = 255;
        }
        for (var y = 0; y < img.Height; y++) Marshal.Copy(bgra, y * img.Width * 4, bd.Scan0 + y * bd.Stride, img.Width * 4);
        bmp.UnlockBits(bd);
        BeginInvoke(() =>
        {
            var old = _preview.Image;
            _preview.Image = bmp;
            old?.Dispose();
        });
    }

    // ------------------------------------------------------------------ log & settings

    private string LogPath => Path.Combine(_appData, "last_log.txt");

    private void Log(string line)
    {
        lock (_logText) _logText.WriteLine(line);
        if (IsHandleCreated && InvokeRequired) { BeginInvoke(() => AppendLog(line)); return; }
        AppendLog(line);
    }

    private void AppendLog(string line) => _log.AppendText(line + Environment.NewLine);

    private void SaveLog()
    {
        try
        {
            Directory.CreateDirectory(_appData);
            lock (_logText) File.WriteAllText(LogPath, _logText.ToString());
        }
        catch { }
    }

    private sealed class Settings
    {
        public string Game { get; set; } = "";
        public string Vrm { get; set; } = "";
        public bool FitMason { get; set; }
        public int Detail { get; set; } = 1;
        public int Height { get; set; } = 100;
    }

    private void LoadSettings()
    {
        try
        {
            var path = Path.Combine(_appData, "settings.json");
            if (!File.Exists(path)) return;
            var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path));
            if (s == null) return;
            _gameBox.Text = s.Game;
            _fitMason.Checked = s.FitMason;
            _keepProportions.Checked = !s.FitMason;
            _detail.SelectedIndex = Math.Clamp(s.Detail, 0, DetailLevels.Length - 1);
            _height.Value = Math.Clamp(s.Height, (int)_height.Minimum, (int)_height.Maximum);
            if (File.Exists(s.Vrm)) SetVrm(s.Vrm);
        }
        catch { }
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(_appData);
            var s = new Settings { Game = _gameBox.Text, Vrm = _vrmBox.Text, FitMason = _fitMason.Checked, Detail = _detail.SelectedIndex, Height = (int)_height.Value };
            File.WriteAllText(Path.Combine(_appData, "settings.json"), JsonSerializer.Serialize(s));
        }
        catch { }
    }
}
