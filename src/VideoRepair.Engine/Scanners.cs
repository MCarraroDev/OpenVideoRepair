using System.Buffers;
using System.Buffers.Binary;

namespace VideoRepair.Engine;

internal sealed partial class Engine
{
    private const int MaxChain = 0x2000000;

    private static readonly SearchValues<byte> ZeroByteSearch = SearchValues.Create(new byte[] { 0 });

    private static ReadOnlySpan<byte> CrmMagic => [0xFF, 0x11, 0x00, 0x10];

    private readonly record struct Nal(long Pos, long End, int Type, bool IsVcl, bool NewPicture, H264Slice Slice);

    private readonly List<Nal> _nals = [];
    private readonly List<(int First, int Last)> _units = [];

    // H.264 picture order state
    private H264Sps? _sps;
    private int _prevPocLsb;
    private long _prevPocMsb;
    private bool _pocValid;
    private int _pocCounter;

    private int _pocAgreed; // samples whose computed offset equals the reference, -1 once they differ too early

    // HEVC picture order state
    private HevcSps? _hevcSps;
    private readonly List<HevcPps> _hevcPps = [];

    private void Scan()
    {
        if (_videoCodec == "" && !_canonCrm) _videoCodec = "avc1";
        PrepareGapAudio();
        PrepareClipSplit();
        if (_canonCrm) ScanCrm();
        else if (_canonRepi && (_videoCodec == "hvc1" || _refVideoFourcc == "hvc1")) ScanRepi();
        else
        {
            switch (_videoCodec)
            {
                case "avc1": ScanAvc(); break;
                case "hvc1": ScanHevc(); break;
                case "apch" or "apcn" or "apcs" or "apco" or "ap4h" or "ap4x": ScanProRes(); break;
                case "MPG2": ScanMpeg2(); break;
                case "jpeg": ScanJpeg(); break;
                case "dvc ": ScanDv(); break;
                case "icod" or "mp4v": log.Log(Level.Warning, $"scanner {_videoCodec}: supporto parziale nel clone"); break;
                default: log.Log(Level.Warning, $"nessuno scanner per codec {_videoCodec}"); break;
            }
        }
    }

    private void DefaultSize(int width, int height)
    {
        if (_width == 0) _width = width;
        if (_height == 0) _height = height;
    }

    // -- AVC / HEVC ---------------------------------------------------------------

    /// <summary>
    /// Next position whose big-endian length prefix is in 1..maxLen, or -1. Every accepted length has a zero
    /// first byte, so the search is a vectorised IndexOf plus a jump over zero-filled areas.
    /// </summary>
    private long NextLengthPrefix(long pos, long limit, int header, uint maxLen)
    {
        while (pos + header <= limit)
        {
            var s = _scan.Get(pos, header);
            if (s.Length < header) return -1;
            int last = (int)Math.Min(s.Length, limit - pos) - header;
            int i = 0;
            while (i <= last)
            {
                int zero = s[i..(last + 1)].IndexOfAny(ZeroByteSearch);
                if (zero < 0)
                {
                    i = last + 1;
                    break;
                }
                i += zero;
                uint len = s.U32(i);
                if (len == 0)
                {
                    int next = s[(i + 4)..].IndexOfAnyExcept(ZeroByteSearch);
                    i = next < 0 ? Math.Max(i + 1, s.Length - 3) : i + next + 1;
                }
                else if (len <= maxLen) return pos + i;
                else i++;
            }
            pos += i;
        }
        return -1;
    }

    private bool ReadAvcNal(long pos, long limit, out Nal nal)
    {
        nal = default;
        if (pos + 5 > limit) return false;
        var s = Peek(pos, 5);
        if (s.Length < 5) return false;
        uint len = s.U32(0);
        byte header = s[4];
        if (len is < 1 or > 1_500_000 || pos + 4 + len > limit || !H264.ValidNal(header, len)) return false;
        int type = header & 0x1F;
        bool vcl = type is 1 or 5;
        H264Slice slice = default;
        if (vcl)
        {
            int n = (int)Math.Min(len, H264.SliceHeaderBytes);
            var body = Peek(pos + 4, n);
            slice = H264.ParseSlice(body[..Math.Min(n, body.Length)], type, _sps);
            // An IDR picture is always a reference and contains only I or SI slices.
            if (type == 5 && slice.Ok && ((header & 0x60) == 0 || slice.SliceType is not (2 or 4 or 7 or 9))) return false;
        }
        nal = new Nal(pos, pos + 4 + len, type, vcl, slice.FirstMb == 0, slice);
        return true;
    }

