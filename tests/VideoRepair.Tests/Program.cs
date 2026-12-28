// OpenVideoRepair test harness. No NuGet packages; needs ffmpeg/ffprobe on PATH.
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
    ("hev1", TestHev1), ("scan window", TestScanWindow), ("aac raw recovery", TestAacRaw), ("simcorr", TestSimCorr),
    ("pcm multi-chunk gap", TestPcmMultiChunk),
    ("prores+pcm", () => TestPcmLayouts("prores_pcm", "prores", ["-c:v", "prores_ks", "-profile:v", "proxy", "-pix_fmt", "yuv422p10le", "-vendor", "apl0"], "320x240")),
    ("mpeg2+pcm", () => TestPcmLayouts("mpeg2_pcm", "mpeg2video", ["-c:v", "mpeg2video", "-b:v", "2M"], "320x240")),
    ("dv+pcm (dvcp PAL)", () => TestPcmLayouts("dv_pcm", "dvvideo", ["-c:v", "dvvideo", "-pix_fmt", "yuv420p"], "720x576")),
    ("mjpeg+pcm", () => TestPcmLayouts("mjpeg_pcm", "mjpeg", ["-c:v", "mjpeg", "-q:v", "3", "-pix_fmt", "yuvj420p"], "320x240")),
    ("qtrc", TestQtrc), ("nfd", TestNfd),
    ("mpeg2 longer than ref", TestMpeg2Long), ("hevc open-gop", TestHevcOpenGop),
};
int failed = 0, skipped = 0, total = tests.Length;
foreach (var (name, body) in tests) Group(name, body);
(string Name, Action Body)[] gui = [("gui smoke", TestGui), ("gui e2e", TestGuiE2e), ("gui e2e stop", TestGuiStop)];
foreach (var (name, body) in gui)
{
    total++;
    Group(name, guiExe is null ? () => throw new SkipException("pass --gui <exe>") : body);
}
Console.WriteLine($"\nPASS {total - failed - skipped}  FAIL {failed}  SKIP {skipped}  (of {total} test groups)");
return failed == 0 ? 0 : 1;

void Group(string name, Action body)
{
    try { body(); Console.WriteLine("PASS " + name); }
    catch (SkipException e) { skipped++; Console.WriteLine($"SKIP {name}: {e.Message}"); }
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
    var (code, log) = RunEngine(a);
    Check(code == 0, $"engine exit {code}: {Tail(log)}");
    return log;
}

(int Code, string Log) RunEngine(params string[] a)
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
    return (code, log);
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

static byte[] Box(string type, byte[] body)
{
    var box = new byte[body.Length + 8];
    BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
    Encoding.ASCII.GetBytes(type, box.AsSpan(4));
    body.CopyTo(box, 8);
    return box;
}

static byte[] Ftyp(byte[] d)
{
    var b = Mp4.Boxes(d, 0, d.Length).First(b => b.Type == "ftyp");
    return d[b.Start..b.End];
}

static byte[] Payload(byte[] d, string handler) =>
    Mp4.Tracks(d).First(t => t.Handler == handler).Samples.SelectMany(s => d.AsSpan((int)s.Offset, s.Size).ToArray()).ToArray();

static void SameSamples(string source, string output, bool ctts = false)
{
    byte[] a = File.ReadAllBytes(source), b = File.ReadAllBytes(output);
    List<Sample> x = Video(a), y = Video(b);
    Check(x.Count == y.Count, $"video samples {y.Count}, expected {x.Count}");
    for (int i = 0; i < x.Count; i++)
    {
        Check(a.AsSpan((int)x[i].Offset, x[i].Size).SequenceEqual(b.AsSpan((int)y[i].Offset, y[i].Size)), $"video payload {i} differs: size {y[i].Size}, expected {x[i].Size}");
        Check(!ctts || x[i].Ctts == y[i].Ctts, $"ctts {i}: {y[i].Ctts}, expected {x[i].Ctts}");
    }
}

// Presentation time of every video packet, in decoding order.
static List<double> PacketTimes(string path)
{
    var r = Exec("ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time", "-of", "csv=p=0", path);
    Check(r.Code == 0, "ffprobe: " + Tail(r.Err, 500));
    return r.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(l => double.Parse(l.TrimEnd(','), CultureInfo.InvariantCulture)).ToList();
}

