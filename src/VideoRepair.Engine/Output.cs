using System.Diagnostics;

namespace VideoRepair.Engine;

internal sealed partial class Engine
{
    private static readonly byte[] StartCode = [0, 0, 0, 1];

    private bool WriteOutputs()
    {
        if (_samples.Count == 0)
        {
            log.Log(Level.Info, "nothing to dump");
            return true;
        }
        string videoPath = opts.Str("ov"), audioPath = opts.Str("oa");
        var clips = Clips();
        foreach (string p in clips.Select(c => c.Path).Append(videoPath).Append(audioPath))
        {
            if (!SamePath(p, _inputPath) && !SamePath(p, _refPath)) continue;
            log.Log(Level.Error, $"QTCreate: cannot create file {p}: output would overwrite the input or the reference");
            return false;
        }

        FileStream? rawVideo = null, rawAudio = null;
        Mp4StreamWriter? writer = null;
        string outPath = "";
        bool complete = false;
        _writeTotal = _samples.Sum(s => s.Size);
        try
        {
            if (videoPath != "" && (rawVideo = Open("cannot open raw video output", videoPath, CreateRaw)) is null) return false;
            if (audioPath != "" && (rawAudio = Open("cannot open raw audio output", audioPath, CreateRaw)) is null) return false;
            if (rawVideo is not null && _videoCodec is "avc1" or "hvc1" && _samples.Exists(s => s.IsVideo)) WriteParameterSets(rawVideo);
            uint timescale = _ref.MovieTimescale != 0 ? _ref.MovieTimescale : 1000;
            foreach (var (path, samples) in clips)
            {
                if (path != clips[0].Path) log.Log(Level.Info, $"next clip: {path}");
                var tracks = MakeTracks(samples);
                (writer, outPath, complete) = (null, path, false);
                if (path != "" && (writer = Open("QTCreate: cannot create file", path, p => new Mp4StreamWriter(p, timescale, _ref.Ftyp, tracks))) is null) return false;

                CopySamples(samples, tracks, writer, rawVideo, rawAudio);
                writer?.Complete();
                // Closed here so that a failed final flush is reported.
                writer?.Dispose();
                complete = true;
            }
            rawVideo?.Dispose();
            rawAudio?.Dispose();
            log.Log(Level.Info, "dump completed");
            return true;
        }
        catch (Exception e) when (IsFileError(e))
        {
            log.Log(Level.Error, $"write error: {e.Message}");
            return false;
        }
        finally
        {
            foreach (var d in new IDisposable?[] { writer, rawVideo, rawAudio })
            {
                try { d?.Dispose(); }
                catch (IOException) { /* the failed write is already reported */ }
            }
            // Without its moov the new file is unplayable, so do not leave it behind.
            if (writer is not null && !complete)
            {
                try { File.Delete(outPath); }
                catch (Exception e) when (IsFileError(e)) { log.Log(Level.Warning, $"cannot delete incomplete file {outPath}: {e.Message}"); }
            }
        }
    }

    /// <summary>Samples of every output file. Without -nfd there is one; later clips get _2, _3... before the extension.</summary>
    private List<(string Path, List<SampleRec> Samples)> Clips()
    {
        string path = opts.Str("o");
        var clips = new List<(string, List<SampleRec>)>();
        int start = 0;
        foreach (int end in _clipStarts.Append(_samples.Count))
        {
            if (end <= start || end > _samples.Count) continue;
            string name = path == "" || clips.Count == 0 ? path
                : Path.Combine(Path.GetDirectoryName(path) ?? "", $"{Path.GetFileNameWithoutExtension(path)}_{clips.Count + 1}{Path.GetExtension(path)}");
            clips.Add((name, _clipStarts.Count == 0 ? _samples : _samples.GetRange(start, end - start)));
            start = end;
        }
        return clips;
    }

    private long _writeTotal, _written;

    private static FileStream CreateRaw(string path) =>
        new(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20, FileOptions.SequentialScan);