    private bool ReadHevcNal(long pos, long limit, out Nal nal)
    {
        nal = default;
        if (pos + 6 > limit) return false;
        var s = Peek(pos, 7);
        if (s.Length < 6) return false;
        uint len = s.U32(0);
        if (len is < 2 or > 2_000_000 || pos + 4 + len > limit) return false;
        int type = s[4] >> 1; // 64 or more when the forbidden bit is set
        if (type is not (<= 9 or (>= 16 and <= 21) or (>= 32 and <= 35) or 39 or 40)) return false;
        if ((s[4] & 1) != 0 || s[5] >> 3 != 0 || (s[5] & 7) == 0) return false; // layer 0, valid temporal id
        bool vcl = type <= 31;
        nal = new Nal(pos, pos + 4 + len, type, vcl, vcl && s.Length > 6 && (s[6] & 0x80) != 0, default);
        return true;
    }

    /// <summary>
    /// Collects the chain of consecutive NAL units at pos and groups it into access units. Non-VCL units
    /// belong to the picture that follows them; a trailing group without a picture is dropped.
    /// </summary>
    private long ReadChain(long pos, long limit, bool hevc)
    {
        _nals.Clear();
        _units.Clear();
        long p = pos;
        int first = 0, lastVcl = -1;
        while (hevc ? ReadHevcNal(p, limit, out var nal) : ReadAvcNal(p, limit, out nal))
        {
            bool boundary = lastVcl >= 0 && lastVcl == _nals.Count - 1 && (!nal.IsVcl || nal.NewPicture);
            if (boundary && p - pos > MaxChain) break; // long runs are cut only between pictures
            if (nal.IsVcl)
            {
                if (nal.NewPicture && lastVcl >= 0)
                {
                    _units.Add((first, lastVcl));
                    first = lastVcl + 1;
                }
                lastVcl = _nals.Count;
            }
            _nals.Add(nal);
            p = nal.End;
        }
        if (lastVcl >= 0) _units.Add((first, lastVcl));
        return p;
    }

    private void ScanAvc()
    {
        if (_ref.Video?.Avcc?.Sps is { } sps) _sps = H264.ParseSps(sps);
        DefaultSize(640, 480);
        log.Log(Level.Debug, "AVC1 scan start");
        ScanNalRuns(hevc: false);
        log.Log(Level.Debug, $"AVC1 scan done samples={_videoCount}");
    }

    private void ScanHevc()
    {
        DefaultSize(640, 480);
        log.Log(Level.Debug, "HEVC scan start");
        LoadHevcParameterSets();
        ScanNalRuns(hevc: true);
        ApplyHevcOrder();
        log.Log(Level.Debug, $"HEVC scan done samples={_videoCount}");
    }

    private void ScanNalRuns(bool hevc)
    {
        string name = hevc ? "HEVC" : "AVC1";
        foreach (var (start, end) in Regions())
        {
            long pos = start, audioStart = start;
            Func<long, bool> pictureAt = p => NalPictureAt(p, end, hevc);
            while ((pos = NextLengthPrefix(pos, StartLimit(end, 8), hevc ? 6 : 5, hevc ? 2_000_000u : 1_500_000u)) >= 0 && pos <= _stop)
            {
                ct.ThrowIfCancellationRequested();
                if (!ReadRun(pos, end, hevc, out long chainEnd))
                {
                    pos++;
                    continue;
                }
                GapAudio(audioStart, _nals[_units[0].First].Pos);
                foreach (var unit in _units)
                {
                    long ofs = _nals[unit.First].Pos, size = _nals[unit.Last].End - ofs;
                    if (ofs > _stop) break;
                    StartClipAt(ofs);
                    int ctts;
                    if (!hevc)
                    {
                        var slice = FirstSlice(unit);
                        if (slice.Ok && !slice.StartsPicture) continue;
                        ctts = AvcCtts(FirstVcl(unit).Type == 5, slice);
                    }
                    else ctts = HevcCtts(ofs, ofs + size) ?? 0;
                    if (AddVideo(ofs, size, ctts)) log.Log(Level.Info, $"{name}  at {ofs}  size={size}  compofs= {ctts}");
                }
                // NAL units after the last picture may be genuine or audio that imitates them, so both ends are tried.
                audioStart = _nals[_units[^1].Last].End;
                pos = TakeAudio(audioStart, end, pictureAt);
                if (pos == audioStart && chainEnd > pos) pos = TakeAudio(chainEnd, end, pictureAt);
                if (pos != chainEnd) audioStart = pos;
            }
            GapAudio(audioStart, end, trailing: true);
        }
    }

    /// <summary>True when the first picture slice of the NAL chain at pos starts a picture.</summary>
    private bool NalPictureAt(long pos, long limit, bool hevc)
    {
        while (hevc ? ReadHevcNal(pos, limit, out var nal) : ReadAvcNal(pos, limit, out nal))
        {
            if (nal.IsVcl) return hevc ? nal.NewPicture : nal.Slice is { Ok: true, StartsPicture: true };
            pos = nal.End;
        }
        return false;
    }

