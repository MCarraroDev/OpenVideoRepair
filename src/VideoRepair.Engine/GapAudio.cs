namespace VideoRepair.Engine;

/// <summary>Recovery of the audio that lies between two video chunks.</summary>
internal sealed partial class Engine
{
    private const int SequenceLookAhead = 64;
    private const int PcmBlock = 256; // audio frames judged together by LooksLikePcm

    private int _gapIndex; // next entry of _ref.Gaps expected in the input
    private FrameDictionary? _aac;
    private long _aacFrames, _aacMissed;
    private bool _pcmLayoutKnown;

    private bool IsPcm => _audioCodec is "sowt" or "twos" or "in24" or "in32" or "fl32" or "fl64" or "lpcm" or "raw ";
    private long PcmFrame => Math.Max(1, (long)(_bits / 8) * _channels);
    private bool FillGaps => !_pcmFilter && !_aacFilter;

    private IEnumerable<GapChunk> Entries(GapRun run) => _ref.Gaps.Skip(run.First).Take(run.Count);

    private void PrepareGapAudio()
    {
        _pcmLayoutKnown = IsPcm && FillGaps && _ref.Gaps.Exists(g => g.Track >= 0);
        if (_audioCodec != "mp4a" || !FillGaps || _ref.Audio.Count == 0 || _ref.Audio[0].Fourcc != "mp4a") return;
        try
        {
            _aac = new FrameDictionary(_refPath, _ref, ct);
            log.Log(Level.Debug, $"reference audio frames indexed: {_aac.Count}");
        }
        catch (Exception e) when (IsFileError(e))
        {
            log.Log(Level.Warning, $"cannot read reference audio frames: {e.Message}");
        }
    }

    private void ReportGapAudio()
    {
        if (_aacFrames > 0) log.Log(Level.Info, $"AAC frames recovered: {_aacFrames}");
        if (_aacMissed > 0) log.Log(Level.Warning, $"AAC: {_aacMissed} bytes between video samples match no reference frame and were not recovered");
    }

    /// <summary>
    /// Consumes audio that starts exactly at pos, where a video chunk has just ended, and returns the position after it.
    /// Going by the reference layout also keeps audio bytes that imitate video headers away from the scanner.
    /// </summary>
    private long TakeAudio(long pos, long end, Func<long, bool> videoAt)
    {
        if (!FillGaps || pos >= end || pos > _stop || videoAt(pos)) return pos;
        if (IsPcm)
        {
            foreach (var run in ExpectedRuns(end - pos, SequenceLookAhead))
            {
                long next = pos + run.Total;
                if (next != end && !videoAt(next)) continue;
                EmitRun(run, pos);
                return next;
            }
        }
        else if (_aac is not null)
        {
            while (pos < end && pos <= _stop && _aac.Match(Frame(pos, end), out int track) is > 0 and var size)
            {
                AddAac(pos, size, track);
                pos += size;
            }
        }
        return pos;
    }

    /// <summary>Recovers audio lying between two video runs; trailing when end is not the start of a video sample.</summary>
    private void GapAudio(long start, long end, bool trailing = false)
    {
        if (trailing && IsPcm) end = Math.Min(end, _stop);
        if (start <= 0 || end - start <= 30 || start > _stop || !FillGaps) return;
        if (IsPcm) GapPcm(start, end, trailing);
        else if (_audioCodec == "mp4a") GapAac(start, end);
    }

    // -- PCM ------------------------------------------------------------------------

    /// <summary>
    /// Reference runs that may explain a gap: one or more chunks from the current position of the sequence, then every
    /// distinct run, for inputs that lost chunks or are longer than the reference.
    /// </summary>
    private IEnumerable<GapRun> ExpectedRuns(long max, int lookAhead)
    {
        long sum = 0;
        for (int i = _gapIndex; i < _ref.Gaps.Count && i - _gapIndex < lookAhead; i++)
        {
            sum += _ref.Gaps[i].Size;
            if (sum > max) break;
            yield return new GapRun(_gapIndex, i - _gapIndex + 1, sum);
        }
        foreach (var run in _ref.GapKinds.Take(32))
            if (run.Total <= max) yield return run;
    }

    private void EmitRun(GapRun run, long pos)
    {
        foreach (var g in Entries(run))
        {
            if (g.Track >= 0) AddPcm(pos, g.Size, g.Track);
            pos += g.Size;
        }
        if (run.First != _gapIndex)
        {
            // Out of step with the reference: continue after the next run of the same length.
            int from = _ref.GapRuns.FindIndex(r => r.First >= _gapIndex);
            int k = from < 0 ? -1 : _ref.GapRuns.FindIndex(from, Math.Min(SequenceLookAhead, _ref.GapRuns.Count - from), r => r.Total == run.Total);
            if (k < 0) return;
            run = _ref.GapRuns[k];
        }
        _gapIndex = run.First + run.Count;
    }

    private void AddPcm(long ofs, long size, int track)
    {
        if (AddAudio(ofs, size, _ref.Audio.Count > 1 ? track : -1)) log.Log(Level.Debug, $"audio at {ofs}  size={size}");
    }

