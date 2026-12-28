using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace VideoRepair.Gui;

internal sealed partial class MainForm : Form
{
    private const string AppName = "OpenVideoRepair";
    private const string Version = "0.1.0-beta";
    private const string NotSelected = "<not yet selected>";
    private const int MaxLogLines = 400;
    private const string MovieFilter = "Movies|*.mp4;*.mov;*.m4v;*.3gp;*.m2v;*.mkv|All files|*.*";

    private static readonly Color Back = Color.FromArgb(0xf4, 0xf1, 0xea);
    private static readonly Color Accent = Color.FromArgb(0x1f, 0x6f, 0x8b);
    private static readonly Color MenuBack = Color.FromArgb(0x23, 0x34, 0x3d);
    private static readonly Color MenuButton = Color.FromArgb(0x2f, 0x4a, 0x56);
    private static readonly Regex ProgressLine = new(@"progress ofs=.*?-\s*([0-9.]+)%");

    private sealed record Clip(string Path)
    {
        public override string ToString() => System.IO.Path.GetFileName(Path);
    }

    // Worker threads only enqueue / store; the UI timer is the single place that touches controls.
    private sealed class Sink<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private readonly ConcurrentQueue<Action> _events = new();
    private readonly ConcurrentQueue<string> _lines = new();
    private volatile int _percent = -1;
    private readonly System.Windows.Forms.Timer _pump = new() { Interval = 80 };

    private CancellationTokenSource? _cts;
    private bool _closeRequested;
    private string _input = "", _reference = "", _outputDir = "", _reportPath = "", _fileCounter = "";