    /// <summary>Reads the NAL chain at pos into _nals/_units; false when it holds no believable picture.</summary>
    private bool ReadRun(long pos, long end, bool hevc, out long chainEnd)
    {
        chainEnd = ReadChain(pos, end, hevc);
        return hevc ? _units.Count > 0 : _units.Any(u => FirstVcl(u).Slice is { Ok: true, StartsPicture: true });
    }

    private Nal FirstVcl((int First, int Last) unit)
    {
        int i = unit.First;
        while (!_nals[i].IsVcl) i++;
        return _nals[i];
    }

    /// <summary>First slice header of the unit that parsed correctly.</summary>
    private H264Slice FirstSlice((int First, int Last) unit)
    {
        for (int i = unit.First; i <= unit.Last; i++)
            if (_nals[i].Slice.Ok) return _nals[i].Slice;
        return default;
    }

    /// <summary>
    /// Composition offset. The POC state advances on every picture so that it is already correct when the reference
    /// runs out in the middle of a GOP.
    /// </summary>
    private int AvcCtts(bool idr, H264Slice slice)
    {
        long poc = 0;
        int pocType = _sps?.PocType ?? 0;
        bool first = _videoCount == 0;
        if (slice.Ok && pocType == 0)
        {
            int max = 1 << (_sps?.Log2Poc ?? 4), lsb = slice.PocLsb;
            long msb = 0;
            if (!idr && _pocValid)
            {
                msb = _prevPocMsb;
                if (lsb < _prevPocLsb && _prevPocLsb - lsb >= max / 2) msb += max;
                else if (lsb > _prevPocLsb && lsb - _prevPocLsb > max / 2) msb -= max;
            }
            (_prevPocLsb, _prevPocMsb, _pocValid) = (lsb, msb, true);
            poc = msb + lsb;
        }
        else if (slice.Ok && pocType == 2) poc = 2L * slice.FrameNum;
        // A scan that starts inside a GOP counts from the picture order of its first picture.
        _pocCounter = poc == 0 ? 0 : first ? (int)(poc >> 1) : _pocCounter + 1;

        return PickCtts(slice.Ok ? (poc >> 1) - _pocCounter : null) ?? 0;
    }

    /// <summary>
    /// Composition offset of the next sample: the reference value by index, or the one computed from the picture
    /// order (delay in frames, null when unknown) past the reference. Once both have agreed for a while the computed
    /// one also wins inside the reference, whose index goes wrong after lost frames and near its last GOP.
    /// </summary>
    private int? PickCtts(long? delay)
    {
        const int Trusted = 8;
        var refs = _ref.VideoSamples;
        // The edit list starts at the first ctts, so computed offsets need the same base.
        int? computed = delay is { } d ? (int)(d * _videoDelta) + (refs.Length > 0 ? refs[0].Ctts : 0) : null;
        if (!_refIndexed || _videoCount >= refs.Length) return _noctts ? 0 : computed;
        int reference = refs[_videoCount].Ctts;
        if (computed is null || _pocAgreed < 0) return reference;
        if (computed == reference) _pocAgreed++;
        else if (_pocAgreed >= Trusted && _ref.Video!.Ctts.Count > 1) return computed;
        else _pocAgreed = -1;
        return reference;
    }

    private void LoadHevcParameterSets()
    {
        foreach (var nal in _ref.Video?.Hvcc?.Nalus ?? []) HevcParameterSet(nal);
    }

    private void HevcParameterSet(ReadOnlySpan<byte> nal)
    {
        if (nal.Length < 3) return;
        if (nal[0] >> 1 == 33 && Hevc.ParseSps(nal) is { } sps) _hevcSps = sps;
        if (nal[0] >> 1 == 34 && Hevc.ParsePps(nal) is { } pps)
        {
            _hevcPps.RemoveAll(p => p.Id == pps.Id);
            _hevcPps.Add(pps);
        }
    }