// Output packet i must keep the presentation time of source packet map[i].
static void SameTimes(string source, string output, IEnumerable<int> map)
{
    List<double> a = PacketTimes(source), b = PacketTimes(output);
    var want = map.Select(i => a[i]).ToList();
    Check(want.Count == b.Count, $"packets {b.Count}, expected {want.Count}");
    for (int i = 0; i < b.Count; i++) Check(Math.Abs(b[i] - want[i]) < 0.001, $"pts of packet {i}: {b[i]}, expected {want[i]}");
}

static void DecodeClean(string path)
{
    var r = Exec("ffmpeg", "-v", "error", "-i", path, "-f", "null", "-");
    Check(r.Code == 0 && r.Err.Trim() == "", $"decode errors in {Path.GetFileName(path)}: {Tail(r.Err, 300)}");
}

void Repair(string input, string reference, string outp)
{
    File.Delete(outp);
    Has(Engine("-i", input, "-ref", reference, "-o", outp, "-auto", "-verout", "-v", "3"), "verify output container: passed");
}

// ---- fixtures -------------------------------------------------------------

void Make(string name, params string[] ffargs)
{
    if (File.Exists(F(name))) return;
    var tmp = F("tmp_" + name); // never leave a half-written fixture behind
    var r = Exec("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y", .. ffargs, tmp]);
    if (r.Code == 0) File.Move(tmp, F(name), true);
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

// Self-check of the harness MP4 parser.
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

void TestHev1()
{
    Make("ref_hev1.mp4", ["-f", "lavfi", "-i", "testsrc=size=320x240:rate=25", "-t", "2", "-c:v", "libx265", "-pix_fmt", "yuv420p",
        "-preset", "ultrafast", "-x265-params", "log-level=error:keyint=25", "-tag:v", "hev1", "-movflags", "+faststart"]);
    Mp4.StripMoov(F("ref_hev1.mp4"), F("damaged_hev1.mp4"));
    TestVideo("hev1", "mp4", "hevc", "HEVC  at", 50);
}

// Runs a repair of damaged_h264 restricted by extra scan-window options; returns the recovered frame count.
int ScanFrames(string name, params string[] window)
{
    var outp = F($"out_window_{name}.mp4");
    File.Delete(outp);
    Engine(["-i", F("damaged_h264.mp4"), "-ref", F("ref_h264.mp4"), "-o", outp, "-auto", "-v", "3", .. window]);
    var r = Exec("ffmpeg", "-v", "error", "-i", outp, "-f", "null", "-");
    Check(r.Code == 0, $"{name} decode: " + Tail(r.Err, 500));
    return (int)Num(Stream_(Probe(outp), "video"), "nb_read_frames");
}

void TestScanWindow()
{
    // Offset of the second keyframe (sample 25) inside the damaged file.
    byte[] rd = File.ReadAllBytes(F("ref_h264.mp4")), dd = File.ReadAllBytes(F("damaged_h264.mp4"));
    long Mdat(byte[] d) => Mp4.Boxes(d, 0, d.Length).First(b => b.Type == "mdat").Body;
    var cut = (Video(rd)[25].Offset - Mdat(rd) + Mdat(dd)).ToString(CultureInfo.InvariantCulture);

    int n = ScanFrames("stop0", "-stop", "0");
    Check(n == 50, $"-stop 0 must scan everything, got {n} frames");
    n = ScanFrames("stop50", "-stop", "50");
    Check(n is >= 1 and <= 35, $"-stop 50: expected about half, got {n} frames");
    n = ScanFrames("stopofs", "-stopofs", cut);
    Check(n is >= 23 and <= 26, $"-stopofs {cut}: expected ~25 frames, got {n}");
    n = ScanFrames("startofs", "-startofs", cut);
    Check(n is >= 23 and <= 26, $"-startofs {cut}: expected ~25 frames, got {n}");
    n = ScanFrames("precedence", "-stop", "10", "-stopofs", dd.Length.ToString(CultureInfo.InvariantCulture));
    Check(n == 50, $"-stopofs must override -stop, got {n} frames");
}