    private T? Open<T>(string error, string path, Func<string, T> create) where T : class
    {
        try
        {
            return create(path);
        }
        catch (Exception e) when (IsFileError(e))
        {
            log.Log(Level.Error, $"{error} {path}: {e.Message}");
            return null;
        }
    }

    /// <summary>Output tracks: the video track first when present, then the audio tracks.</summary>
    private List<OutTrack> MakeTracks(List<SampleRec> samples)
    {
        var tracks = new List<OutTrack>();
        int videoCount = samples.Count(s => s.IsVideo);
        if (videoCount > 0)
        {
            var v = _ref.Video;
            bool avc = _videoCodec == "avc1", hevc = _videoCodec == "hvc1";
            tracks.Add(new OutTrack
            {
                IsVideo = true,
                // hev1 keeps its name: it allows the in-band parameter sets that such samples may contain.
                Fourcc = avc || (hevc && _refVideoFourcc != "hev1") || _refVideoFourcc == "" ? _videoCodec : _refVideoFourcc,
                Timescale = _videoTimescale,
                Width = _width != 0 ? _width : 640,
                Height = _height != 0 ? _height : 480,
                Avcc = avc && v?.Avcc is { } a ? a.Raw : [],
                Hvcc = hevc && v?.Hvcc is { } h ? h.Raw : [],
                Colr = v?.Colr ?? [],
                Esds = v?.Esds ?? [],
                Matrix = v?.Matrix ?? [],
                Stts = v is not null && v.Stts.Sum(s => (long)s.Count) == videoCount ? v.Stts : null,
            });
        }
        if (samples.Count > videoCount)
        {
            int count = Math.Max(Math.Max(1, _audioTracks), samples.Max(s => s.Track) + 1);
            for (int i = 0; i < count; i++)
            {
                var a = i < _ref.Audio.Count ? _ref.Audio[i] : _ref.Audio.FirstOrDefault();
                if (a?.Fourcc != _audioCodec) a = null; // -af: the codec data of another format does not apply
                tracks.Add(new OutTrack
                {
                    IsVideo = false,
                    Fourcc = _audioCodec,
                    Timescale = (uint)_rate,
                    Channels = _channels,
                    Bits = _bits,
                    Rate = _rate,
                    Enda = a?.Enda ?? 0,
                    LpcmFlags = a?.LpcmFlags ?? 0,
                    Esds = a?.Esds ?? [],
                    AudioExtra = a?.AudioExtra ?? [],
                });
            }
        }
        return tracks;
    }

    private void CopySamples(List<SampleRec> samples, List<OutTrack> tracks, Mp4StreamWriter? writer, FileStream? rawVideo, FileStream? rawAudio)
    {
        bool annexB = _videoCodec is "avc1" or "hvc1";
        int firstAudio = tracks[0].IsVideo ? 1 : 0, audioCount = tracks.Count - firstAudio;
        long frame = PcmFrame;
        bool pcm = IsPcm;
        // stsz entries are 32-bit, so an oversized PCM run is stored as several samples.
        long maxPiece = Math.Max(1, (1L << 30) / frame) * frame;

        long total = _writeTotal, lastLog = Stopwatch.GetTimestamp();
        foreach (var s in samples)
        {
            ct.ThrowIfCancellationRequested();
            if (s.IsVideo)
            {
                Copy(s.Ofs, s.Size, writer, annexB ? null : rawVideo);
                if (annexB && rawVideo is not null) WriteAnnexB(rawVideo, s);
                writer?.EndSample(tracks[0], (uint)s.Size, _videoDelta, s.Ctts, s.Sync);
            }
            else
            {
                var track = tracks[firstAudio + (s.Track >= 0 && s.Track < audioCount ? s.Track : 0)];
                for (long ofs = s.Ofs, end = s.Ofs + s.Size, n; ofs < end; ofs += n)
                {
                    n = Math.Min(end - ofs, maxPiece);
                    Copy(ofs, n, writer, rawAudio);
                    writer?.EndSample(track, (uint)n, _audioCodec == "mp4a" ? 1024 : pcm ? (uint)Math.Max(1, n / frame) : 1, 0);
                }
            }
            _written += s.Size;
            Progress(50 + 50.0 * _written / total);
            if (Stopwatch.GetElapsedTime(lastLog).TotalSeconds < 1) continue;
            lastLog = Stopwatch.GetTimestamp();
            log.Log(Level.Debug, $"progress ofs={_written,12} - {_written * 100.0 / total:F1}%");
        }
    }