    /// <summary>
    /// Reference composition offset of the HEVC access unit [ofs, end), or null when the reference has none.
    /// <see cref="ApplyHevcOrder"/> replaces it with the picture order recorded here. In-band parameter sets are
    /// picked up on the way.
    /// </summary>
    private int? HevcCtts(long ofs, long end)
    {
        const int MaxParameterSet = 1 << 14;
        int type = -1, temporalId = 0;
        int? lsb = null;
        for (long p = ofs; p + 6 <= end;)
        {
            long len = PeekU32(p);
            if (len < 2 || p + 4 + len > end) break;
            type = Peek(p + 4, 1)[0] >> 1;
            if (type < 32)
            {
                int n = (int)Math.Min(len, Hevc.SliceHeaderBytes);
                var nal = Peek(p + 4, n);
                nal = nal[..Math.Min(n, nal.Length)];
                temporalId = (nal[1] & 7) - 1;
                if (_hevcSps is not null && Hevc.PocLsb(nal, _hevcSps, _hevcPps) is >= 0 and var value) lsb = value;
                break;
            }
            if (type is 33 or 34 && len <= MaxParameterSet)
            {
                var nal = Peek(p + 4, (int)len);
                if (nal.Length >= len) HevcParameterSet(nal[..(int)len]);
            }
            p += 4 + len;
        }
        bool inReference = _refIndexed && _videoCount < _ref.VideoSamples.Length;
        if (_hevcSps is not null)
        {
            // A sample that was refused after this call left its entry behind.
            if (_hevcPictures.Count > 0 && _hevcPictures[^1].Sample == _samples.Count) _hevcPictures.RemoveAt(_hevcPictures.Count - 1);
            _hevcPictures.Add(new HevcPicture(_samples.Count, type, temporalId, lsb, _hevcRestart, inReference));
            _hevcRestart = false;
        }
        return inReference ? _ref.VideoSamples[_videoCount].Ctts : null;
    }

    // -- Intra codecs and MPEG-2 ----------------------------------------------------

    private void ScanProRes()
    {
        log.Log(Level.Debug, "ProRes scan start");
        long fixedSize = _ref.VMin == _ref.VMax ? _ref.VMax : 0;
        foreach (var (start, end) in Regions())
        {
            long pos = start, gap = start;
            while ((pos = _scan.Find("icpf"u8, pos, StartLimit(end, 8))) >= 0)
            {
                long frame = pos - 4;
                pos += 4;
                if (frame < gap) continue;
                uint header = PeekU32(frame);
                long size = fixedSize != 0 ? fixedSize : header;
                if (fixedSize == 0 && (header is < 86 or > 20_000_000 || frame + header > end)) continue;
                if (frame + size > _size || size < 86) continue;
                GapAudio(gap, frame);
                StartClipAt(frame);
                if (log.On(Level.Trace) && frame + 22 <= end)
                {
                    var h = Peek(frame, 22);
                    log.Log(Level.Trace, $"prores framesz={header} dim={h.U16(16)} x {h.U16(18)} flags={h[20]}");
                }
                log.Log(Level.Info, $"prores   at {frame}  size={size}");
                AddVideo(frame, size, 0);
                pos = gap = TakeAudio(frame + size, end, p => Peek(p + 4, 4).StartsWith("icpf"u8));
            }
            GapAudio(gap, end, trailing: true);
        }
    }

    private void ScanMpeg2()
    {
        log.Log(Level.Debug, "MPEG2 scan start");
        foreach (var (start, end) in Regions())
        {
            long sample = start;
            while ((sample = _scan.Find([0, 0, 1, 0xB3], sample, StartLimit(end, 4))) >= 0 && !IsMpegStart(sample)) sample += 4;
            if (sample < 0) continue;
            if (_pcmLayoutKnown) GapAudio(start, sample);
            int index = 0; // decoding position inside the GOP
            while (sample >= 0 && sample <= _stop)
            {
                ct.ThrowIfCancellationRequested();
                if (Peek(sample + 3, 1)[0] != 0) index = 0; // the temporal reference restarts with every GOP
                long next = MpegPictureEnd(sample, end, out long picture, out long lastSlice, out long dataEnd), stop = next < 0 ? end : next;
                if (picture < 0) break;
                var h = Peek(picture, 6);
                int tref = h.Length < 6 ? 0 : (h[4] << 2) | (h[5] >> 6);
                GapRun audio = default;
                long extra = 0;
                if (dataEnd < 0)
                {
                    audio = MpegAudio(sample, lastSlice, stop);
                    dataEnd = stop - audio.Total;
                    if (next < 0) dataEnd -= extra = TrailingPcm(lastSlice, dataEnd, dataEnd - sample);
                }
                long size = dataEnd - sample;
                StartClipAt(sample);
                int ctts = PickCtts(tref - index++) ?? 0;
                log.Log(Level.Info, $"MPEG2 at {sample}  size={size} compofs = {ctts}");
                AddVideo(sample, size, ctts);
                if (extra > 0) AddPcm(dataEnd, extra, 0);
                if (audio.Total > 0) EmitRun(audio, stop - audio.Total);
                else if (extra == 0 && dataEnd < stop)
                {
                    long pos = TakeAudio(dataEnd, end, IsMpegStart);
                    if (pos != dataEnd) next = NextMpegStart(pos, end); // the search above may have stopped inside the audio
                    if (next != pos) GapAudio(pos, next < 0 ? end : next, trailing: next < 0);
                }
                sample = next;
            }
        }
        log.Log(Level.Debug, $"MPEG2 scan done samples={_videoCount}");
    }