    private void GapPcm(long start, long end, bool trailing)
    {
        long gap = end - start, whole = gap - gap % PcmFrame;
        if (_ref.Gaps.Count == 0)
        {
            AddPcm(start, whole, 0);
            return;
        }
        foreach (var run in ExpectedRuns(gap, int.MaxValue))
        {
            if (run.Total != gap) continue;
            EmitRun(run, start);
            return;
        }

        // Not a whole number of chunks: damaged video, a cut file or the edge of the scan window.
        long aligned = trailing ? start : end - whole;
        if (_ref.Audio.Count == 1 && LooksLikePcm(aligned, whole))
        {
            AddPcm(aligned, whole, 0);
            return;
        }
        var next = NextRun();
        if (next.Total > gap) return;
        bool inside = start == _from; // the window opens somewhere inside a chunk, so only the end is a boundary
        bool both = !inside && gap >= 2 * next.Total;
        if (both && RunLooksLikePcm(next, start))
        {
            EmitRun(next, start);
            next = NextRun();
        }
        if (!trailing && next.Total <= gap && RunLooksLikePcm(next, end - next.Total)) EmitRun(next, end - next.Total);
        else if (!inside && !both && RunLooksLikePcm(next, start)) EmitRun(next, start);
    }

    private GapRun NextRun()
    {
        int k = _ref.GapRuns.FindIndex(r => r.First >= _gapIndex);
        return k >= 0 ? _ref.GapRuns[k] : _ref.GapKinds[0];
    }

    private bool RunLooksLikePcm(GapRun run, long pos)
    {
        bool any = false;
        foreach (var g in Entries(run))
        {
            if (g.Track >= 0 && !LooksLikePcm(pos, g.Size)) return false;
            any |= g.Track >= 0;
            pos += g.Size;
        }
        return any;
    }

    /// <summary>
    /// Neighbouring audio samples rarely differ by more than 40% of full scale; in compressed video about two thirds do.
    /// Each block is judged alone, so that a short stretch of video cannot hide in a long run of audio.
    /// </summary>
    private bool LooksLikePcm(long ofs, long len)
    {
        const int Threshold = 13107;
        int bytes = _bits / 8, step = (int)PcmFrame;
        if (len < step) return false;
        if (bytes < 2) return true; // shortcut: 8-bit audio is not checked, add a threshold for it if noise shows up
        var a = _ref.Audio.FirstOrDefault();
        uint flags = a?.LpcmFlags ?? 0;
        bool isFloat = _audioCodec is "fl32" or "fl64" || (_audioCodec == "lpcm" && (flags & 1) != 0);
        bool little = _audioCodec switch { "sowt" => true, "lpcm" => (flags & 2) == 0, _ => a?.Enda == 1 };
        int hi = little ? bytes - 1 : 0, lo = little ? bytes - 2 : 1;
        for (long end = ofs + len; ofs + step <= end;)
        {
            int n = (int)Math.Min(PcmBlock, (end - ofs) / step), jumps = 0, prev = 0;
            var s = _side.Get(ofs, n * step);
            if (s.Length < n * step) return false;
            for (int i = 0; i < n; i++)
            {
                int v = (short)(s[i * step + hi] << 8 | s[i * step + lo]);
                // The top exponent bit means a value of 2 or more, which no float audio contains.
                if (isFloat ? (v & 0x4000) != 0 : i > 0 && Math.Abs(v - prev) >= Threshold) jumps++;
                prev = v;
            }
            if (n >= 16 && jumps * 5 > n * 2) return false;
            ofs += n * step;
        }
        return true;
    }

    // -- AAC ------------------------------------------------------------------------

    private ReadOnlySpan<byte> Frame(long pos, long end)
    {
        var s = _side.Get(pos, FrameDictionary.MaxFrame);
        return s.Length > end - pos ? s[..(int)(end - pos)] : s;
    }

    private void AddAac(long pos, int size, int track)
    {
        if (!AddAudio(pos, size, _ref.Audio.Count > 1 ? track : -1)) return;
        _aacFrames++;
        log.Log(Level.Debug, $"AAC   at {pos}  size={size}");
    }

    /// <summary>Splits a gap into frames known from the reference; whatever lies between them is searched for ADTS.</summary>
    private void GapAac(long start, long end)
    {
        long unknown = start, limit = Math.Min(end, _stop + 1);
        for (long pos = start; _aac is { Count: > 0 } && pos < limit;)
        {
            int size = _aac.Match(Frame(pos, end), out int track);
            // A very short frame away from the others could be a coincidence unless it is followed by another one.
            bool safe = size >= 8 || pos == unknown || pos + size == end;
            if (size > 0 && !safe) safe = _aac.Match(Frame(pos + size, end), out _) > 0;
            if (size == 0 || !safe)
            {
                pos++;
                continue;
            }
            GapAdts(unknown, pos, limit);
            AddAac(pos, size, track);
            unknown = pos += size;
        }
        GapAdts(unknown, end, limit);
    }

    /// <summary>Adds the ADTS frames of [start, end) that begin before limit.</summary>
    private void GapAdts(long start, long end, long limit)
    {
        long missed = Math.Max(0, Math.Min(end, limit) - start);
        for (long pos = start; (pos = _side.Find([0xFF], pos, Math.Min(end - 6, limit))) >= 0;)
        {
            var h = _side.Get(pos, 7);
            int len = h.Length < 7 ? 0 : ((h[3] & 3) << 11) | (h[4] << 3) | (h[5] >> 5);
            // Raw AAC contains stray sync words, so a frame must also end at the gap end or at another sync word.
            if (len < 7 || pos + len > end || !IsAdtsSync(h) || (pos + len < end && !IsAdtsSync(Peek(pos + len, 2))))
            {
                pos++;
                continue;
            }
            AddAac(pos, len, 0);
            missed -= len;
            pos += len;
        }
        _aacMissed += Math.Max(0, missed);
    }

    /// <summary>12-bit sync word plus the two layer bits, which are always 0 in ADTS.</summary>
    private static bool IsAdtsSync(ReadOnlySpan<byte> s) => s.Length >= 2 && s[0] == 0xFF && (s[1] & 0xF6) == 0xF0;
}