    private void Copy(long ofs, long size, Mp4StreamWriter? writer, FileStream? raw)
    {
        if (writer is null && raw is null) return;
        while (size > 0)
        {
            var s = _side.Get(ofs, 1);
            if (s.IsEmpty) throw new EndOfStreamException("unexpected end of input file");
            if (s.Length > size) s = s[..(int)size];
            writer?.Append(s);
            raw?.Write(s);
            ofs += s.Length;
            size -= s.Length;
        }
    }

    private void WriteParameterSets(FileStream f)
    {
        IEnumerable<byte[]?>? sets = _videoCodec == "avc1" ? new[] { _ref.Video?.Avcc?.Sps, _ref.Video?.Avcc?.Pps } : _ref.Video?.Hvcc?.Nalus;
        foreach (var ps in sets ?? [])
        {
            if (ps is null) continue;
            f.Write(StartCode);
            f.Write(ps);
        }
    }

    private void WriteAnnexB(FileStream f, SampleRec s)
    {
        int prefix = (_videoCodec == "avc1" ? _ref.Video?.Avcc?.LengthSize : _ref.Video?.Hvcc?.LengthSize) ?? 4;
        long p = s.Ofs, end = s.Ofs + s.Size;
        while (p + prefix <= end)
        {
            var h = _side.Get(p, prefix);
            if (h.Length < prefix) throw new EndOfStreamException("unexpected end of input file");
            long len = 0;
            foreach (byte b in h[..prefix]) len = len << 8 | b;
            p += prefix;
            if (len <= 0 || p + len > end) break;
            f.Write(StartCode);
            Copy(p, len, null, f);
            p += len;
        }
    }

    // -- Verification -----------------------------------------------------------------

    private void VerifySamples()
    {
        log.Log(Level.Info, "verifying samples by reference...");
        if (!_ref.Ok)
        {
            log.Log(Level.Info, "*** CHECK: FAILED - no reffile!");
            return;
        }
        long videoTotal = _ref.VideoSamples.Length, audioTotal = _ref.Audio.Sum(a => a.Samples().LongCount());
        long video = CountMatches(_ref.VideoSamples, _samples.Where(s => s.IsVideo));
        long audio = CountMatches(_ref.Audio.SelectMany(a => a.Samples()), _samples.Where(s => !s.IsVideo));
        double rate = (videoTotal > 0 ? 50.0 * video / videoTotal : 0) + (audioTotal > 0 ? 50.0 * audio / audioTotal : 0);
        log.Log(Level.Info, $"video sample matches: {video} of {videoTotal}");
        log.Log(Level.Info, $"audio sample matches: {audio} of {audioTotal}");
        log.Log(Level.Info, $"repair rate: {rate:F1}");
        log.Log(Level.Info, "verify complete");
    }

    /// <summary>Counts recovered samples whose offset also appears in the reference, walking both lists once.</summary>
    private static long CountMatches(IEnumerable<SampleRec> reference, IEnumerable<SampleRec> got)
    {
        using var r = reference.GetEnumerator();
        if (!r.MoveNext()) return got.LongCount();
        long matches = 0;
        foreach (var g in got)
        {
            while (r.Current.Ofs < g.Ofs)
                if (!r.MoveNext()) return matches;
            if (r.Current.Ofs != g.Ofs) continue;
            matches++;
            if (!r.MoveNext()) return matches;
        }
        return matches;
    }

    private void VerifyOutput()
    {
        if (opts.Str("o") == "") log.Log(Level.Info, "verify output container: skipped (no output file)");
        else if (_samples.Count == 0) VerifyOutput(opts.Str("o"));
        else foreach (var (path, _) in Clips()) VerifyOutput(path);
    }