// Reference and damaged file are different recordings whose audio track is encoded identically.
// Raw AAC frames are recovered by matching them against the reference audio track (the engine has
// no standalone AAC syntax decoder, so audio that is not in the reference is not recovered).
void TestAacRaw()
{
    string[] Av(string pattern, int freq) => ["-f", "lavfi", "-i", $"{pattern}=size=320x240:rate=25", "-f", "lavfi", "-i", $"sine=frequency={freq}:sample_rate=48000",
        "-t", "2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "fast", "-g", "25", "-c:a", "aac", "-b:a", "128k", "-movflags", "+faststart"];
    Make("ref_aac.mp4", Av("testsrc", 440));
    Make("src_aac.mp4", Av("testsrc2", 440));
    Mp4.StripMoov(F("src_aac.mp4"), F("damaged_aac.mp4"));
    var outp = F("out_aac.mp4");
    File.Delete(outp);
    Has(Engine("-i", F("damaged_aac.mp4"), "-ref", F("ref_aac.mp4"), "-o", outp, "-auto", "-verout", "-v", "3"),
        "verify output container: passed");
    CheckVideo(outp, "h264", 50);
    var info = Probe(outp);
    Check(info.Any(s => s.TryGetProperty("codec_type", out var t) && t.GetString() == "audio"),
        "no audio stream: raw AAC gap recovery not available in this engine");
    var a = Stream_(info, "audio");
    Check(Str(a, "codec_name") == "aac" && Num(a, "sample_rate") == 48000, a.GetRawText());
    Check(Math.Abs(Num(a, "duration") - 2.0) < 0.3, "audio duration " + Num(a, "duration"));
    var r = Exec("ffmpeg", "-v", "error", "-i", outp, "-map", "0:a", "-f", "null", "-");
    var errors = r.Err.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
    Check(r.Code == 0 && errors <= 5, $"audio decode exit {r.Code}, {errors} error lines: {Tail(r.Err, 500)}");

    List<string> Frames(string path)
    {
        var d = File.ReadAllBytes(path);
        return Mp4.Tracks(d).First(t => t.Handler == "soun").Samples.Select(s => Convert.ToHexString(d, (int)s.Offset, s.Size)).ToList();
    }
    var got = Frames(outp).ToHashSet();
    var want = Frames(F("src_aac.mp4"));
    Console.WriteLine($"  info: {want.Count(got.Contains)}/{want.Count} AAC frames recovered byte-exact");
}

// -sim writes the reference sample table, so any payload difference comes from the corrupted reads.
void TestSimCorr()
{
    var src = F("ref_h264.mp4");
    var before = File.ReadAllBytes(src);
    (List<string> Log, byte[] Out) Run(int seed)
    {
        var outp = F("out_simcorr.mp4");
        File.Delete(outp);
        var log = Engine("-i", src, "-ref", src, "-o", outp, "-sim", "-simcorr", seed.ToString(CultureInfo.InvariantCulture), "-corrlvl", "10", "-v", "3");
        var lines = log.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Contains("simcorr ")).ToList();
        Check(lines.Any(l => l.Contains("simcorr enabled")) && lines.Any(l => l.Contains("simcorr block")),
            "simcorr not supported: no 'simcorr enabled'/'simcorr block' log lines");
        var d = File.ReadAllBytes(outp);
        return (lines, Video(d).SelectMany(s => d.AsSpan((int)s.Offset, s.Size).ToArray()).ToArray());
    }
    var a = Run(1234);
    var b = Run(1234);
    var c = Run(99);
    Check(a.Log.SequenceEqual(b.Log) && a.Out.SequenceEqual(b.Out), "same seed gave different log or output");
    Check(!a.Log.SequenceEqual(c.Log), "different seed gave the same block list");
    var clean = Video(before).SelectMany(s => before.AsSpan((int)s.Offset, s.Size).ToArray()).ToArray();
    Check(!a.Out.SequenceEqual(clean), "output identical to the clean payload: corruption not applied");
    Check(File.ReadAllBytes(src).SequenceEqual(before), "input file modified on disk");
}

