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
    ("prores+pcm", () => TestWithPcm("prores_pcm", "prores", ["-c:v", "prores_ks", "-profile:v", "proxy", "-pix_fmt", "yuv422p10le", "-vendor", "apl0"], "320x240")),
    ("mpeg2+pcm", () => TestWithPcm("mpeg2_pcm", "mpeg2video", ["-c:v", "mpeg2video", "-b:v", "2M"], "320x240")),
    ("dv+pcm", () => TestWithPcm("dv_pcm", "dvvideo", ["-c:v", "dvvideo", "-pix_fmt", "yuv420p"], "720x576")),
    ("qtrc", () => throw new SkipException("QT atom reconstruction: no reliable expected behaviour to assert")),
    ("nfd", () => throw new SkipException("clip splitting needs atoms inside mdat; no verifiable fixture")),
};
int failed = 0, skipped = 0, total = tests.Length;
foreach (var (name, body) in tests) Group(name, body);
if (guiExe is null) Console.WriteLine("SKIP gui smoke (pass --gui <exe>)");
else { total++; Group("gui smoke", TestGui); }
Console.WriteLine($"\n{total - failed - skipped}/{total - skipped} test groups passed, {skipped} skipped");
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
    var d = File.ReadAllBytes(F("ref_pcm2.mov"));
    var video = Video(d);
    var chunks = new List<(long Start, long End)>(); // contiguous audio samples = one chunk
    foreach (var s in Mp4.Tracks(d).First(t => t.Handler == "soun").Samples)
        if (chunks.Count > 0 && chunks[^1].End == s.Offset) chunks[^1] = (chunks[^1].Start, s.Offset + s.Size);
        else chunks.Add((s.Offset, s.Offset + s.Size));
    int gaps = chunks.Count / 2;
    if (gaps < 1 || video.Count <= gaps) throw new SkipException($"ffmpeg layout unusable: {chunks.Count} audio chunks, {video.Count} video samples");
    var pairs = chunks.Take(gaps * 2).ToList();

    var mdat = new MemoryStream();
    for (int g = 0; g <= gaps; g++)
    {
        for (int i = video.Count * g / (gaps + 1); i < video.Count * (g + 1) / (gaps + 1); i++)
            mdat.Write(d, (int)video[i].Offset, video[i].Size);
        if (g < gaps)
            foreach (var c in pairs.GetRange(g * 2, 2)) mdat.Write(d, (int)c.Start, (int)(c.End - c.Start));
    }
    using (var f = File.Create(F("damaged_pcm2.mov")))
    {
        var ftyp = Mp4.Boxes(d, 0, d.Length).First(b => b.Type == "ftyp");
        f.Write(d, ftyp.Start, ftyp.End - ftyp.Start);
        WriteBE(f, (uint)(mdat.Length + 8));
        f.Write("mdat"u8);
        mdat.WriteTo(f);
    }
    var outp = F("out_pcm2.mov");
    File.Delete(outp);
    Has(Engine("-i", F("damaged_pcm2.mov"), "-ref", F("ref_pcm2.mov"), "-o", outp, "-auto", "-verout", "-v", "3"),
        "verify output container: passed");
    CheckVideo(outp, "h264", video.Count);
    var od = File.ReadAllBytes(outp);
    var got = Mp4.Tracks(od).First(t => t.Handler == "soun").Samples.SelectMany(s => od.AsSpan((int)s.Offset, s.Size).ToArray()).ToArray();
    var want = pairs.SelectMany(c => d.AsSpan((int)c.Start, (int)(c.End - c.Start)).ToArray()).ToArray();
    Check(got.SequenceEqual(want), $"audio bytes {got.Length}, expected {want.Length} ({gaps} gaps of two chunks)");
}

void TestWithPcm(string name, string codec, string[] vargs, string size)
{
    try
    {
        Make($"ref_{name}.mov", ["-f", "lavfi", "-i", $"testsrc=size={size}:rate=25", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000",
            "-t", "1", .. vargs, "-c:a", "pcm_s16le", "-ac", "2", "-f", "mov"]);
    }
    catch (Exception e) { throw new SkipException("ffmpeg cannot create fixture: " + Tail(e.Message, 300)); }
    Mp4.StripMoov(F($"ref_{name}.mov"), F($"damaged_{name}.mov"));
    var outp = F($"out_{name}.mov");
    File.Delete(outp);
    Has(Engine("-i", F($"damaged_{name}.mov"), "-ref", F($"ref_{name}.mov"), "-o", outp, "-auto", "-verout", "-v", "3"),
        "verify output container: passed");
    CheckVideo(outp, codec, 25);
    var info = Probe(outp);
    Check(info.Any(s => s.TryGetProperty("codec_type", out var t) && t.GetString() == "audio"), "no audio stream");
    var a = Stream_(info, "audio");
    Check(Str(a, "codec_name") == "pcm_s16le" && Num(a, "channels") == 2 && Math.Abs(Num(a, "duration") - 1.0) < 0.1, a.GetRawText());
}

// The GUI has no --smoke switch in its contract: alive after 3 s counts as started.
void TestGui()
{
    using var p = Process.Start(new ProcessStartInfo(guiExe!))!;
    bool exited = p.WaitForExit(3000);
    if (!exited) p.Kill(true);
    Check(!exited, $"GUI exited early, code {(exited ? p.ExitCode : 0)}");
}

sealed class SkipException(string message) : Exception(message);