    private void VerifyOutput(string path)
    {
        RefFile o;
        try
        {
            if (new FileInfo(path).Length == 0) throw new IOException();
            o = Mp4Reader.Parse(path);
        }
        catch (Exception e) when (IsFileError(e))
        {
            log.Log(Level.Error, $"verify output container: failed file={path} reason=empty_or_unreadable");
            return;
        }
        if (o.Tracks.Count == 0)
        {
            log.Log(Level.Error, $"verify output container: failed file={path} reason=parse_failed");
            return;
        }
        long total = 0, bad = 0;
        for (int t = 0; t < o.Tracks.Count; t++)
        {
            long index = 0;
            foreach (var s in o.Tracks[t].Samples())
            {
                index++;
                total++;
                if (s.Size >= 1 && s.Ofs > 0 && s.Ofs <= o.Size - s.Size) continue;
                if (++bad <= 10)
                    log.Log(Level.Warning, $"verify output invalid sample: track={t + 1} sample={index} ofs={s.Ofs} size={s.Size} file_size={o.Size}");
            }
        }
        log.Log(Level.Info, $"verify output container: {(bad == 0 ? "passed" : "failed")} file={path}");
        log.Log(Level.Info, $"verify output samples readable: {total - bad} of {total}");
        if (_ref.Ok) VerifyAgainstReference(o);
        else log.Log(Level.Info, "verify output format: skipped (no reference)");

        if (o.Video is not null && o.Audio.Count > 0)
        {
            double v = Ms(o.Video), a = o.Audio.Max(Ms), diff = Math.Abs(v - a);
            log.Log(Level.Info, $"verify output duration: video={Math.Round(v + 0.5)}ms audio={Math.Round(a + 0.5)}ms diff={Math.Round(diff + 0.5)}ms");
            if (v > 0 && a > 0 && diff > 500) log.Log(Level.Warning, "verify output duration warning: video/audio diff exceeds 500ms");
        }
        log.Log(Level.Info, "verify output complete");

        static double Ms(RefTrack t) => t.Timescale != 0 ? t.Duration * 1000.0 / t.Timescale : 0;
    }

    private void VerifyAgainstReference(RefFile o)
    {
        int checks = 0, preserved = 0;
        if (o.Video is { } ov && _ref.Video is { } rv)
        {
            Check("video codec", rv.Fourcc, ov.Fourcc);
            Check("video width", rv.Width, ov.Width);
            Check("video height", rv.Height, ov.Height);
            Check("video media timescale", rv.Timescale, ov.Timescale);
            Check("video sample duration", rv.Delta, ov.Delta);
        }
        Check("audio track count", _ref.Audio.Count, o.Audio.Count);
        foreach (var (a, b) in _ref.Audio.Zip(o.Audio))
        {
            Check("audio codec", a.Fourcc, b.Fourcc);
            Check("audio channels", a.Channels, b.Channels);
            Check("audio sample rate", a.Rate, b.Rate);
            Check("audio sample bits", a.Bits, b.Bits);
            Check("audio fixed sample size", a.FixedSize, b.FixedSize);
        }
        int timing = 0;
        foreach (var t in o.Tracks)
        {
            long count = t.Stts.Sum(s => (long)s.Count), duration = t.Stts.Sum(s => (long)s.Count * s.Value);
            if (count == t.SampleCount && Math.Abs(duration - t.Duration) < 2 && t.Stts.All(s => s.Count > 0 && s.Value > 0)) timing++;
            else log.Log(Level.Warning, $"verify output timing warning: track={t.Handler}");
        }
        log.Log(Level.Info, $"verify output format: {(preserved == checks ? "passed" : "warning")} checks={checks} preserved={preserved}");
        log.Log(Level.Info, $"verify output timing: {(timing == o.Tracks.Count ? "passed" : "warning")} checks={timing}/{o.Tracks.Count}");

        void Check<T>(string name, T a, T b) where T : IEquatable<T>
        {
            checks++;
            if (a.Equals(b)) preserved++;
            else log.Log(Level.Warning, $"verify output format warning: {name} differs ref={a} out={b}");
        }
    }
}