// Rebuilds the mdat so that every gap between video runs holds two consecutive reference audio chunks.
void TestPcmMultiChunk()
{
    Make("ref_pcm2.mov", ["-f", "lavfi", "-i", "testsrc=size=160x120:rate=25", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000",
        "-t", "2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "fast", "-c:a", "pcm_s16le", "-f", "mov"]);
    MultiChunk("pcm2", "h264");
}

// Rebuilds the mdat of ref_{name}.mov so that every gap between video runs holds two consecutive audio chunks.
void MultiChunk(string name, string codec)
{
    var d = File.ReadAllBytes(F($"ref_{name}.mov"));
    var video = Video(d);
    var chunks = new List<(long Start, long End)>(); // contiguous audio samples = one chunk
    foreach (var s in Mp4.Tracks(d).First(t => t.Handler == "soun").Samples)
        if (chunks.Count > 0 && chunks[^1].End == s.Offset) chunks[^1] = (chunks[^1].Start, s.Offset + s.Size);
        else chunks.Add((s.Offset, s.Offset + s.Size));
    int gaps = chunks.Count / 2;
    Check(gaps >= 1 && video.Count > gaps, $"ffmpeg layout unusable: {chunks.Count} audio chunks, {video.Count} video samples");
    var pairs = chunks.Take(gaps * 2).ToList();

    var mdat = new MemoryStream();
    for (int g = 0; g <= gaps; g++)
    {
        for (int i = video.Count * g / (gaps + 1); i < video.Count * (g + 1) / (gaps + 1); i++)
            mdat.Write(d, (int)video[i].Offset, video[i].Size);
        if (g < gaps)
            foreach (var c in pairs.GetRange(g * 2, 2)) mdat.Write(d, (int)c.Start, (int)(c.End - c.Start));
    }
    File.WriteAllBytes(F($"damaged_multi_{name}.mov"), [.. Ftyp(d), .. Box("mdat", mdat.ToArray())]);
    var outp = F($"out_multi_{name}.mov");
    Repair(F($"damaged_multi_{name}.mov"), F($"ref_{name}.mov"), outp);
    CheckVideo(outp, codec, video.Count);
    SameSamples(F($"ref_{name}.mov"), outp);
    var got = Payload(File.ReadAllBytes(outp), "soun");
    var want = pairs.SelectMany(c => d.AsSpan((int)c.Start, (int)(c.End - c.Start)).ToArray()).ToArray();
    Check(got.SequenceEqual(want), $"audio bytes {got.Length}, expected {want.Length} ({gaps} gaps of two chunks)");
}

// Mono/stereo at 44.1/48 kHz, then two-chunk gaps; video samples and audio bytes must be byte-exact.
void TestPcmLayouts(string name, string codec, string[] vargs, string size)
{
    string[] Args(int ch, int rate, string seconds) => ["-f", "lavfi", "-i", $"testsrc=size={size}:rate=25", "-f", "lavfi", "-i", $"sine=frequency=440:sample_rate={rate}",
        "-t", seconds, .. vargs, "-c:a", "pcm_s16le", "-ac", ch.ToString(), "-f", "mov"];
    var errors = new List<string>(); // one bad layout must not hide the others
    foreach (var (ch, rate) in new[] { (1, 44100), (1, 48000), (2, 44100), (2, 48000) })
        try
        {
            var id = $"{name}_{ch}_{rate}";
            Make($"ref_{id}.mov", Args(ch, rate, "1"));
            if (codec == "dvvideo") Check(File.ReadAllBytes(F($"ref_{id}.mov")).AsSpan().IndexOf("dvcp"u8) >= 0, "fixture is not dvcp");
            Mp4.StripMoov(F($"ref_{id}.mov"), F($"damaged_{id}.mov"));
            var outp = F($"out_{id}.mov");
            Repair(F($"damaged_{id}.mov"), F($"ref_{id}.mov"), outp);
            CheckVideo(outp, codec, 25);
            SameSamples(F($"ref_{id}.mov"), outp);
            var info = Probe(outp);
            Check(info.Any(s => s.TryGetProperty("codec_type", out var t) && t.GetString() == "audio"), "no audio stream");
            var a = Stream_(info, "audio");
            Check(Str(a, "codec_name") == "pcm_s16le" && Num(a, "channels") == ch && Num(a, "sample_rate") == rate && Math.Abs(Num(a, "duration") - 1.0) < 0.05, a.GetRawText());
            byte[] got = Payload(File.ReadAllBytes(outp), "soun"), want = Payload(File.ReadAllBytes(F($"ref_{id}.mov")), "soun");
            Check(got.SequenceEqual(want), $"audio bytes {got.Length}, expected {want.Length}");
        }
        catch (Exception e) { errors.Add($"{ch}ch {rate}: {Tail(e.Message, 300)}"); }
    try
    {
        Make($"ref_{name}_long.mov", Args(2, 48000, "2"));
        MultiChunk($"{name}_long", codec);
    }
    catch (Exception e) { errors.Add($"multi-chunk: {Tail(e.Message, 300)}"); }
    Check(errors.Count == 0, string.Join(" | ", errors));
}

// ---- -qtrc ----------------------------------------------------------------

// hdlr and sample table atoms of every track, without the moov/trak/stbl containers around them.
static byte[] StrayTables(byte[] d, bool co64, params string[] types)
{
    var ms = new MemoryStream();
    void Walk(int start, int end)
    {
        foreach (var b in Mp4.Boxes(d, start, end))
            if (b.Type is "moov" or "trak" or "mdia" or "minf" or "stbl") Walk(b.Body, b.End);
            else if (types.Contains(b.Type))
            {
                if (b.Type != "stco" || !co64) { ms.Write(d, b.Start, b.End - b.Start); continue; }
                int n = (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(b.Body + 4));
                var body = new byte[8 + n * 8];
                BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(4), (uint)n);
                for (int i = 0; i < n; i++)
                    BinaryPrimitives.WriteUInt64BigEndian(body.AsSpan(8 + i * 8), BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(b.Body + 8 + i * 4)));
                ms.Write(Box("co64", body));
            }
    }
    Walk(0, d.Length);
    return ms.ToArray();
}

