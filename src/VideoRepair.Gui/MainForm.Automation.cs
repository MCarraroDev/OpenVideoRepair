using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace VideoRepair.Gui;

// Hidden end-to-end modes: drive the real controls and write the verdict to <outDir>\e2e-result.json.
//   --e2e | --e2e-stop  <damagedInput> <referenceFile> <outDir>
// Exit codes: 0 passed, 1 failed, 2 bad arguments, 3 watchdog timeout.
internal sealed partial class MainForm
{
    private const int WatchdogSeconds = 120;
    private const int StopTimeoutSeconds = 15;

    private List<string>? _automationMessages;
    private readonly List<int> _progressSeen = [];

    private void SampleProgress()
    {
        if (_automationMessages is not null && (_progressSeen.Count == 0 || _progressSeen[^1] != _progress.Value))
            _progressSeen.Add(_progress.Value);
    }

    internal static int RunAutomation(string[] args)
    {
        if (args.Length != 4) return 2;
        var mode = args[0][2..];
        var stop = mode == "e2e-stop";
        string input, reference, outDir, resultPath;
        try
        {
            input = Path.GetFullPath(args[1]);
            reference = Path.GetFullPath(args[2]);
            outDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[3])) + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(outDir);
            resultPath = Path.Combine(outDir, "e2e-result.json");
            File.Delete(resultPath); // never leave an earlier verdict behind
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return 2;
        }

        var result = new Dictionary<string, object?> { ["ok"] = false, ["mode"] = mode, ["input"] = input, ["outputDir"] = outDir };
        var gate = new object();
        var written = false;
        int Finish(int code, string? error)
        {
            lock (gate)
            {
                if (written) return code;
                written = true;
                result["ok"] = code == 0;
                result["exitCode"] = code;
                if (error is not null) result["error"] = error;
                File.WriteAllText(resultPath, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
                return code;
            }
        }

        // Thread-pool timer: still fires if the UI thread is blocked.
        using var watchdog = new System.Threading.Timer(
            _ => Environment.Exit(Finish(3, $"watchdog: no result after {WatchdogSeconds} s")),
            null, TimeSpan.FromSeconds(WatchdogSeconds), Timeout.InfiniteTimeSpan);

        var exit = 1;
        try
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            using var form = new MainForm
            {
                _automationMessages = [],
                // Shown (PerformClick ignores invisible buttons) but off-screen.
                StartPosition = FormStartPosition.Manual, Location = new Point(-32000, -32000), ShowInTaskbar = false,
            };
            form.Shown += async (_, _) =>
            {
                var error = await form.DriveAsync(stop, input, reference, outDir, result);
                exit = Finish(error is null ? 0 : 1, error);
                // A job that ignored Stop is still running: do not let Close() raise the confirm dialog.
                if (form._cts is not null) Environment.Exit(exit);
                form.Close();
            };
            Application.Run(form);
        }
        catch (Exception e)
        {
            exit = Finish(1, e.ToString());
        }
        return exit;
    }

    /// <summary>Returns null when every check passed, otherwise the failed checks.</summary>
    private async Task<string?> DriveAsync(bool stop, string input, string reference, string outDir, Dictionary<string, object?> result)
    {
        var started = DateTime.UtcNow.AddSeconds(-2);
        var report = Path.Combine(outDir, "report.html");
        var logfile = Path.Combine(outDir, "logfile.html");
        var oldLog = File.Exists(logfile) ? new FileInfo(logfile).Length : 0; // logfile.html is appended to
        bool Fresh(string path) => File.Exists(path) && new FileInfo(path) is { Length: > 0 } f && f.LastWriteTimeUtc >= started;

        if (!File.Exists(input)) return "input not found";
        if (!File.Exists(reference)) return "reference not found";
        SetInput(input);
        SetReference(reference);
        SetOutputDir(outDir);

        if (!_scan.Enabled) return "Scan button disabled after choosing the input";
        var clock = Stopwatch.StartNew();
        _scan.PerformClick();

        var stopped = false;
        if (stop)
        {
            while (_cts is not null && _progress.Value == 0 && clock.ElapsedMilliseconds < 250) await Task.Delay(10);
            if (_cts is not null && _stop.Enabled)
            {
                result["stopClickedAfterMs"] = clock.ElapsedMilliseconds;
                result["progressAtStop"] = _progress.Value;
                _stop.PerformClick();
                stopped = _cts is null || _cts.IsCancellationRequested;
                clock.Restart();
            }
        }
        while (_cts is not null)
        {
            if (stopped && clock.Elapsed.TotalSeconds > StopTimeoutSeconds) return $"job still running {StopTimeoutSeconds} s after Stop";
            await Task.Delay(10);
        }
        if (stopped) result["stopLatencyMs"] = clock.ElapsedMilliseconds;
        SampleProgress();

        var clips = _clips.Items.Cast<Clip>().Select(c => c.Path).ToList();
        var newLog = File.Exists(logfile) ? Encoding.UTF8.GetString(File.ReadAllBytes(logfile).AsSpan((int)oldLog)) : "";
        result["statusText"] = _status.Text;
        result["progressSeen"] = _progressSeen;
        result["clips"] = clips;
        result["reportHtml"] = report;
        result["logfileHtml"] = logfile;
        result["messages"] = _automationMessages;

        var failures = new List<string>();
        void Check(bool passed, string what)
        {
            if (!passed) failures.Add(what);
        }

        Check(_scan.Enabled, "Scan button not re-enabled");
        Check(!_stop.Enabled, "Stop button still enabled");
        Check(Fresh(report), "report.html missing, empty or stale");
        Check(Fresh(logfile), "logfile.html missing, empty or stale");
        Check(newLog.Contains("<pre>["), "no engine lines in logfile.html");
        Check(_log.Text.Contains('['), "no engine lines in the log box");
        if (stop)
        {
            // The status alone is not proof: it also says "Stopped" if the engine had already finished.
            var cancelled = stopped && newLog.Contains("stopped: user cancel request");
            result["stopped"] = cancelled;
            Check(cancelled, "engine was not cancelled (scan finished before Stop? use a larger input)");
            Check(_status.Text == "Stopped by user.", "status does not report the stop");
        }
        else
        {
            var output = RepairJob.OutputPath(outDir, input);
            Check(_status.Text.StartsWith("Scan finished", StringComparison.Ordinal), "status does not report success");
            Check(_progress.Value == 100, "progress bar did not reach 100");
            Check(clips.Contains(output, StringComparer.OrdinalIgnoreCase) && Fresh(output), "repaired clip not listed or not written");
            Check(clips.All(c => new FileInfo(c) is { Exists: true, Length: > 0 }), "a listed clip is missing or empty");
        }
        return failures.Count == 0 ? null : string.Join("; ", failures);
    }
}