    private readonly Mpeg2Syntax _mpeg = new();

    /// <summary>
    /// True when a sequence, GOP or picture header starts at pos. Quiet PCM often contains 00 00 01, so with
    /// audio in the stream a start code alone proves nothing.
    /// </summary>
    private bool IsMpegStart(long pos)
    {
        var h = Peek(pos, 24);
        if (h.Length < 7 || !h.StartsWith(StartCode.AsSpan(1))) return false;
        h = h[..Math.Min(24, h.Length)];
        if (h[3] == 0xB3)
        {
            int w = (h[4] << 4) | (h[5] >> 4), ht = ((h[5] & 0xF) << 8) | h[6];
            return (_width == 0 || w == _width) && (_height == 0 || ht == _height);
        }
        if (h[3] == 0xB8) return h.Length >= 12 && h.Slice(8, 3).SequenceEqual(StartCode.AsSpan(1));
        if (h[3] != 0) return false;
        if (_ref.Audio.Count == 0) return true;
        if (h.Length < 12 || (h[5] >> 3 & 7) is < 1 or > 4) return false;
        return _mpeg.Mpeg1 || h[8..].IndexOf([(byte)0, (byte)0, (byte)1, (byte)0xB5]) >= 0;
    }

    private long NextMpegStart(long pos, long end)
    {
        while ((pos = _scan.Find([0, 0, 1], pos, end)) >= 0 && !IsMpegStart(pos)) pos++;
        return pos;
    }

    /// <summary>
    /// Start of the next sample after the one at sample, or -1. Also finds the picture header, the last slice and,
    /// unless the picture is damaged (-1), the end of its data.
    /// </summary>
    private long MpegPictureEnd(long sample, long end, out long picture, out long lastSlice, out long dataEnd)
    {
        const int MaxSlice = 1 << 20;
        int row = 1;
        picture = lastSlice = dataEnd = -1;
        for (long pos = sample; (pos = _scan.Find([0, 0, 1], pos, end)) >= 0; pos += 3)
        {
            var s = Peek(pos, 24);
            if (s.Length < 4) break;
            byte code = s[3];
            if (picture < 0 || lastSlice == picture)
            {
                if (code == 0 && picture < 0) picture = lastSlice = pos;
                if (code is 0 or 0xB3 or 0xB5) _mpeg.Header(s);
            }
            if (picture < 0 || pos == picture) continue;
            int rows = Math.Min(0xAF, _mpeg.Rows);
            if (code >= row && code <= rows)
            {
                (lastSlice, row) = (pos, code);
                if (code < rows) continue;
                var data = _scan.Get(pos, MaxSlice);
                int length = _mpeg.LastSliceLength(data[..(int)Math.Min(data.Length, end - pos)]);
                if (length == 0) continue;
                dataEnd = MpegPadding(sample, pos + length, end, out long next);
                return next;
            }
            if (IsMpegStart(pos)) return pos;
        }
        return -1;
    }

    /// <summary>Extends the picture data that ends at pos over a sequence end code and the zero stuffing of constant bit rate streams.</summary>
    private long MpegPadding(long sample, long pos, long end, out long next)
    {
        if (Peek(pos, 4).StartsWith([(byte)0, (byte)0, (byte)1, (byte)0xB7])) pos += 4;
        next = NextMpegStart(pos, end);
        long stop = next < 0 ? end : next, zeros = pos;
        while (zeros < stop)
        {
            var s = _side.Get(zeros, 1);
            if (s.IsEmpty) break;
            if (s.Length > stop - zeros) s = s[..(int)(stop - zeros)];
            int i = s.IndexOfAnyExcept((byte)0);
            zeros += i < 0 ? s.Length : i;
            if (i >= 0) break;
        }
        if (zeros == pos) return pos;
        if (!_pcmLayoutKnown) return zeros == stop ? stop : pos;
        // Silence looks like stuffing, so stuffing is assumed only where a known audio length leaves room for it.
        foreach (var run in ExpectedRuns(end - pos, SequenceLookAhead))
            if (pos + run.Total == end || IsMpegStart(pos + run.Total)) return pos;
        if (next >= 0)
        {
            long expected = _ref.VMax > 0 && _ref.VMin == _ref.VMax ? stop - sample - _ref.VMax : ExpectedGap();
            if (expected == 0 && zeros == stop) return stop;
            foreach (long total in _ref.GapKinds.Select(r => r.Total).Prepend(expected))
            {
                if (total <= 0 || stop - total <= pos || stop - total > zeros) continue;
                _mpegStuffed = true;
                return stop - total;
            }
        }
        // The last chunk has a length of its own; it starts with the audio frame that holds the first other byte.
        return _mpegStuffed ? Math.Max(pos, stop - (stop - zeros + PcmFrame - 1) / PcmFrame * PcmFrame) : pos;
    }