void TestQtrc()
{
    string[] all = ["hdlr", "stsc", "stco", "stsz", "ctts"];
    foreach (var (refName, shift, co64) in new[] { ("ref_h264.mp4", 0, false), ("ref_h264.mp4", 4096, false), ("ref_h264.mp4", 4096, true), ("ref_pcm.mov", 4096, false) })
    {
        var d = File.ReadAllBytes(F(refName));
        var tables = StrayTables(d, co64, all);
        // The moov becomes an empty free atom of the same size, so the chunk offsets stay valid from the ftyp on.
        var moov = Mp4.Boxes(d, 0, d.Length).First(b => b.Type == "moov");
        "free"u8.CopyTo(d.AsSpan(moov.Start + 4));
        d.AsSpan(moov.Body, moov.End - moov.Body).Clear();
        File.WriteAllBytes(F("synth_qtrc.bin"), [.. new byte[shift], .. d, .. tables]);
        var outp = F("out_qtrc" + Path.GetExtension(refName));
        File.Delete(outp);
        var log = Engine("-i", F("synth_qtrc.bin"), "-ref", F(refName), "-o", outp, "-qtrc", "-verout", "-v", "3");
        Has(log, "QT reconstruction done");
        Has(log, $"filestart={shift}");
        Has(log, "verify output container: passed");
        bool pcm = refName == "ref_pcm.mov";
        CheckVideo(outp, "h264", pcm ? 25 : 50);
        SameSamples(F(refName), outp, ctts: true);
        if (pcm) Check(Payload(File.ReadAllBytes(outp), "soun").SequenceEqual(Payload(File.ReadAllBytes(F(refName)), "soun")), "qtrc audio bytes differ");
    }

    // No tables at all, then only chunk offsets: an error is logged and nothing crashes.
    var src = File.ReadAllBytes(F("damaged_h264.mp4"));
    var partial = StrayTables(File.ReadAllBytes(F("ref_h264.mp4")), false, "hdlr", "stco");
    foreach (var (tail, message) in new[] { (Array.Empty<byte>(), "invalid data - cannot reconstruct"), (partial, "invalid data - cannot reconstruct track") })
    {
        File.WriteAllBytes(F("synth_qtrc_bad.bin"), [.. src, .. tail]);
        var outp = F("out_qtrc_bad.mp4");
        File.Delete(outp);
        var (code, log) = RunEngine("-i", F("synth_qtrc_bad.bin"), "-ref", F("ref_h264.mp4"), "-o", outp, "-qtrc", "-v", "3");
        Check(code is 0 or 1 && !log.Contains("Unhandled exception"), $"crash, exit {code}: {Tail(log)}");
        Has(log, message);
    }
}

