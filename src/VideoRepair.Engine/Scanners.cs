using System.Buffers;

namespace VideoRepair.Engine;

internal sealed partial class Engine
{
    private const int MaxChain = 0x2000000;

    private static readonly SearchValues<byte> ZeroByteSearch = SearchValues.Create(new byte[] { 0 });

    private static ReadOnlySpan<byte> CrmMagic => [0xFF, 0x11, 0x00, 0x10];
    private static ReadOnlySpan<byte> PictureStart => [0, 0, 1, 0];

    private readonly record struct Nal(long Pos, long End, int Type, bool IsVcl, bool NewPicture, H264Slice Slice);

    private readonly List<Nal> _nals = [];
    private readonly List<(int First, int Last)> _units = [];

    // H.264 picture order state
    private H264Sps? _sps;
    private int _prevPocLsb;
    private long _prevPocMsb;
    private bool _pocValid;
    private int _pocCounter;

    private void Scan()
    {
        if (_videoCodec == "" && !_canonCrm) _videoCodec = "avc1";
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

    /// <summary>Recovers audio lying between two video runs.</summary>
    private void GapAudio(long start, long end)
    {
        long gap = end - start;
        if (start <= 0 || gap <= 30 || _pcm || _aac) return;
        if (_audioCodec is "sowt" or "twos" or "in24" or "lpcm" or "raw ")
        {
            if (_gapAudioIndex < _ref.AudioChunkSizes.Length && _ref.AudioChunkSizes[_gapAudioIndex] is > 0 and var chunk)
            {
                // Interleaved audio normally ends right where the next video sample starts.
                if (gap < chunk) return;
                log.Log(Level.Debug, $"audio at {end - chunk}  size={chunk}");
                AddAudio(end - chunk, chunk);
                _gapAudioIndex++;
                return;
            }
            if (_ref.AudioChunkMax > 0) gap -= gap % _ref.AudioChunkMax;
            if (gap <= 0) return;
            log.Log(Level.Debug, $"audio at {start}  size={gap}");
            AddAudio(start, gap);
        }
        else if (_audioCodec == "mp4a")
        {
            // Only ADTS can be split without an AAC decoder.
            for (long pos = start; (pos = _side.Find([0xFF], pos, end - 6)) >= 0;)
            {
                var h = _side.Get(pos, 7);
                int len = h.Length < 7 ? 0 : ((h[3] & 3) << 11) | (h[4] << 3) | (h[5] >> 5);
                // Raw AAC contains stray sync words, so a frame must also end at the gap end or at another sync word.
                if (len < 7 || pos + len > end || !IsAdtsSync(h) || (pos + len < end && !IsAdtsSync(Peek(pos + len, 2))))
                {
                    pos++;
                    continue;
                }
                AddAudio(pos, len);
                pos += len;
            }
        }
    }

    /// <summary>12-bit sync word plus the two layer bits, which are always 0 in ADTS.</summary>
    private static bool IsAdtsSync(ReadOnlySpan<byte> s) => s.Length >= 2 && s[0] == 0xFF && (s[1] & 0xF6) == 0xF0;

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
        ScanNalRuns(hevc: true);
        log.Log(Level.Debug, $"HEVC scan done samples={_videoCount}");
    }