    private bool _mpegStuffed; // zero stuffing has been seen between a picture and its audio

    /// <summary>
    /// Audio stored between the picture in [sample, stop) and the next one. MPEG-2 pictures have no length field, so
    /// the boundary comes from the reference layout and is confirmed by the content.
    /// </summary>
    private GapRun MpegAudio(long sample, long lastSlice, long stop)
    {
        if (!_pcmLayoutKnown) return default;
        var after = _ref.GapAfter;
        int n = _videoCount;
        bool indexed = _refIndexed && n < after.Length;
        var runs = ExpectedRuns(stop - lastSlice - 5, SequenceLookAhead).ToList();
        foreach (var r in runs.Prepend(default))
            if (indexed && stop - sample - r.Total == _ref.VideoSamples[n].Size) return r;

        var best = runs.OrderByDescending(r => r.Total).FirstOrDefault(r => RunLooksLikePcm(r, stop - r.Total));
        // Content cannot separate lengths that differ by less than one block, such as 1601 and 1602 frames: the cadence can.
        long cadence = ExpectedGap();
        if (cadence > 0 && best.Total - cadence > 0 && best.Total - cadence < PcmBlock * PcmFrame)
        {
            int k = runs.FindIndex(r => r.Total == cadence);
            if (k >= 0) return runs[k];
        }
        return best;
    }

    /// <summary>Bytes the reference stores after the current picture, continued periodically behind its end; -1 when unknown.</summary>
    private long ExpectedGap()
    {
        int n = _videoCount, start = _ref.GapPeriodStart;
        if (!_refIndexed) return -1;
        if (_ref.GapPeriod > 0 && n >= start) return _ref.GapAfter[start + (n - start) % _ref.GapPeriod];
        return n < _ref.GapAfter.Length ? _ref.GapAfter[n] : -1;
    }

    /// <summary>
    /// The last chunk of a file has a length of its own, so audio in front of the known run is found by content.
    /// One block is left to the picture, where stray audio does less harm than missing slice data.
    /// </summary>
    private long TrailingPcm(long lastSlice, long end, long pictureSize)
    {
        if (!_pcmLayoutKnown || _ref.Audio.Count != 1) return 0;
        if (_refIndexed && _videoCount < _ref.VideoSamples.Length && _ref.VideoSamples[_videoCount].Size == pictureSize) return 0;
        long block = 32 * PcmFrame, found = 0;
        while (end - found - block > lastSlice + 4 && LooksLikePcm(end - found - block, block)) found += block;
        return Math.Max(0, found - block);
    }

    private void ScanJpeg()
    {
        DefaultSize(1280, 720);
        foreach (var (start, end) in Regions())
        {
            long pos = start, gap = start;
            while ((pos = _scan.Find([0xFF, 0xD8, 0xFF], pos, StartLimit(end, 3))) >= 0)
            {
                ct.ThrowIfCancellationRequested();
                long size = JpegSize(pos, end);
                if (size == 0)
                {
                    pos++;
                    continue;
                }
                GapAudio(gap, pos);
                StartClipAt(pos);
                log.Log(Level.Info, $"jpeg  at {pos}  size={size}");
                AddVideo(pos, size, 0);
                pos = gap = TakeAudio(pos + size, end, p => JpegSize(p, end) > 0);
            }
            GapAudio(gap, end, trailing: true);
        }
    }

