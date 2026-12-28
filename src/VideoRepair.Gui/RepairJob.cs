using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using VideoRepair.Engine;

namespace VideoRepair.Gui;

/// <summary>Options snapshot taken on the UI thread when a job starts.</summary>
internal sealed record JobSettings(
    string Reference, string OutputDir, int Start, int Stop, string Fps, string Profile, string CustomParams,
    bool Logging, bool Reencode, string EncodePreset, bool DeleteEmpty);

internal sealed class FileResult(string input)
{
    public string Input { get; } = input;
    public string Fingerprint = "", Entropy = "", VideoCodec = "", AudioCodec = "";
    public long VideoBytes, AudioBytes;
    public int ExitCode;
    public List<string> Clips { get; } = [];
}

/// <summary>Workflow around the engine. No UI access: everything goes out through IProgress.</summary>
internal sealed partial class RepairJob(JobSettings settings, IProgress<string> log, IProgress<int> progress)
{
    public static readonly IReadOnlyDictionary<string, string[]> Profiles = new Dictionary<string, string[]>
    {
        ["automatic"] = ["-auto"],
        ["canon_dat_repair"] = ["-canonrepi"],
        ["h264_best_quality"] = ["-strictfnc"],
        ["h264_low_quality"] = [],
        ["h265_best_quality"] = ["-strictfnc"],
        ["h265_low_quality"] = [],
    };

    public static readonly string[] CustomPresets =
        ["", "-single", "-strictfnc", "-noctts", "-af twos", "-af sowt", "-qtrc",
         "-canoncrm", "-canoncrmleading", "-canonrepi", "-pcm -pcmcut 0", "-aac"];

    public static readonly IReadOnlyDictionary<string, (string App, string Ext, string Args)> EncodePresets =
        new Dictionary<string, (string, string, string)>
        {
            ["MP4 (320x240)"] = ("ffmpeg", "mp4", "-f mp4 -qscale 0 -s 320x240"),
            ["MP4 (640x480)"] = ("ffmpeg", "mp4", "-f mp4 -qscale 0 -s 640x480"),
            ["MP4 (same quality)"] = ("ffmpeg", "mp4", "-f mp4 -qscale 0"),
            ["MP4 (high quality)"] = ("ffmpeg", "mp4", "-f mp4 -b 9000k -ab 128 -ar 44100"),
            ["AVI"] = ("ffmpeg", "avi", "-qscale 0 -ar 44100"),
            ["Custom (ffmpeg)"] = ("ffmpeg", "mp4", ""),
            ["Custom (mencoder)"] = ("mencoder", "mp4", ""),
        };

    private static readonly string[] VideoExtensions = [".mp4", ".mov", ".m4v", ".avi", ".mkv", ".3gp"];

    [GeneratedRegex(@"-[^-]+")] private static partial Regex ParamRegex();
    [GeneratedRegex(@"fingerprint: ([^\n]*)")] private static partial Regex FingerprintRegex();
    [GeneratedRegex(@"entropy ([^-]*)-([^-]*)--([^\n]*)")] private static partial Regex EntropyRegex();
    [GeneratedRegex(@"\[INFO\] total (video|audio) size: ([0-9]+)")] private static partial Regex SizeRegex();
    [GeneratedRegex(@"\[INFO\] (video|audio) codec\s*: (.*)")] private static partial Regex CodecRegex();

    private readonly object _gate = new();
    private readonly List<FileResult> _results = [];
    private readonly string _session = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
    private StreamWriter? _logFile;

    public string ReportPath => Path.Combine(settings.OutputDir, "report.html");