    private readonly Dictionary<string, (Control Page, Button? Menu)> _pages = [];
    private readonly Label _inputLabel = PathLabel(NotSelected), _refLabel = PathLabel(NotSelected),
        _outLabel = PathLabel("<output folder>"), _status = Hint("Waiting for user to start scan."), _info = Hint("");
    private readonly Button _scan = Btn("Scan"), _stop = Btn("Stop"), _batchStop = Btn("Stop"), _preview = Btn("Preview"),
        _report = Btn("Open report"), _chooseInput = Btn("Choose movie..."), _chooseRef = Btn("Choose reference..."),
        _chooseOut = Btn("Change output folder..."), _batchAdd = Btn("Add movies..."), _batchRemove = Btn("Remove selected"),
        _batchStart = Btn("Start batch");
    private readonly ListBox _clips = new() { Dock = DockStyle.Fill, IntegralHeight = false, AccessibleName = "Repaired movie clips" };
    private readonly ListBox _batch = new()
    {
        Dock = DockStyle.Fill, IntegralHeight = false, SelectionMode = SelectionMode.MultiExtended,
        HorizontalScrollbar = true, AccessibleName = "Batch files",
    };
    private readonly ProgressBar _progress = new() { Dock = DockStyle.Fill, Height = 18 };
    private readonly TextBox _log = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, WordWrap = false, ScrollBars = ScrollBars.Both,
        Height = 140, Font = new Font("Consolas", 9f), BackColor = Color.FromArgb(0x1b, 0x23, 0x28),
        ForeColor = Color.FromArgb(0xd6, 0xee, 0xf7), MaxLength = 0, AccessibleName = "Log",
    };

    private readonly NumericUpDown _start = new() { Minimum = 0, Maximum = 100, Value = 0, Width = 90 };
    private readonly NumericUpDown _stopAt = new() { Minimum = 0, Maximum = 100, Value = 100, Width = 90 };
    private readonly ComboBox _fps = Combo(ComboBoxStyle.DropDown, 120, ["Auto", "29.97", "24"], "Auto");
    private readonly ComboBox _profile = Combo(ComboBoxStyle.DropDownList, 220, [.. RepairJob.Profiles.Keys], "automatic");
    private readonly ComboBox _params = Combo(ComboBoxStyle.DropDown, 260, RepairJob.CustomPresets, "");
    private readonly CheckBox _logging = new() { Checked = true, AutoSize = true };
    private readonly CheckBox _reencode = new() { AutoSize = true };
    private readonly ComboBox _encodePreset = Combo(ComboBoxStyle.DropDownList, 200, [.. RepairJob.EncodePresets.Keys], "MP4 (same quality)");
    private readonly ComboBox _previewApp = Combo(ComboBoxStyle.DropDownList, 160, ["System player", "mplayer"], "System player");
    private readonly CheckBox _deleteEmpty = new() { AutoSize = true };

    public MainForm()
    {
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = $"{AppName} {Version}";
        Font = new Font("Segoe UI", 10f);
        BackColor = Back;
        ClientSize = new Size(1024, 660);
        MinimumSize = new Size(960, 640);
        StartPosition = FormStartPosition.CenterScreen;

        var main = new Panel { Dock = DockStyle.Fill };
        AddPage(main, "repair", BuildRepairPage());
        AddPage(main, "batch", BuildBatchPage());
        AddPage(main, "options", BuildOptionsPage());

        var footer = Stack(3);
        footer.Dock = DockStyle.Bottom;
        footer.AutoSize = true;
        footer.Padding = new Padding(18, 4, 18, 12);
        footer.Controls.Add(_progress);
        footer.Controls.Add(_status);
        footer.Controls.Add(_log);
        main.Controls.Add(footer);

        // Docking runs from the last added control to the first: the Fill panel goes in first.
        Controls.Add(main);
        Controls.Add(BuildMenu());

        _scan.Font = _batchStart.Font = new Font("Segoe UI Semibold", 11f);
        _scan.Padding = new Padding(30, 2, 30, 2);
        SetRunning(false);
        ShowPage("repair");

        _chooseInput.Click += (_, _) => ChooseInput();
        _chooseRef.Click += (_, _) => ChooseReference();
        _chooseOut.Click += (_, _) => ChooseOutputDir();
        _scan.Click += async (_, _) => await ScanAsync();
        _batchStart.Click += async (_, _) => await StartBatchAsync();
        _stop.Click += (_, _) => RequestStop();
        _batchStop.Click += (_, _) => RequestStop();
        _preview.Click += (_, _) => Preview();
        _report.Click += (_, _) => OpenReport();
        _batchAdd.Click += (_, _) => BatchAdd();
        _batchRemove.Click += (_, _) => BatchRemove();
        _clips.SelectedIndexChanged += (_, _) => _preview.Enabled = _clips.SelectedItem is not null;
        _clips.DoubleClick += (_, _) => Preview();
        _pump.Tick += (_, _) => Drain();

        ResumeLayout(false);
        PerformLayout();
    }

    // ------------------------------------------------------------------ layout

    private static Button Btn(string text) => new()
    {
        Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(90, 34),
        Padding = new Padding(8, 2, 8, 2), UseVisualStyleBackColor = true,
    };

    private static Label Hint(string text) => new()
    {
        Text = text, AutoSize = true, UseMnemonic = false, ForeColor = Color.FromArgb(0x55, 0x55, 0x55),
        Font = new Font("Segoe UI", 9f), Margin = new Padding(3, 4, 3, 4),
    };

    private static Label Title(string text) => new() { Text = text, AutoSize = true, Font = new Font("Segoe UI Semibold", 16f) };

    private static Label PathLabel(string text) => new()
    {
        Text = text, Dock = DockStyle.Fill, AutoSize = false, AutoEllipsis = true, UseMnemonic = false,
        TextAlign = ContentAlignment.MiddleLeft, ForeColor = Accent,
    };

    private static Label RowLabel(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left };

    private static ComboBox Combo(ComboBoxStyle style, int width, string[] items, string selected)
    {
        var c = new ComboBox { DropDownStyle = style, Width = width };
        c.Items.AddRange(items);
        c.Text = selected;
        if (style == ComboBoxStyle.DropDownList) c.SelectedItem = selected;
        return c;
    }

    private static TableLayoutPanel Stack(int rows)
    {
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = rows };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return t;
    }

    private static TableLayoutPanel Page(params (Control Control, bool Fill)[] rows)
    {
        var t = Stack(rows.Length);
        t.Padding = new Padding(18, 12, 18, 0);
        foreach (var (control, fill) in rows)
        {
            t.RowStyles.Add(fill ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
            t.Controls.Add(control);
        }
        return t;
    }

    private static FlowLayoutPanel Flow(params Control[] controls)
    {
        var p = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false, Margin = new Padding(0) };
        p.Controls.AddRange(controls);
        return p;
    }

    private static TableLayoutPanel LeftRight(Control[] left, Control[] right)
    {
        var t = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 2, Margin = new Padding(0, 8, 0, 4) };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        t.Controls.Add(Flow(left), 0, 0);
        var r = Flow(right);
        r.Dock = DockStyle.None;
        t.Controls.Add(r, 1, 0);
        return t;
    }

    private Panel BuildMenu()
    {
        var menu = new Panel { Dock = DockStyle.Left, Width = 190, BackColor = MenuBack, Padding = new Padding(14, 20, 14, 8) };

        Label Caption(string text, Font font, Color color, DockStyle dock, int height) => new()
        {
            Text = text, Font = font, ForeColor = color, Dock = dock, Height = height, TextAlign = ContentAlignment.MiddleCenter,
        };
        Button MenuItem(string text, Color color, DockStyle dock)
        {
            var b = new Button
            {
                Text = text, Dock = dock, Height = 46, FlatStyle = FlatStyle.Flat, BackColor = color,
                ForeColor = Color.White, Cursor = Cursors.Hand, Font = new Font("Segoe UI", 11f),
            };
            b.FlatAppearance.BorderSize = 0;
            return b;
        }
        Panel Gap(DockStyle dock) => new() { Dock = dock, Height = 10 };

        List<Control> top =
        [
            Caption("VideoRepair", new Font("Segoe UI Semibold", 16f), Color.White, DockStyle.Top, 36),
            Caption("repair damaged movies", new Font("Segoe UI", 9f), Color.FromArgb(0xb8, 0xd8, 0xe3), DockStyle.Top, 44),
        ];
        foreach (var (key, text) in new[] { ("repair", "Repair"), ("batch", "Batch repair"), ("options", "Options") })
        {
            var b = MenuItem(text, MenuButton, DockStyle.Top);
            b.Click += (_, _) => ShowPage(key);
            _pages[key] = (_pages[key].Page, b);
            top.Add(b);
            top.Add(Gap(DockStyle.Top));
        }
        var exit = MenuItem("Exit", Color.FromArgb(0xc0, 0x39, 0x2b), DockStyle.Bottom);
        exit.Click += (_, _) => Close();

        // Dock order is reverse add order; TabIndex keeps keyboard order top-down.
        for (var i = 0; i < top.Count; i++) top[i].TabIndex = i;
        exit.TabIndex = top.Count;
        for (var i = top.Count - 1; i >= 0; i--) menu.Controls.Add(top[i]);
        menu.Controls.Add(Caption(Version, new Font("Segoe UI", 8f), Color.FromArgb(0x8f, 0xb3, 0xbf), DockStyle.Bottom, 24));
        menu.Controls.Add(exit);
        return menu;
    }

    private void AddPage(Control host, string key, Control page)
    {
        _pages[key] = (page, null);
        host.Controls.Add(page);
    }

    private Control BuildRepairPage()
    {
        var paths = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 3, Margin = new Padding(0, 8, 0, 0) };
        paths.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        paths.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        paths.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var row = 0;
        foreach (var (name, value, button) in new[]
        {
            ("Input movie:", _inputLabel, _chooseInput), ("Reference movie:", _refLabel, _chooseRef), ("Output folder:", _outLabel, _chooseOut),
        })
        {
            button.Dock = DockStyle.Fill;
            paths.Controls.Add(RowLabel(name), 0, row);
            paths.Controls.Add(value, 1, row);
            paths.Controls.Add(button, 2, row++);
        }
        return Page(
            (Title("Repair damaged movie"), false),
            (Hint("Choose a damaged .mov/.mp4 and a non-broken reference movie from the same camera."), false),
            (paths, false),
            (LeftRight([_scan, _stop], [_report, _preview]), false),
            (Hint("Repaired movie clips:"), false),
            (_clips, true),
            (_info, false));
    }

    private Control BuildBatchPage() => Page(
        (Title("Batch repair"), false),
        (Hint("Add several damaged files. Each uses the selected reference and output folder."), false),
        (LeftRight([_batchAdd, _batchRemove], [_batchStop, _batchStart]), false),
        (_batch, true),
        (Hint("Tip: set the reference movie and output folder in the Repair page first."), false));

    private Control BuildOptionsPage()
    {
        var grid = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Margin = new Padding(0, 8, 0, 0) };
        var row = 0;
        foreach (var (name, control) in new (string, Control)[]
        {
            ("Start scan at (% of file):", _start), ("Stop scan at (% of file):", _stopAt), ("Frames per second (FPS):", _fps),
            ("Repair profile:", _profile), ("Custom repair parameters:", _params), ("Enable logging:", _logging),
            ("Reencode repaired movies:", _reencode), ("Reencode preset:", _encodePreset), ("Preview app:", _previewApp),
            ("Delete empty output files:", _deleteEmpty),
        })
        {
            control.AccessibleName = name.TrimEnd(':');
            control.Anchor = AnchorStyles.Left;
            grid.Controls.Add(RowLabel(name), 0, row);
            grid.Controls.Add(control, 1, row++);
        }
        var page = Page(
            (Title("Options"), false),
            (grid, false),
            (Hint("Profiles: automatic = -auto; canon_dat_repair = -canonrepi; h264/h265 best = -strictfnc."), false),
            (Hint("Custom parameters use the engine syntax, e.g.  -single -noctts -af twos -qtrc -canoncrm"), false),
            (Hint("Independent build: no licence, activation or demo limits; no network calls."), false),
            (new Panel { Height = 0 }, true));
        page.AutoScroll = true;
        return page;
    }

    private void ShowPage(string key)
    {
        foreach (var (name, (page, button)) in _pages)
        {
            page.Visible = name == key;
            if (button is not null) button.BackColor = name == key ? Accent : MenuButton;
        }
    }

    /// <summary>Used by --smoke to force every page through layout.</summary>
    internal void ShowAllPagesOnce()
    {
        foreach (var key in _pages.Keys.Reverse().ToList())
        {
            ShowPage(key);
            Update();
        }
    }

    // ------------------------------------------------------------------ files

    private string[] PickMovies(string title, bool multi)
    {
        using var d = new OpenFileDialog { Title = title, Filter = MovieFilter, Multiselect = multi };
        return d.ShowDialog(this) == DialogResult.OK ? d.FileNames : [];
    }

    private void ChooseInput()
    {
        if (PickMovies("Choose broken movie file", false) is [var path, ..]) SetInput(path);
    }

    private void SetInput(string path)
    {
        _input = path;
        _inputLabel.Text = Path.GetFileName(path);
        if (_outputDir == "") SetOutputDir(DefaultOutputDir(path));
        _scan.Enabled = _cts is null;
    }

    private void ChooseReference()
    {
        if (PickMovies("Choose a non-broken reference movie file", false) is [var path, ..]) SetReference(path);
    }

    private void SetReference(string path)
    {
        _reference = path;
        _refLabel.Text = Path.GetFileName(path);
    }

    private void ChooseOutputDir()
    {
        using var d = new FolderBrowserDialog { Description = "Choose output folder", UseDescriptionForTitle = true };
        if (d.ShowDialog(this) == DialogResult.OK) SetOutputDir(Path.TrimEndingDirectorySeparator(d.SelectedPath) + Path.DirectorySeparatorChar);
    }

    private void SetOutputDir(string dir) => _outLabel.Text = _outputDir = dir;

    private static string DefaultOutputDir(string input) =>
        Path.Combine(Path.GetDirectoryName(input)!, "repaired") + Path.DirectorySeparatorChar;

    private void BatchAdd()
    {
        foreach (var p in PickMovies("Choose broken movie files", true))
            if (!_batch.Items.Contains(p)) _batch.Items.Add(p);
    }

    private void BatchRemove()
    {
        foreach (var i in _batch.SelectedIndices.Cast<int>().OrderDescending().ToList())
            _batch.Items.RemoveAt(i);
    }

    // ------------------------------------------------------------------ job

    private void Inform(string message, MessageBoxIcon icon = MessageBoxIcon.Information)
    {
        // A modal box would hang an unattended run.
        if (_automationMessages is { } messages) messages.Add(message);
        else MessageBox.Show(this, message, AppName, MessageBoxButtons.OK, icon);
    }

    private Task ScanAsync()
    {
        if (_input != "") return RunJobAsync([_input]);
        Inform("Choose a broken input movie first.");
        return Task.CompletedTask;
    }

    private Task StartBatchAsync()
    {
        var files = _batch.Items.Cast<string>().ToList();
        if (files.Count == 0) Inform("Add movies to the batch list first.");
        else if (_reference == "") Inform("Choose a reference movie in the Repair page first.");
        else return RunJobAsync(files);
        return Task.CompletedTask;
    }

    private async Task RunJobAsync(List<string> files)
    {
        if (_cts is not null) return;
        var fps = _fps.Text.Trim().Replace(',', '.');
        if (fps is not ("" or "Auto") && !(double.TryParse(fps, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v) && v > 0))
        {
            Inform("FPS must be \"Auto\" or a positive number.", MessageBoxIcon.Warning);
            return;
        }
        if (_start.Value >= _stopAt.Value)
        {
            Inform("Start scan % must be lower than stop scan %.", MessageBoxIcon.Warning);
            return;
        }
        if (files.FirstOrDefault(f => !File.Exists(f)) is { } missing)
        {
            Inform("Input file not found:\n" + missing, MessageBoxIcon.Warning);
            return;
        }
        if (_outputDir == "") SetOutputDir(DefaultOutputDir(files[0]));
        try
        {
            Directory.CreateDirectory(_outputDir);
            // The engine writes <output folder>\<input name>: never let that hit an input or the reference.
            var outputs = files.Select(f => RepairJob.OutputPath(_outputDir, f)).ToList();
            if (outputs.Any(o => files.Append(_reference).Any(source => RepairJob.SamePath(o, source))))
            {
                Inform("The output folder would overwrite an input or reference movie. Choose another output folder.", MessageBoxIcon.Warning);
                return;
            }
            if (outputs.Distinct(StringComparer.OrdinalIgnoreCase).Count() != outputs.Count)
            {
                Inform("Two batch files have the same name and would overwrite each other's output.", MessageBoxIcon.Warning);
                return;
            }
        }
        catch (Exception e)
        {
            Inform("Cannot write to output folder:\n" + e.Message, MessageBoxIcon.Error);
            return;
        }

        var settings = new JobSettings(_reference, _outputDir, (int)_start.Value, (int)_stopAt.Value, fps,
            (string)_profile.SelectedItem!, _params.Text, _logging.Checked, _reencode.Checked,
            (string)_encodePreset.SelectedItem!, _deleteEmpty.Checked);
        var job = new RepairJob(settings, new Sink<string>(_lines.Enqueue), new Sink<int>(p => _percent = Math.Clamp(p, 0, 100)));
        var fileStarted = new Sink<(int Index, string File)>(x => _events.Enqueue(() =>
        {
            _fileCounter = files.Count > 1 ? $"File {x.Index + 1}/{files.Count}: " : "";
            _info.Text = _fileCounter + Path.GetFileName(x.File);
            _status.Text = _fileCounter + "Starting scan...";
            _progress.Value = 0;
            _percent = -1;
        }));
        var clipFound = new Sink<string>(path => _events.Enqueue(() =>
        {
            if (_clips.Items.Cast<Clip>().Any(c => c.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) return;
            _clips.Items.Add(new Clip(path));
            if (_clips.SelectedIndex < 0) _clips.SelectedIndex = 0;
        }));

        using var cts = _cts = new CancellationTokenSource();
        SetRunning(true);
        _clips.Items.Clear();
        _preview.Enabled = false;
        _reportPath = "";
        _progress.Value = 0;
        _pump.Start();
        var failed = 0;
        string? crash = null;
        try
        {
            failed = await job.RunAsync(files, fileStarted, clipFound, cts.Token);
        }
        catch (Exception e)
        {
            crash = e.Message;
        }
        finally
        {
            _pump.Stop();
            Drain();
            _cts = null;
            SetRunning(false);
        }

        if (File.Exists(job.ReportPath)) _reportPath = job.ReportPath;
        _report.Enabled = _reportPath != "";
        if (crash is not null)
        {
            _status.Text = "Scan failed: " + crash;
        }
        else if (cts.IsCancellationRequested)
        {
            _status.Text = "Stopped by user.";
        }
        else if (failed > 0)
        {
            _status.Text = $"Scan failed for {failed} of {files.Count} file(s). See the log.";
        }
        else
        {
            _progress.Value = 100;
            _status.Text = "Scan finished. Open the repair report to see detailed repair results.";
        }
        if (_closeRequested) Close();
    }

    private void SetRunning(bool running)
    {
        _stop.Enabled = _batchStop.Enabled = running;
        _scan.Enabled = !running && _input != "";
        _batchStart.Enabled = _batchAdd.Enabled = _batchRemove.Enabled =
            _chooseInput.Enabled = _chooseRef.Enabled = _chooseOut.Enabled = !running;
        if (running) _report.Enabled = false;
        else if (_reportPath == "") _report.Enabled = false;
        if (_clips.SelectedItem is null) _preview.Enabled = false;
    }

    private void RequestStop()
    {
        if (_cts is null) return;
        _cts.Cancel();
        _stop.Enabled = _batchStop.Enabled = false;
        _status.Text = "Stopping...";
    }

    /// <summary>Runs on the UI thread: applies everything queued by the worker.</summary>
    private void Drain()
    {
        while (_events.TryDequeue(out var action)) action();

        var batch = new List<string>();
        string? status = null;
        // Bounded so a chatty engine cannot starve the message loop.
        while (batch.Count < 20_000 && _lines.TryDequeue(out var line))
        {
            batch.Add(line);
            if (ProgressLine.Match(line) is { Success: true } m)
            {
                status = line;
                if (double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
                    _percent = (int)Math.Clamp(pct, 0, 100);
            }
            else if (line.Contains("AVC1  at") || line.Contains("HEVC  at") || line.Contains("prores   at") || line.Contains("MPEG2 at"))
            {
                status = line;
            }
        }
        if (_percent >= 0) _progress.Value = _percent;
        SampleProgress();
        if (status is not null && _cts is { IsCancellationRequested: false })
            _status.Text = _fileCounter + status.Replace("[INFO] ", "");
        if (batch.Count == 0) return;

        var text = string.Concat(batch.TakeLast(MaxLogLines).Select(l => l + Environment.NewLine));
        var all = _log.Text + text;
        var lines = all.Split(Environment.NewLine);
        if (lines.Length > MaxLogLines) all = string.Join(Environment.NewLine, lines[^(MaxLogLines - 50)..]);
        _log.Text = all;
        _log.Select(_log.TextLength, 0);
        _log.ScrollToCaret();
    }

    // ------------------------------------------------------------------ preview / report / exit

    private void Preview()
    {
        if (_clips.SelectedItem is not Clip clip) return;
        try
        {
            if (!File.Exists(clip.Path)) throw new FileNotFoundException("File no longer exists.", clip.Path);
            if ((string?)_previewApp.SelectedItem == "mplayer")
            {
                var psi = new ProcessStartInfo("mplayer") { UseShellExecute = false };
                psi.ArgumentList.Add(clip.Path);
                Process.Start(psi)?.Dispose();
            }
            else
            {
                ShellOpen(clip.Path);
            }
        }
        catch (Exception e)
        {
            Inform("Cannot open preview:\n" + e.Message, MessageBoxIcon.Error);
        }
    }

    private void OpenReport()
    {
        if (!File.Exists(_reportPath))
        {
            Inform("No report yet. Run a scan first.");
            return;
        }
        try { ShellOpen(_reportPath); }
        catch (Exception e) { Inform("Cannot open report:\n" + e.Message, MessageBoxIcon.Error); }
    }

    private static void ShellOpen(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // First close while scanning: cancel, then close once the job has flushed log and report.
        // A second close forces the exit if the engine does not return.
        if (_cts is not null && !_closeRequested && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            if (MessageBox.Show(this, "A scan is running. Stop it and exit?", AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            {
                // The job may have ended while the question was open.
                if (_cts is null) BeginInvoke(Close);
                else
                {
                    _closeRequested = true;
                    RequestStop();
                }
            }
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _pump.Dispose();
        base.Dispose(disposing);
    }
}