    private void ScanNalRuns(bool hevc)
    {
        string name = hevc ? "HEVC" : "AVC1";
        foreach (var (start, end) in Regions())
        {
            long pos = start, audioStart = start;
            while ((pos = NextLengthPrefix(pos, end, hevc ? 6 : 5, hevc ? 2_000_000u : 1_500_000u)) >= 0)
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
                    int ctts = 0;
                    if (!hevc)
                    {
                        var slice = FirstSlice(unit);
                        if (slice.Ok && !slice.StartsPicture) continue;
                        ctts = AvcCtts(FirstVcl(unit).Type == 5, slice);
                    }
                    else if (_videoCount < _ref.VideoSamples.Length) ctts = _ref.VideoSamples[_videoCount].Ctts;
                    long ofs = _nals[unit.First].Pos, size = _nals[unit.Last].End - ofs;
                    if (AddVideo(ofs, size, ctts)) log.Log(Level.Info, $"{name}  at {ofs}  size={size}  compofs= {ctts}");
                }
                audioStart = _nals[_units[^1].Last].End;
                pos = chainEnd;
                // PCM often imitates NAL headers; when video resumes right after the expected chunk, skip the audio.
                long next = pos + ExpectedPcmChunk();
                if (next > pos && ReadRun(next, end, hevc, out _)) pos = next;
            }
            GapAudio(audioStart, end);
        }
    }

    /// <summary>Size of the next reference audio chunk, or 0 when gaps are not filled with PCM.</summary>
    private long ExpectedPcmChunk() =>
        !_pcm && !_aac && _audioCodec is "sowt" or "twos" or "in24" or "lpcm" or "raw " && _gapAudioIndex < _ref.AudioChunkSizes.Length
            ? _ref.AudioChunkSizes[_gapAudioIndex] : 0;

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
    /// Composition offset: the reference value by index, then the picture order count. The POC state advances on
    /// every picture so that it is already correct when the reference runs out in the middle of a GOP.
    /// </summary>
    private int AvcCtts(bool idr, H264Slice slice)
    {
        long poc = 0;
        int pocType = _sps?.PocType ?? 0;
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
        _pocCounter = poc != 0 ? _pocCounter + 1 : 0;

        var refs = _ref.VideoSamples;
        if (_videoCount < refs.Length) return refs[_videoCount].Ctts;
        if (_noctts || !slice.Ok) return 0;
        // The edit list starts at the first ctts, so computed offsets need the same base.
        return (int)(((poc >> 1) - _pocCounter) * _videoDelta) + (refs.Length > 0 ? refs[0].Ctts : 0);
    }

    // -- Intra codecs and MPEG-2 ----------------------------------------------------

    private void ScanProRes()
    {
        log.Log(Level.Debug, "ProRes scan start");
        long fixedSize = _ref.VMin == _ref.VMax ? _ref.VMax : 0, audio = _ref.AudioChunkMax;
        foreach (var (start, end) in Regions())
        {
            long pos = start, lastEnd = 0;
            while ((pos = _scan.Find("icpf"u8, pos, end - 4)) >= 0)
            {
                long frame = pos - 4;
                pos += 4;
                if (frame < start) continue;
                uint header = PeekU32(frame);
                long size = fixedSize != 0 ? fixedSize : header;
                if (fixedSize == 0 && (header is < 86 or > 20_000_000 || frame + header > end)) continue;
                if (frame + size > _size || size < 86) continue;
                if (audio > 0 && frame - lastEnd > audio && lastEnd > audio && !_pcm && !_aac)
                {
                    // Offset formula of the reference implementation: the chunk is taken before the gap.
                    log.Log(Level.Debug, $"prores a at {lastEnd - audio}  size={audio}");
                    AddAudio(lastEnd - audio, audio);
                }
                if (log.On(Level.Trace) && frame + 22 <= end)
                {
                    var h = Peek(frame, 22);
                    log.Log(Level.Trace, $"prores framesz={header} dim={h.U16(16)} x {h.U16(18)} flags={h[20]}");
                }
                log.Log(Level.Info, $"prores   at {frame}  size={size}");
                AddVideo(frame, size, 0);
                pos = lastEnd = frame + size;
            }
        }
    }

    private void ScanMpeg2()
    {
        log.Log(Level.Debug, "MPEG2 scan start");
        foreach (var (start, end) in Regions())
        {
            long pos = start, sequence = -1;
            while ((pos = _scan.Find([0, 0, 1, 0xB3], pos, end - 6)) >= 0)
            {
                var h = _scan.Get(pos, 7);
                int w = (h[4] << 4) | (h[5] >> 4), ht = ((h[5] & 0xF) << 8) | h[6];
                if ((_width == 0 || w == _width) && (_height == 0 || ht == _height))
                {
                    if (sequence >= 0) SplitGop(sequence, pos);
                    sequence = pos;
                }
                pos += 4;
            }
            if (sequence >= 0) SplitGop(sequence, end);
        }
        log.Log(Level.Debug, $"MPEG2 scan done samples={_videoCount}");
    }

    /// <summary>Splits [start, end), which begins with a sequence header, into pictures and trailing audio.</summary>
    private void SplitGop(long start, long end)
    {
        long audio = _ref.AudioChunkMax;
        if (audio > 0 && end - start > audio && !_pcm)
        {
            end -= audio;
            log.Log(Level.Debug, $"audio at {end}  size={audio}");
            AddAudio(end, audio);
        }
        int index = 0;
        bool reset = true;
        // The first picture keeps the sequence and GOP headers in front of it.
        long sample = start, picture = _side.Find(PictureStart, start, end);
        while (picture >= 0)
        {
            var h = _side.Get(picture, 6);
            int tref = h.Length < 6 ? 0 : (h[4] << 2) | (h[5] >> 6);
            long next = _side.Find(PictureStart, picture + 4, end), stop = next < 0 ? end : next, ctts = 0;
            if (tref == 0 && reset)
            {
                reset = false;
                index = 0;
            }
            else
            {
                reset = true;
                ctts = (long)(tref - index) * _videoDelta;
            }
            index++;
            log.Log(Level.Info, $"MPEG2 at {sample}  size={stop - sample} compofs = {ctts}");
            AddVideo(sample, stop - sample, ctts);
            sample = picture = next;
        }
    }

    private void ScanJpeg()
    {
        DefaultSize(1280, 720);
        long lastEnd = 0, audio = _ref.AudioChunkMax;
        foreach (var (start, end) in Regions())
        {
            long pos = start;
            while ((pos = _scan.Find([0xFF, 0xD8, 0xFF], pos, end)) >= 0)
            {
                long eoi = _scan.Find([0xFF, 0xD9], pos + 3, end);
                if (eoi < 0) break;
                long gap = pos - lastEnd;
                if (!_pcm && lastEnd != 0 && audio > 0 && gap >= audio)
                {
                    gap -= gap % audio;
                    log.Log(Level.Debug, $"jpega at {pos - gap}  size={gap}");
                    AddAudio(pos - gap, gap);
                }
                lastEnd = eoi + 2;
                log.Log(Level.Info, $"jpeg  at {pos}  size={lastEnd - pos}");
                AddVideo(pos, lastEnd - pos, 0);
                pos = lastEnd;
            }
        }
    }

    private void ScanDv()
    {
        DefaultSize(960, 720);
        long size = _ref.VMax != 0 ? _ref.VMax : 120000, audio = _ref.AudioChunkMax, gap = _ref.VideoStopGap;
        long lastEnd = 0;
        foreach (var (start, end) in Regions())
        {
            for (long pos = start; (pos = _scan.Find([0x1F], pos, end - 79)) >= 0;)
            {
                if (!IsDvFrame(pos, size))
                {
                    pos++;
                    continue;
                }
                if (pos + size > end) break;
                if (lastEnd == 0)
                {
                    long ofs = pos - gap - audio;
                    if (audio > 5000 && !_pcm && ofs >= 0)
                    {
                        log.Log(Level.Debug, $"dvc a at {ofs}  size={audio}");
                        AddAudio(ofs, audio);
                    }
                }
                else if (pos - lastEnd - gap is > 5000 and var len)
                {
                    log.Log(Level.Debug, $"dvc a at {lastEnd + gap}  size={len}");
                    AddAudio(lastEnd + gap, len);
                }
                log.Log(Level.Info, $"dvc   at {pos}  size={size}");
                AddVideo(pos, size, 0);
                pos = lastEnd = pos + size;
            }
        }
        _refVideoFourcc = _videoCodec = size switch { 144000 => "dvpp", 240000 => "dvhp", _ => "dvc " };
    }

    /// <summary>DV header block plus a DIF sequence marker every 12000 bytes.</summary>
    private bool IsDvFrame(long pos, long size)
    {
        var h = _scan.Get(pos, 4);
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
        long pos = 0;
        while ((pos = _scan.Find("repi"u8, pos, _size)) >= 0 && pos + 12 <= _size)
        {
            var h = _scan.Get(pos, 20);
            var type = h.Slice(8, 4);
            if (type.SequenceEqual("tmcd"u8)) pos += 0x44;
            else if (type.SequenceEqual("vide"u8))
            {
                long data = h.Length < 20 ? -1 : RepiVideoTable(pos, (int)Math.Min(h.U32(16), 121));
                if (data < 0)
                {
                    pos++;
                    continue;
                }
                foreach (uint size in _repiSizes)
                {
                    long ctts = video < refs.Length ? refs[video].Ctts : video % 3 == 0 ? 3L * _videoDelta : 0;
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
        _videoCodec = "hvc1";
    }

    private readonly List<uint> _repiSizes = [];

    /// <summary>Loads the size table of a REPI video record; returns the payload offset or -1 when invalid.</summary>
    private long RepiVideoTable(long record, int count)
    {
        _repiSizes.Clear();
        long table = record + 20, data = table + 4 * count, end = data;
        if (count is < 1 or > 120 || data > _size) return -1;
        var s = Peek(table, 4 * count);
        for (int i = 0; i < count; i++)
        {
            uint size = s.U32(4 * i);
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
            while ((pos = _scan.Find(CrmMagic, pos, end)) >= 0)
            {
                long size = CrmRecord(pos, end);
                if (size == 0)
                {
                    pos++;
                    continue;
                }
                AudioRun(lastEnd, pos - lastEnd);
                for (; size != 0; size = CrmRecord(pos, end))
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
            if (chunks > 0) AudioRun(lastEnd, end - lastEnd);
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
