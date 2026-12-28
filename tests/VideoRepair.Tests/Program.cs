// Port of clone/tests/test_clone.py. No NuGet packages; needs ffmpeg/ffprobe on PATH.
// Usage: VideoRepair.Tests [--cli <movdump exe>] [--gui <gui exe>]
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using VideoRepair.Engine;
using VideoRepair.Tests;

string? Opt(string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}
string? cliExe = Opt("--cli"), guiExe = Opt("--gui");

var root = new DirectoryInfo(AppContext.BaseDirectory);
while (root is not null && !File.Exists(Path.Combine(root.FullName, "VideoRepair.sln"))) root = root.Parent;
if (root is null) { Console.WriteLine("FAIL: VideoRepair.sln not found above " + AppContext.BaseDirectory); return 2; }
string fix = Path.Combine(root.FullName, "tests", "fixtures");
string pyFix = Path.Combine(root.FullName, "..", "clone", "tests", "fixtures");
Directory.CreateDirectory(fix);
string F(string name) => Path.Combine(fix, name);

Console.WriteLine($"Fixtures: {fix}\nEngine: {cliExe ?? "in-process"}");
try { MakeFixtures(); }
catch (Exception e) { Console.WriteLine("FAIL fixtures: " + e.Message); return 2; }

var tests = new (string Name, Action Body)[]
{
    ("parser", TestParser), ("h264", TestH264),
    ("hevc", () => TestVideo("hevc", "mp4", "hevc", "HEVC  at", 50)),
    ("prores", () => TestVideo("prores", "mov", "prores", "prores   at", 25)),
    ("mpeg2", () => TestVideo("mpeg2", "mov", "mpeg2video", "MPEG2 at", 25)),
    ("pcm", TestPcm), ("raw+entropy", TestRawAndEntropy), ("sim+verify", TestSim),
    ("repi", TestRepi), ("crm", TestCrm),
};
int failed = 0, total = tests.Length;
foreach (var (name, body) in tests) Group(name, body);
if (guiExe is null) Console.WriteLine("SKIP gui smoke (pass --gui <exe>)");
else { total++; Group("gui smoke", TestGui); }
Console.WriteLine($"\n{total - failed}/{total} test groups passed");
return failed == 0 ? 0 : 1;

void Group(string name, Action body)
{
    try { body(); Console.WriteLine("PASS " + name); }
    catch (Exception e) { failed++; Console.WriteLine($"FAIL {name}: {e.Message}"); }
}

// ---- helpers --------------------------------------------------------------

static void Check(bool ok, string what)
{
    if (!ok) throw new Exception(what);
}

static string Tail(string s, int n = 1200) => s.Length <= n ? s : s[^n..];

// stdout and stderr are kept apart so ffmpeg/ffprobe warnings cannot corrupt the JSON.
static (int Code, string Out, string Err) Exec(string exe, params string[] a)
{
    var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var x in a) psi.ArgumentList.Add(x);
    using var p = Process.Start(psi)!;
    var stdout = p.StandardOutput.ReadToEndAsync();
    var stderr = p.StandardError.ReadToEndAsync();
    if (!p.WaitForExit(180_000)) { p.Kill(true); throw new Exception($"timeout: {exe}"); }
    return (p.ExitCode, stdout.Result, stderr.Result);
}

string Engine(params string[] a)
{
    int code;
    string log;
    if (cliExe is null)
    {
        var sb = new StringBuilder();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        code = new RepairEngine().Run(a, line => { lock (sb) sb.AppendLine(line); }, _ => { }, cts.Token);
        log = sb.ToString();
    }
    else
    {
        var r = Exec(cliExe, a);
        (code, log) = (r.Code, r.Out + r.Err);
    }
    Check(code == 0, $"engine exit {code}: {Tail(log)}");
    return log;
}

static void Has(string log, string needle) => Check(log.Contains(needle), $"log missing '{needle}': {Tail(log)}");

static List<JsonElement> Probe(string path)
{
    var r = Exec("ffprobe", "-v", "error", "-count_frames", "-show_entries",
        "stream=codec_type,codec_name,nb_read_frames,duration,sample_rate,channels:format=duration", "-of", "json", path);
    Check(r.Code == 0, "ffprobe: " + Tail(r.Err, 500));
    using var doc = JsonDocument.Parse(r.Out);
    var list = doc.RootElement.GetProperty("streams").EnumerateArray().Select(e => e.Clone()).ToList();
    if (doc.RootElement.TryGetProperty("format", out var fmt)) list.Add(fmt.Clone()); // last entry = format
    return list;
}

static JsonElement Stream_(List<JsonElement> info, string type) =>
    info.First(s => s.TryGetProperty("codec_type", out var t) && t.GetString() == type);

static string Str(JsonElement e, string key) => e.GetProperty(key).ToString();
static double Num(JsonElement e, string key) => double.Parse(Str(e, key), CultureInfo.InvariantCulture);