    /// <summary>
    /// Size of the JPEG image at pos, or 0. The segments are followed one by one: audio imitates the start marker, and
    /// tables or embedded thumbnails may contain an end marker.
    /// </summary>
    private long JpegSize(long pos, long end)
    {
        if (!Peek(pos, 3).StartsWith([(byte)0xFF, (byte)0xD8, (byte)0xFF])) return 0;
        bool frame = false, scan = false;
        for (long p = pos + 2; p + 2 <= end;)
        {
            if (scan && (p = _side.Find([0xFF], p, end - 1)) < 0) return 0;
            var h = _side.Get(p, 4);
            if (h.Length < 2 || h[0] != 0xFF) return 0;
            byte code = h[1];
            if (code == 0xD9) return frame && scan ? p + 2 - pos : 0;
            if (code == 0xD8) return 0; // the next image started before this one ended
            if (code == 0xFF) p++;
            else if (code is 0xC4 or 0xDA or 0xDB or 0xDC or 0xDD or 0xFE || (!scan && code is >= 0xC0 and not (>= 0xD0 and <= 0xD7)))
            {
                int length = h.Length < 4 ? 0 : h.U16(2);
                if (length < 2) return 0;
                frame |= code is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC);
                scan |= code == 0xDA && frame;
                p += 2 + length;
            }
            else if (scan) p += 2; // stuffed byte, restart marker or damaged data
            else return 0;
        }
        return 0;
    }

    private void ScanDv()
    {
        long size = _ref.VMax;
        foreach (var (start, end) in Regions())
        {
            long pos = start, gap = start;
            while ((pos = _scan.Find([0x1F], pos, Math.Min(end - 79, StartLimit(end, 1)))) >= 0)
            {
                // Without a reference the header tells 625/50 from 525/60; it holds no reliable sign of DV50 or DV100.
                if (_ref.VMax == 0 && _videoCount == 0) size = Peek(pos, 4) is { Length: >= 4 } h && (h[3] & 0x80) != 0 ? 144000 : 120000;
                if (!IsDvFrame(pos, size))
                {
                    pos++;
                    continue;
                }
                if (pos + size > end) break;
                GapAudio(gap, pos);
                StartClipAt(pos);
                log.Log(Level.Info, $"dvc   at {pos}  size={size}");
                AddVideo(pos, size, 0);
                pos = gap = TakeAudio(pos + size, end, p => IsDvFrame(p, size));
            }
            GapAudio(gap, end, trailing: true);
        }
        DefaultSize(size is 120000 or 144000 ? 720 : 960, size switch { 120000 => 480, 144000 => 576, _ => 720 });
        _videoCodec = size switch { 144000 => "dvcp", 240000 => "dvhp", _ => "dvc " };
    }

    /// <summary>DV header block plus a DIF sequence marker every 12000 bytes.</summary>
    private bool IsDvFrame(long pos, long size)
    {
        var h = Peek(pos, 4);
        if (h.Length < 4 || h[0] != 0x1F || (h[1] & 0xFB) != 3 || h[2] != 0 || (h[3] & 0x7F) != 0x3F) return false;
        for (long k = 12000; k < size && pos + k < _size; k += 12000)
            if ((Peek(pos + k, 1)[0] & 0xDF) != 0x1F) return false;
        return true;
    }

    // -- Canon ----------------------------------------------------------------------

    private void ScanRepi()
    {
        const int LpcmSize = 46080;
        log.Log(Level.Info, "Canon REPI recovery enabled");
        int tracks = Math.Max(1, _audioTracks), video = 0, chunks = 0, audio = 0;
        var refs = _ref.VideoSamples;
        LoadHevcParameterSets();
        long pos = _from;
        while ((pos = _scan.Find("repi"u8, pos, StartLimit(_size, 4))) >= 0 && pos + 12 <= _size)
        {
            var h = _scan.Get(pos, 20);
            var type = h.Slice(8, 4);
            if (type.SequenceEqual("tmcd"u8)) pos += 0x44;
            else if (type.SequenceEqual("vide"u8))
            {
                long data = h.Length < 20 ? -1 : RepiVideoTable(pos, h.Slice(16, 4));
                if (data < 0)
                {
                    pos++;
                    continue;
                }
                foreach (uint size in _repiSizes)
                {
                    StartClipAt(data);
                    long ctts = HevcCtts(data, data + size) ?? (refs.Length > 0 ? refs[video % refs.Length].Ctts : video % 3 == 0 ? 3L * _videoDelta : 0);
                    if (AddVideo(data, size, ctts) && log.On(Level.Debug))
                        log.Log(Level.Debug, $"CanonRepi Video_Sample ofs={data} len={size} chunk={chunks} s_idx={video} c_ofs={ctts}");
                    data += size;
                    video++;
                }
                chunks++;
                pos = data;
            }
            else if (type.SequenceEqual("lpcm"u8) && Peek(pos + 20 + LpcmSize, 4).StartsWith("repi"u8))
            {
                long payload = pos + 20;
                int track = audio % tracks;
                if (AddAudio(payload, LpcmSize, tracks > 1 ? track : -1))
                    log.Log(Level.Debug, $"CanonRepi Audio_Sample ofs={payload} len={LpcmSize} a_idx={audio} track={track}");
                audio++;
                pos = payload + LpcmSize;
            }
            else pos++;
        }
        // Drop trailing audio records that have no matching video chunk.
        for (; audio > (long)tracks * chunks && _samples.Count > 0 && !_samples[^1].IsVideo; audio--) _samples.RemoveAt(_samples.Count - 1);
        log.Log(Level.Info, $"CanonRepi Video_Sample Count={video}");
        log.Log(Level.Info, $"CanonRepi Video_Chunk Count={chunks}");
        log.Log(Level.Info, $"CanonRepi LPCM_Record Count={audio}");
        if (audio > 0 && !IsPcm) log.Log(Level.Warning, $"CanonRepi LPCM records found, but the audio codec is {_audioCodec}: use a reference with PCM audio or -af");
        ApplyHevcOrder();
        _videoCodec = "hvc1";
    }

    private readonly List<uint> _repiSizes = [];

    /// <summary>
    /// Loads the size table of a REPI video record; returns the payload offset or -1 when invalid. Both byte orders
    /// are accepted: a count of 1..120 is valid in only one of them.
    /// </summary>
    private long RepiVideoTable(long record, ReadOnlySpan<byte> countField)
    {
        _repiSizes.Clear();
        bool little = BinaryPrimitives.ReadUInt32LittleEndian(countField) is >= 1 and <= 120;
        uint count = little ? BinaryPrimitives.ReadUInt32LittleEndian(countField) : countField.U32(0);
        long table = record + 20, data = table + 4L * count, end = data;
        if (count is < 1 or > 120 || data > _size) return -1;
        var s = Peek(table, 4 * (int)count);
        for (int i = 0; i < count; i++)
        {
            uint size = little ? BinaryPrimitives.ReadUInt32LittleEndian(s[(4 * i)..]) : s.U32(4 * i);
            if (size is < 1 or > 20_000_000) return -1;
            _repiSizes.Add(size);
            end += size;
        }
        return end > _size ? -1 : data;
    }

    private void ScanCrm()
    {
        int tracks = Math.Max(1, _audioTracks);
        long frame = Math.Max(1, (long)(_bits / 8) * _channels);
        log.Log(Level.Info, "Canon CRM payload recovery enabled");
        log.Log(Level.Debug, $"Canon CRM audio layout: tracks={tracks}  bytes_per_sample={frame}");
        var refs = _ref.VideoSamples;
        int video = 0, chunks = 0, runs = 0;
        foreach (var (start, end) in Regions())
        {
            long pos = start, lastEnd = start;
            while ((pos = _scan.Find(CrmMagic, pos, StartLimit(end, 4))) >= 0)
            {
                long size = CrmRecord(pos, end);
                if (size == 0)
                {
                    pos++;
                    continue;
                }
                AudioRun(lastEnd, pos - lastEnd);
                for (; size != 0 && pos <= _stop; size = CrmRecord(pos, end))
                {
                    ct.ThrowIfCancellationRequested();
                    int ctts = refs.Length > 0 ? refs[video % refs.Length].Ctts : 0;
                    AddVideo(pos, size, ctts);
                    if (log.On(Level.Debug))
                        log.Log(Level.Debug, $"CanonCRM Video_Sample ofs={pos} len={size} chunk={chunks} s_idx={video} c_ofs={ctts}");
                    video++;
                    pos += size;
                }
                chunks++;
                lastEnd = pos;
            }
            if (chunks > 0) AudioRun(lastEnd, Math.Min(end, _stop) - lastEnd);
        }
        log.Log(Level.Info, $"CanonCRM Video_Sample Count={video}");
        log.Log(Level.Info, $"CanonCRM Video_Chunk Count={chunks}");
        log.Log(Level.Info, $"CanonCRM Audio_Run Count={runs}");
        if (_videoCodec == "") _videoCodec = "CRAW";

        void AudioRun(long ofs, long len)
        {
            if (len <= 0) return;
            runs++;
            long per;
            if (tracks == 1) per = len;
            else if (len == _ref.AudioChunkMax && _ref.AudioPerChunk > 0) per = _ref.AudioPerChunk;
            else if (len % tracks == 0 && len / tracks % frame == 0) per = len / tracks;
            else
            {
                log.Log(Level.Warning, $"Canon CRM audio run not added: ofs={ofs} len={len} tracks={tracks}");
                return;
            }
            for (int t = 0; t < tracks; t++) AddAudio(ofs + t * per, per, tracks > 1 ? t : -1);
            if (per * tracks != len)
                log.Log(Level.Warning, $"Canon CRM audio run has trailing bytes: ofs={ofs + per * tracks} remaining={len - per * tracks}");
            log.Log(Level.Debug, $"CanonCRM Audio_Run ofs={ofs} len={len} run={chunks} track=0");
        }
    }

    /// <summary>Total size of the CRM record at pos, or 0 when there is none.</summary>
    private long CrmRecord(long pos, long end)
    {
        if (pos + 8 > end) return 0;
        var h = Peek(pos, 8);
        if (h.Length < 8 || !h.StartsWith(CrmMagic)) return 0;
        long n = h.U32(4), size = n + 0x368;
        return n < 1 || size > 200_000_000 || pos + size > _size ? 0 : size;
    }
}