// ---- -nfd -----------------------------------------------------------------

void TestNfd()
{
    Make("src_nfd.mp4", ["-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25", "-t", "2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "fast", "-g", "25", "-movflags", "+faststart"]);
    byte[] a = File.ReadAllBytes(F("ref_h264.mp4")), b = File.ReadAllBytes(F("src_nfd.mp4"));
    byte[] Whole(byte[] d, string type) => Mp4.Boxes(d, 0, d.Length).Where(x => x.Type == type).SelectMany(x => d[x.Start..x.End]).ToArray();
    byte[] Samples(byte[] d, int count) => Video(d).Take(count).SelectMany(s => d.AsSpan((int)s.Offset, s.Size).ToArray()).ToArray();
    // Six table atoms in a row, as left behind by the index of a finished clip.
    byte[] atoms = new[] { "stsc", "stco", "stsz", "ctts", "co64", "stsc" }.SelectMany(t => Box(t, new byte[8])).ToArray();

    void Case(string label, byte[] input, bool nfd, params (string Source, int Frames)[] clips)
    {
        File.WriteAllBytes(F("synth_nfd.bin"), input);
        foreach (var old in Directory.GetFiles(fix, "out_nfd*.mp4")) File.Delete(old);
        var outp = F("out_nfd.mp4");
        var log = Engine(["-i", F("synth_nfd.bin"), "-ref", F("ref_h264.mp4"), "-o", outp, "-auto", "-verout", "-v", "3", .. nfd ? new[] { "-nfd" } : []]);
        var files = Directory.GetFiles(fix, "out_nfd*.mp4").Select(Path.GetFileName).Order().ToList();
        var want = clips.Select((_, i) => i == 0 ? "out_nfd.mp4" : $"out_nfd_{i + 1}.mp4").Order().ToList();
        Check(files.SequenceEqual(want), $"{label}: outputs [{string.Join(",", files)}]: {Tail(log)}");
        for (int i = 0; i < clips.Length; i++)
        {
            var path = F(i == 0 ? "out_nfd.mp4" : $"out_nfd_{i + 1}.mp4");
            CheckVideo(path, "h264", clips[i].Frames);
            DecodeClean(path);
            if (clips[i].Source != "") SameSamples(F(clips[i].Source), path);
        }
    }

    (string, int) first = ("ref_h264.mp4", 50), second = ("src_nfd.mp4", 50);
    Case("next file's ftyp", [.. Ftyp(a), .. Whole(a, "mdat"), .. Whole(a, "moov"), .. Ftyp(b), .. Whole(b, "mdat")], true, first, second);
    byte[] joined = [.. Ftyp(a), .. Box("mdat", [.. Samples(a, 50), .. atoms, .. Samples(b, 50)])];
    Case("table atoms", joined, true, first, second);
    Case("without -nfd", joined, false, ("", 100));
    Case("first clip under 30 samples", [.. Ftyp(a), .. Box("mdat", [.. Samples(a, 25), .. atoms, .. Samples(b, 50)])], true, ("", 75));
}

// ---- MPEG-2 longer than the reference --------------------------------------

void TestMpeg2Long()
{
    var errors = new List<string>();
    foreach (var (id, bframes, audio) in new[] { ("ip", "0", false), ("ipb", "2", false), ("pcm", "0", true), ("ipb_pcm", "2", true) })
        try
        {
            string[] Args(string seconds) => ["-f", "lavfi", "-i", "testsrc=size=320x240:rate=25",
                .. audio ? new[] { "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000" } : [],
                "-t", seconds, "-c:v", "mpeg2video", "-b:v", "2M", "-bf", bframes,
                .. audio ? new[] { "-c:a", "pcm_s16le", "-ac", "2" } : [], "-f", "mov"];
            string reference = F($"ref_m2_{id}.mov"), source = F($"src_m2_{id}.mov"), damaged = F($"damaged_m2_{id}.mov"), outp = F($"out_m2_{id}.mov");
            Make($"ref_m2_{id}.mov", Args("1"));
            Make($"src_m2_{id}.mov", Args("2"));
            Mp4.StripMoov(source, damaged);
            Repair(damaged, reference, outp);
            CheckVideo(outp, "mpeg2video", 50);
            DecodeClean(outp);
            SameSamples(source, outp);
            SameTimes(source, outp, Enumerable.Range(0, 50));
            if (audio)
            {
                byte[] got = Payload(File.ReadAllBytes(outp), "soun"), want = Payload(File.ReadAllBytes(source), "soun");
                Check(got.SequenceEqual(want), $"audio bytes {got.Length}, expected {want.Length}");
            }
        }
        catch (Exception e) { errors.Add($"{id}: {Tail(e.Message, 300)}"); }
    Check(errors.Count == 0, string.Join(" | ", errors));
}

// ---- HEVC open GOP ----------------------------------------------------------

void TestHevcOpenGop()
{
    string[] Args(string seconds) => ["-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25", "-t", seconds, "-c:v", "libx265", "-pix_fmt", "yuv420p",
        "-preset", "fast", "-x265-params", "log-level=error:keyint=12:min-keyint=12:scenecut=0:bframes=3:open-gop=1", "-tag:v", "hvc1", "-movflags", "+faststart"];
    Make("ref_cra.mp4", Args("1"));
    Make("src_cra.mp4", Args("3"));
    var d = File.ReadAllBytes(F("src_cra.mp4"));
    var src = Video(d);
    int NalType(Sample s) // first picture NAL of the access unit
    {
        for (long p = s.Offset; p + 6 <= s.Offset + s.Size; p += 4 + BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan((int)p)))
            if (d[p + 4] >> 1 < 32) return d[p + 4] >> 1;
        return -1;
    }
    var types = src.Select(NalType).ToList();
    int cra = types.IndexOf(21), lost = types.FindIndex(30, t => t is 0 or 8); // 0/8: no other picture references it
    Check(cra > 0 && lost > 0, "fixture lacks CRA or non-reference pictures: " + string.Join(",", types));

    var errors = new List<string>();
    void Case(string label, byte[] input, List<int> keep, Action<string> timing)
    {
        try
        {
            File.WriteAllBytes(F("damaged_cra.mp4"), input);
            var outp = F($"out_cra_{label}.mp4");
            Repair(F("damaged_cra.mp4"), F("ref_cra.mp4"), outp);
            var od = File.ReadAllBytes(outp);
            var got = Video(od);
            Check(got.Count == keep.Count, $"samples {got.Count}, expected {keep.Count}");
            for (int i = 0; i < keep.Count; i++)
                Check(od.AsSpan((int)got[i].Offset, got[i].Size).SequenceEqual(d.AsSpan((int)src[keep[i]].Offset, src[keep[i]].Size)), $"payload {i} differs");
            var r = Exec("ffmpeg", "-v", "error", "-i", outp, "-f", "null", "-");
            Check(r.Code == 0, "decode: " + Tail(r.Err, 500));
            var pts = PacketTimes(outp);
            Check(pts.Distinct().Count() == pts.Count, "duplicate presentation timestamps");
            timing(outp);
        }
        catch (Exception e) { errors.Add($"{label}: {Tail(e.Message, 300)}"); }
    }

    var all = Enumerable.Range(0, src.Count).ToList();
    var damaged = File.ReadAllBytes(F("src_cra.mp4"));
    var stripped = Damaged(damaged);
    Case("intact", stripped, all, o => SameTimes(F("src_cra.mp4"), o, all));
    damaged.AsSpan((int)src[lost].Offset, src[lost].Size).Clear();
    var without = all.Where(i => i != lost).ToList();
    Case("lost_frame", Damaged(damaged), without, o => SameTimes(F("src_cra.mp4"), o, without));
    // Head lost: the recording now starts at a CRA, so only the presentation order can be compared.
    var tail = all.Skip(cra).ToList();
    byte[] cut = [.. Ftyp(d), .. Box("mdat", tail.SelectMany(i => d.AsSpan((int)src[i].Offset, src[i].Size).ToArray()).ToArray())];
    Case("starts_at_cra", cut, tail, o =>
    {
        var want = PacketTimes(F("src_cra.mp4"));
        List<int> Order(IEnumerable<double> t) => t.Select((v, i) => (v, i)).OrderBy(x => x.v).Select(x => x.i).ToList();
        List<int> a = Order(PacketTimes(o)), b = Order(tail.Select(i => want[i]));
        Check(a.SequenceEqual(b), $"presentation order wrong from position {a.Zip(b).TakeWhile(p => p.First == p.Second).Count()}");
    });
    Check(errors.Count == 0, string.Join(" | ", errors));

    byte[] Damaged(byte[] bytes)
    {
        File.WriteAllBytes(F("src_cra_tmp.mp4"), bytes);
        Mp4.StripMoov(F("src_cra_tmp.mp4"), F("damaged_cra.mp4"));
        return File.ReadAllBytes(F("damaged_cra.mp4"));
    }
}

// The GUI has no --smoke switch in its contract: alive after 3 s counts as started.
void TestGui()
{
    using var p = Process.Start(new ProcessStartInfo(guiExe!))!;
    bool exited = p.WaitForExit(3000);
    if (!exited) p.Kill(true);
    Check(!exited, $"GUI exited early, code {(exited ? p.ExitCode : 0)}");
}

// Runs the hidden GUI automation mode and returns <outDir>\e2e-result.json after checking exit code, ok and the reports.
(JsonElement Result, string OutDir) RunGui(string mode, string input, string reference)
{
    var outDir = F("gui" + mode);
    if (Directory.Exists(outDir)) Directory.Delete(outDir, true);
    var r = Exec(guiExe!, mode, input, reference, outDir);
    var json = Path.Combine(outDir, "e2e-result.json");
    Check(File.Exists(json), $"{mode} exit {r.Code}, no e2e-result.json (does this GUI have the switch?)");
    using var doc = JsonDocument.Parse(File.ReadAllText(json));
    var result = doc.RootElement.Clone();
    Check(r.Code == 0 && result.GetProperty("ok").GetBoolean(), $"{mode} exit {r.Code}: {Tail(result.GetRawText())}");
    foreach (var name in new[] { "report.html", "logfile.html" })
        Check(new FileInfo(Path.Combine(outDir, name)) is { Exists: true, Length: > 0 }, $"{name} missing or empty");
    return (result, outDir);
}

void TestGuiE2e()
{
    var (_, outDir) = RunGui("--e2e", F("damaged_h264.mp4"), F("ref_h264.mp4"));
    var repaired = Directory.GetFiles(outDir, "*.mp4");
    Check(repaired.Length == 1, "expected one repaired mp4, got " + repaired.Length);
    CheckVideo(repaired[0], "h264", 50);
    SameSamples(F("ref_h264.mp4"), repaired[0]);
}

// Same fixture as scripts/gui-e2e.ps1: about 400 MB, so that the scan is still running when Stop is clicked.
void TestGuiStop()
{
    Make("ref_gui_long.mp4", ["-f", "lavfi", "-i", "testsrc2=size=1920x1080:rate=30,noise=alls=40:allf=t", "-f", "lavfi", "-i", "sine=frequency=440",
        "-t", "5", "-c:v", "libx264", "-preset", "ultrafast", "-b:v", "80M", "-g", "30", "-pix_fmt", "yuv420p", "-c:a", "aac"]);
    Make("src_gui_long.mp4", ["-stream_loop", "7", "-i", F("ref_gui_long.mp4"), "-c", "copy"]);
    using (var source = File.OpenRead(F("src_gui_long.mp4")))
    using (var damaged = File.Create(F("damaged_gui_long.mp4")))
    {
        // A plain mp4 has its moov at the end, so the first 90% is a damaged recording.
        source.CopyTo(damaged);
        damaged.SetLength(source.Length * 9 / 10);
    }
    var (result, _) = RunGui("--e2e-stop", F("damaged_gui_long.mp4"), F("ref_gui_long.mp4"));
    Check(result.TryGetProperty("stopped", out var stopped) && stopped.GetBoolean(), "result does not say stopped: " + Tail(result.GetRawText()));
}

sealed class SkipException(string message) : Exception(message);