    /// <summary>
    /// Like the Python split_params (cut on '-'), but "-af twos" becomes two arguments: passed as one,
    /// the engine option parser rejects it as an unknown option.
    /// </summary>
    public static IEnumerable<string> SplitParams(string? s) =>
        ParamRegex().Matches((s ?? "").Trim())
            .SelectMany(m => m.Value.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    public static List<string> BuildArgs(JobSettings s, string input, long fileSize, string output)
    {
        List<string> args = ["-atomdump", "-i", input, "-o", output];
        if (fileSize > 0)
            args.AddRange(["-entropy", Math.Min(fileSize / 10 / 1024, 65536).ToString(CultureInfo.InvariantCulture)]);
        args.AddRange(["-start", s.Start.ToString(CultureInfo.InvariantCulture), "-stop", s.Stop.ToString(CultureInfo.InvariantCulture)]);
        if (s.Fps is not ("" or "Auto")) args.AddRange(["-fps", s.Fps]);
        if (s.Logging) args.Add("-nfd");
        if (s.Reference != "") args.AddRange(["-ref", s.Reference]);
        args.AddRange(Profiles[s.Profile]);
        args.AddRange(SplitParams(s.CustomParams));
        return args;
    }

    public static string OutputPath(string outputDir, string input) => Path.Combine(outputDir, Path.GetFileName(input));

    public static bool SamePath(string a, string b) =>
        a != "" && b != "" && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns the number of files whose engine run failed. Stops between or inside files on cancel.</summary>
    public async Task<int> RunAsync(IReadOnlyList<string> files, IProgress<(int Index, string File)> fileStarted,
        IProgress<string> clipFound, CancellationToken ct)
    {
        if (settings.Logging)
        {
            try
            {
                _logFile = new StreamWriter(Path.Combine(settings.OutputDir, "logfile.html"), append: true) { AutoFlush = true };
                _logFile.WriteLine($"<a name='sessionid{_session}'></a>");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.Report($"[WARNING] cannot write logfile.html: {e.Message}");
            }
        }
        try
        {
            for (var i = 0; i < files.Count && !ct.IsCancellationRequested; i++)
            {
                fileStarted.Report((i, files[i]));
                await RunOneAsync(files[i], clipFound, ct);
            }
            return _results.Count(r => r.ExitCode != 0);
        }
        finally
        {
            lock (_gate)
            {
                _logFile?.Dispose();
                _logFile = null;
            }
        }
    }

    private async Task RunOneAsync(string input, IProgress<string> clipFound, CancellationToken ct)
    {
        var result = new FileResult(input);
        _results.Add(result);
        var started = DateTime.UtcNow.AddSeconds(-2);
        try
        {
            var size = File.Exists(input) ? new FileInfo(input).Length : 0;
            var args = BuildArgs(settings, input, size, OutputPath(settings.OutputDir, input));
            log.Report("CMD: " + string.Join(' ', args));
            result.ExitCode = await Task.Run(() =>
                new RepairEngine().Run(args, line => OnLine(result, line), progress.Report, ct));
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            result.ExitCode = -1;
            OnLine(result, "[ERROR] engine failure: " + e.Message);
        }
        Collect(result, started);
        foreach (var clip in result.Clips) clipFound.Report(clip);
        if (settings.Reencode)
        {
            foreach (var clip in result.Clips.Where(c => !Path.GetFileNameWithoutExtension(c).EndsWith("_reencoded")).ToList())
            {
                if (ct.IsCancellationRequested) break;
                if (await ReencodeAsync(clip, ct) is { } encoded && !result.Clips.Contains(encoded, StringComparer.OrdinalIgnoreCase))
                {
                    result.Clips.Add(encoded);
                    clipFound.Report(encoded);
                }
            }
        }
        WriteReport();
    }

    private void OnLine(FileResult r, string line)
    {
        lock (_gate)
        {
            if (FingerprintRegex().Match(line) is { Success: true } f) r.Fingerprint = f.Groups[1].Value;
            if (EntropyRegex().Match(line) is { Success: true } e)
                r.Entropy += $"[{e.Groups[1].Value.Trim()}-{e.Groups[2].Value.Trim()}] {e.Groups[3].Value.Trim()}  ";
            if (SizeRegex().Match(line) is { Success: true } s && long.TryParse(s.Groups[2].Value, out var bytes))
            {
                if (s.Groups[1].Value == "video") r.VideoBytes = bytes; else r.AudioBytes = bytes;
            }
            if (CodecRegex().Match(line) is { Success: true } c)
            {
                if (c.Groups[1].Value == "video") r.VideoCodec = c.Groups[2].Value.Trim(); else r.AudioCodec = c.Groups[2].Value.Trim();
            }
            try { _logFile?.WriteLine($"<pre>{WebUtility.HtmlEncode(line)}</pre>"); }
            catch (IOException) { _logFile = null; }
        }
        log.Report(line);
    }

    private void Collect(FileResult r, DateTime startedUtc)
    {
        var stem = Path.GetFileNameWithoutExtension(r.Input);
        try
        {
            foreach (var path in Directory.EnumerateFiles(settings.OutputDir).Order(StringComparer.OrdinalIgnoreCase))
            {
                if (!Path.GetFileName(path).Contains(stem, StringComparison.OrdinalIgnoreCase)
                    || !VideoExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)
                    || SamePath(path, r.Input) || SamePath(path, settings.Reference))
                    continue;
                var info = new FileInfo(path);
                // Only empty files written by this run are removed, never older ones.
                if (settings.DeleteEmpty && info.Length == 0 && info.LastWriteTimeUtc >= startedUtc)
                {
                    info.Delete();
                    log.Report($"[INFO] removed empty output {info.Name}");
                    continue;
                }
                r.Clips.Add(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Report($"[WARNING] cannot list output folder: {e.Message}");
        }
    }

    private async Task<string?> ReencodeAsync(string clip, CancellationToken ct)
    {
        var (app, ext, par) = EncodePresets[settings.EncodePreset];
        var output = Path.Combine(settings.OutputDir, $"{Path.GetFileNameWithoutExtension(clip)}_reencoded.{ext}");
        var psi = new ProcessStartInfo(app) { UseShellExecute = false, CreateNoWindow = true };
        var parts = par.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] args = app == "ffmpeg" ? ["-y", "-i", clip, .. parts, output] : [clip, .. parts, "-o", output];
        foreach (var a in args) psi.ArgumentList.Add(a);
        log.Report($"Reencode: {app} {string.Join(' ', args)}");
        try
        {
            using var p = Process.Start(psi)!;
            try
            {
                await p.WaitForExitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(5000);
                File.Delete(output); // half-written
                return null;
            }
            if (p.ExitCode == 0 && File.Exists(output)) return output;
            log.Report($"[WARNING] reencode failed: {app} exit code {p.ExitCode}");
        }
        catch (Exception e)
        {
            log.Report($"[WARNING] reencode failed: {e.Message}");
        }
        return null;
    }

    private void WriteReport()
    {
        static string H(string s) => WebUtility.HtmlEncode(s);
        var b = new StringBuilder($$"""
            <!doctype html>
            <html><head><meta charset="utf-8"><title>Video repair report</title>
            <style>body{font-family:Segoe UI,Arial,sans-serif;margin:32px;max-width:900px;line-height:1.45}
            h1{color:#1f6f8b} table{border-collapse:collapse} td,th{padding:6px 12px;border-bottom:1px solid #ddd;text-align:left}
            code{background:#f2f2f2;padding:2px 5px}</style></head><body>
            <h1>Video repair report</h1>
            <p>Session {{_session}} &middot; Reference movie: {{H(settings.Reference == "" ? "(none)" : settings.Reference)}} &middot; Output folder: {{H(settings.OutputDir)}}</p>

            """);
        foreach (var r in _results)
        {
            b.AppendLine($"<h2>{H(Path.GetFileName(r.Input))}</h2><table>");
            foreach (var (name, value) in new[]
            {
                ("Broken input movie", r.Input), ("Reference video codec", r.VideoCodec), ("Reference audio codec", r.AudioCodec),
                ("Entropy", r.Entropy), ("Total video / audio bytes", $"{r.VideoBytes} / {r.AudioBytes}"),
                ("Engine exit code", r.ExitCode.ToString(CultureInfo.InvariantCulture)),
            })
                b.AppendLine($"<tr><th>{name}</th><td>{H(value)}</td></tr>");
            b.AppendLine($"<tr><th>Fingerprint</th><td><code>{H(r.Fingerprint)}</code></td></tr></table>");
            b.AppendLine("<h3>Repaired movie clips</h3><ul>");
            foreach (var name in r.Clips.Select(c => Path.GetFileName(c)))
                b.AppendLine($"<li><a href=\"{H(Uri.EscapeDataString(name))}\">{H(name)}</a></li>");
            if (r.Clips.Count == 0)
                b.AppendLine("<li>No clip produced. Try a different profile or a reference from the same camera.</li>");
            b.AppendLine("</ul>");
        }
        b.AppendLine("""
            <h2>Hints</h2><ul>
            <li>Use a non-broken reference movie recorded by the same camera with the same settings.</li>
            <li>If the default profile fails, try <code>h264_best_quality</code> / <code>h265_best_quality</code> or custom parameters.</li>
            <li>Full log (when logging is enabled): <a href="logfile.html">logfile.html</a>.</li>
            </ul></body></html>
            """);
        try { File.WriteAllText(ReportPath, b.ToString()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Report($"[WARNING] cannot write report.html: {e.Message}");
        }
    }
}