static void CheckVideo(string path, string codec, int frames)
{
    var v = Stream_(Probe(path), "video");
    Check(Str(v, "codec_name") == codec && Num(v, "nb_read_frames") == frames,
        $"expected {codec}/{frames} frames, got {v.GetRawText()}");
    var r = Exec("ffmpeg", "-v", "error", "-i", path, "-f", "null", "-");
    Check(r.Code == 0, "decode: " + Tail(r.Err, 500));
}

static List<Sample> Video(byte[] d) => Mp4.Tracks(d).First(t => t.Handler == "vide").Samples;

// ---- fixtures -------------------------------------------------------------

void Make(string name, params string[] ffargs)
{
    if (File.Exists(F(name))) return;
    var tmp = F("tmp_" + name); // never leave a half-written fixture behind
    var r = Exec("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y", .. ffargs, tmp]);
    if (r.Code == 0) File.Move(tmp, F(name), true);
    else if (File.Exists(Path.Combine(pyFix, name))) File.Copy(Path.Combine(pyFix, name), F(name));
    else throw new Exception($"ffmpeg {name}: {Tail(r.Err)}");
}

void MakeFixtures()
{
    string[] Src(string size, int rate = 25) => ["-f", "lavfi", "-i", $"testsrc=size={size}:rate={rate}"];
    Make("ref_h264.mp4", [.. Src("320x240"), "-t", "2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "fast", "-g", "25", "-movflags", "+faststart"]);
    Make("ref_hevc.mp4", [.. Src("320x240"), "-t", "2", "-c:v", "libx265", "-pix_fmt", "yuv420p", "-preset", "ultrafast",
        "-x265-params", "log-level=error:keyint=25", "-tag:v", "hvc1", "-movflags", "+faststart"]);
    Make("ref_prores.mov", [.. Src("320x240"), "-t", "1", "-c:v", "prores_ks", "-profile:v", "proxy", "-pix_fmt", "yuv422p10le", "-vendor", "apl0"]);
    Make("ref_mpeg2.mov", [.. Src("320x240"), "-t", "1", "-c:v", "mpeg2video", "-b:v", "2M", "-f", "mov"]);
    Make("ref_pcm.mov", [.. Src("160x120"), "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000", "-t", "1",
        "-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "fast", "-c:a", "pcm_s16le", "-f", "mov"]);
    Make("ref_crm.mp4", ["-f", "lavfi", "-i", "testsrc2=size=640x480:rate=10", "-t", "1", "-c:v", "libx264", "-crf", "0", "-preset", "fast", "-pix_fmt", "yuv420p"]);
    foreach (var n in new[] { "h264.mp4", "hevc.mp4", "prores.mov", "mpeg2.mov", "pcm.mov" })
        Mp4.StripMoov(F("ref_" + n), F("damaged_" + n));
}

// ---- tests ----------------------------------------------------------------

// Self-check of the harness parser; the Python test checks engine internals here.
void TestParser()
{
    Check(Video(File.ReadAllBytes(F("ref_h264.mp4"))).Count == 50, "h264 samples");
    Check(Video(File.ReadAllBytes(F("ref_mpeg2.mov"))).Count == 25, "mpeg2 samples");
    var audio = Mp4.Tracks(File.ReadAllBytes(F("ref_pcm.mov"))).First(t => t.Handler == "soun");
    Check(audio.Samples.Count == 48000, "pcm samples " + audio.Samples.Count);
    Check(!Mp4.Boxes(File.ReadAllBytes(F("damaged_h264.mp4")), 0, (int)new FileInfo(F("damaged_h264.mp4")).Length)
        .Any(b => b.Type == "moov"), "moov not stripped");
}

void TestH264()
{
    var outp = F("out_h264.mp4");
    File.Delete(outp);
    var log = Engine("-i", F("damaged_h264.mp4"), "-ref", F("ref_h264.mp4"), "-o", outp, "-auto", "-verify", "-verout", "-v", "3");
    Has(log, "AVC1  at");
    Has(log, "verify output container: passed");
    CheckVideo(outp, "h264", 50);
    var dur = Num(Stream_(Probe(outp), "video"), "duration");
    Check(Math.Abs(dur - 2.0) < 0.02, "duration " + dur);
    byte[] rd = File.ReadAllBytes(F("ref_h264.mp4")), od = File.ReadAllBytes(outp);
    List<Sample> rs = Video(rd), os = Video(od);
    Check(rs.Count == 50 && os.Count == 50, $"samples ref={rs.Count} out={os.Count}");
    for (int i = 0; i < 50; i++)
    {
        Check(rs[i].Size == os[i].Size && rs[i].Ctts == os[i].Ctts, $"sample {i}: {rs[i]} vs {os[i]}");
        Check(rd.AsSpan((int)rs[i].Offset, rs[i].Size).SequenceEqual(od.AsSpan((int)os[i].Offset, os[i].Size)), $"payload {i} differs");
    }
}

void TestVideo(string name, string ext, string codec, string marker, int frames)
{
    var outp = F($"out_{name}.{ext}");
    File.Delete(outp);
    var log = Engine("-i", F($"damaged_{name}.{ext}"), "-ref", F($"ref_{name}.{ext}"), "-o", outp, "-auto", "-verout", "-v", "3");
    Has(log, marker);
    Has(log, "verify output container: passed");
    CheckVideo(outp, codec, frames);
}

void TestPcm()
{
    var outp = F("out_pcm.mov");
    File.Delete(outp);
    Has(Engine("-i", F("damaged_pcm.mov"), "-ref", F("ref_pcm.mov"), "-o", outp, "-auto", "-verout", "-v", "3"),
        "verify output container: passed");
    var info = Probe(outp);
    var a = Stream_(info, "audio");
    Check(Num(Stream_(info, "video"), "nb_read_frames") == 25, "video frames");
    Check(Str(a, "codec_name") == "pcm_s16le" && Num(a, "channels") == 1 && Num(a, "sample_rate") == 48000, a.GetRawText());
    Check(Math.Abs(Num(a, "duration") - 1.0) < 0.05 && Math.Abs(Num(info[^1], "duration") - 1.0) < 0.05, "duration " + a.GetRawText());
    CheckVideo(outp, "h264", 25);
}

void TestRawAndEntropy()
{
    var raw = F("out_video.264");
    File.Delete(raw);
    Engine("-i", F("damaged_h264.mp4"), "-ref", F("ref_h264.mp4"), "-ov", raw, "-auto", "-v", "3");
    CheckVideo(raw, "h264", 50);
    var log = Engine("-i", F("ref_h264.mp4"), "-entropy", "4", "-v", "3");
    var vals = Regex.Matches(log, @"entropy .*?--\s*([0-9.]+)").Select(m => double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();
    Check(vals.Count > 0 && vals.All(x => x is >= 0 and <= 1), "entropy values: " + Tail(log));
}

void TestSim()
{
    var outp = F("out_sim.mp4");
    File.Delete(outp);
    var log = Engine("-i", F("ref_h264.mp4"), "-ref", F("ref_h264.mp4"), "-o", outp, "-sim", "-verify", "-verout", "-v", "3");
    Has(log, "video sample matches: 50 of 50");
    Has(log, "repair rate: 50.0");
    Has(log, "verify output container: passed");
    CheckVideo(outp, "h264", 50);
}

static void WriteBE(Stream s, uint v)
{
    Span<byte> b = stackalloc byte[4];
    BinaryPrimitives.WriteUInt32BigEndian(b, v);
    s.Write(b);
}

void TestRepi()
{
    var data = File.ReadAllBytes(F("ref_hevc.mp4"));
    using (var f = File.Create(F("synth_repi.bin")))
        foreach (var group in Video(data).Chunk(10))
        {
            f.Write("repi\0\0\0\0vide\0\0\0\0"u8);
            WriteBE(f, (uint)group.Length);
            foreach (var s in group) WriteBE(f, (uint)s.Size);
            foreach (var s in group) f.Write(data, (int)s.Offset, s.Size);
        }
    var outp = F("out_repi.mp4");
    File.Delete(outp);
    var log = Engine("-i", F("synth_repi.bin"), "-ref", F("ref_hevc.mp4"), "-o", outp, "-auto", "-verout", "-v", "3");
    Has(log, "auto selected Canon REPI recovery candidate");
    Has(log, "CanonRepi Video_Sample Count=50");
    Has(log, "verify output container: passed");
    CheckVideo(outp, "hevc", 50);
}

void TestCrm()
{
    var data = File.ReadAllBytes(F("ref_crm.mp4"));
    var samples = Video(data);
    using (var f = File.Create(F("synth_crm.bin")))
        foreach (var s in samples)
        {
            int n = s.Size - 0x368;
            Check(n >= 1, "CRM fixture needs video samples larger than 872 bytes");
            f.Write([0xff, 0x11, 0x00, 0x10]);
            WriteBE(f, (uint)n);
            f.Write(data, (int)s.Offset + 8, s.Size - 8);
        }
    var outp = F("out_crm.mp4");
    File.Delete(outp);
    var log = Engine("-i", F("synth_crm.bin"), "-ref", F("ref_crm.mp4"), "-o", outp, "-canoncrm", "-verout", "-v", "3");
    Check(log.Contains("Canon CRM payload recovery enabled") || log.Contains("Canon CRM output container mode"), "CRM mode: " + Tail(log));
    Has(log, $"CanonCRM Video_Sample Count={samples.Count}");
    Has(log, "CanonCRM Audio_Run Count=0");
    Has(log, "verify output container: passed");
    var tracks = Mp4.Tracks(File.ReadAllBytes(outp));
    var v = tracks.First(t => t.Handler == "vide").Samples;
    Check(v.Count == samples.Count && v[0].Size == samples[0].Size, $"CRM samples {v.Count}/{samples.Count}");
    Check(tracks.All(t => t.Handler != "soun"), "phantom audio track");
}

// The GUI has no --smoke switch in its contract: alive after 3 s counts as started.
void TestGui()
{
    using var p = Process.Start(new ProcessStartInfo(guiExe!))!;
    bool exited = p.WaitForExit(3000);
    if (!exited) p.Kill(true);
    Check(!exited, $"GUI exited early, code {(exited ? p.ExitCode : 0)}");
}
