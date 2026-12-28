using Microsoft.Win32.SafeHandles;

namespace VideoRepair.Engine;

/// <summary>Stream parameters collected from the command line, the input and the reference.</summary>
internal sealed class Params
{
    public string VCodec = "", ACodec = "";
    public double Fps;
    public int Width, Height, Channels, Rate, Bits, ATracks;
    public uint VTimescale;

    public static Params From(RefFile r)
    {
        var p = new Params();
        if (r.Video is { } v)
        {
            p.VCodec = Remap(v.Fourcc);
            p.Width = v.Width;
            p.Height = v.Height;
            p.VTimescale = v.Timescale;
            if (v.Delta != 0) p.Fps = (double)v.Timescale / v.Delta;
        }
        if (r.Audio.Count > 0)
        {
            var a = r.Audio[0];
            (p.ACodec, p.Channels, p.Rate, p.Bits, p.ATracks) = (a.Fourcc, a.Channels, a.Rate, a.Bits, r.Audio.Count);
        }
        return p;
    }

    public static string Remap(string codec) => codec switch
    {
        "aivx" => "avc1",
        "crx " => "CRAW",
        "m2v1" or "m2v " or "mp2v" or "m1v " or "m1v1" or "mp1v" => "MPG2",
        "dvpp" or "dvhp" => "dvc ",
        // The last character of XDCAM and HDV codes only encodes the raster and frame rate.
        "hev1" => "hvc1",
        "dvcp" or "dvpn" or "dv5n" or "dv5p" or "dvh1" or "dvh2" or "dvh3" or "dvh5" or "dvh6" or "dvhq" => "dvc ",
        _ when codec.AsSpan() is ['x', 'd', 'v' or '5', _] or ['h', 'd', 'v', _] => "MPG2",
        _ => codec,
    };

    /// <summary>Fills only the values that are still missing.</summary>
    public void Fill(Params s)
    {
        if (VCodec == "") VCodec = s.VCodec;
        if (ACodec == "") ACodec = s.ACodec;
        if (Fps == 0) Fps = s.Fps;
        if (Width == 0) Width = s.Width;
        if (Height == 0) Height = s.Height;
        if (Channels == 0) Channels = s.Channels;
        if (Rate == 0) Rate = s.Rate;
        if (Bits == 0) Bits = s.Bits;
        if (ATracks == 0) ATracks = s.ATracks;
        if (VTimescale == 0) VTimescale = s.VTimescale;
    }
}

internal sealed partial class Engine(Options opts, Logger log, Action<int>? onProgress, CancellationToken ct) : IDisposable
{
    private const int ScanBlock = 8 << 20;

    private readonly string _inputPath = opts.Str("i");
    private readonly string _refPath = opts.Str("ref") is { Length: > 0 } r ? r : opts.Str("i");

    private SafeFileHandle? _handle;
    private long _size;
    private FileWindow _scan = null!; // main scan position
    private FileWindow _side = null!; // second sequential reader: payload copies, GOP and ADTS splitting
    private FileWindow _peek = null!; // short look-ahead reads that must not move the scan window

    private RefFile _ref = new();
    private string _videoCodec = "", _audioCodec = "", _refVideoFourcc = "";
    private int _width, _height, _channels, _rate, _bits, _audioTracks;
    private uint _videoTimescale, _videoDelta;
    private bool _pcmFilter, _aacFilter, _noctts, _canonRepi, _canonCrm, _qtrc;

    private readonly List<SampleRec> _samples = [];
    private int _videoCount;
    private List<(long Start, long End)>? _regions;

    // Scan window: samples start in [_from, _stop]. Only a scan sets it; -sim takes the whole reference.
    private long _from, _stop = long.MaxValue;
    /// <summary>False when the window skips samples, so that they cannot be matched with the reference by index.</summary>
    private bool _refIndexed = true;

    private bool _scanning;
    private int _percent = -1;

    public static bool IsFileError(Exception e) =>
        e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    public void Dispose()
    {
        _scan?.Dispose();
        _side?.Dispose();
        _peek?.Dispose();
        _handle?.Dispose();
    }

    private void Progress(double percent)
    {
        int p = (int)Math.Clamp(percent, 0, 100);
        if (p <= _percent) return;
        _percent = p;
        onProgress?.Invoke(p);
    }

    /// <summary>Runs before every block read, so all scan loops observe cancellation.</summary>
    private void OnBlock(long ofs)
    {
        ct.ThrowIfCancellationRequested();
        if (_scanning) Progress(50.0 * (ofs - _from) / Math.Max(1, Math.Min(_stop, _size) - _from)); // scan fills 0-50, writing 50-100
    }

    /// <summary>At least n bytes at ofs (fewer at EOF) without moving the scan window.</summary>
    private ReadOnlySpan<byte> Peek(long ofs, int n) => _scan.Has(ofs, n) ? _scan.Get(ofs, n) : _peek.Get(ofs, n);

    private uint PeekU32(long ofs)
    {
        var s = Peek(ofs, 4);
        return s.Length >= 4 ? s.U32(0) : 0;
    }

    /// <summary>mdat payloads when the top-level structure is intact, otherwise the whole file.</summary>
    private List<(long Start, long End)> Regions()
    {
        if (_regions is not null) return _regions;
        _regions = Mp4Reader.Boxes(_peek, 0, _size).Where(b => b.Type == "mdat" && b.End > b.Body).Select(b => (b.Body, b.End)).ToList();
        if (_regions.Count == 0) _regions.Add((0, _size));
        _refIndexed = _from <= _regions[0].Start;
        _regions = _regions.Where(r => r.End > _from && r.Start <= _stop).Select(r => (Math.Max(r.Start, _from), r.End)).ToList();
        return _regions;
    }

    /// <summary>End of a search for an n-byte signature that must start inside the scan window.</summary>
    private long StartLimit(long end, int n) => Math.Min(end, _stop + n);

    /// <summary>-start/-stop are percentages of the file and yield to -startofs/-stopofs; a stop of 0 means no limit.</summary>
    private void SetWindow()
    {
        _from = Pick("start", "startofs", 0);
        _stop = Pick("stop", "stopofs", _size);
        if (_stop == 0) _stop = _size;
        _refIndexed = _from == 0;
        log.Log(Level.Notice, $"start ofs  = {_from}");
        log.Log(Level.Notice, $" stop ofs  = {_stop}");
        if (_from > _stop) log.Log(Level.Warning, "scan window is empty: start lies behind stop");

        long Pick(string percent, string absolute, long missing) => Math.Clamp(
            opts.Flag(absolute) ? opts.Long(absolute) : opts.Flag(percent) ? (long)Math.Min(opts.Long(percent) * (double)_size / 100, _size) : missing, 0, _size);
    }

    /// <summary>Enables -simcorr: every later read of the input sees damaged mdat bytes.</summary>
    private bool SimulateCorruption()
    {
        var mdat = Mp4Reader.Boxes(_peek, 0, _size).FirstOrDefault(b => b.Type == "mdat");
        if (mdat.End <= mdat.Body)
        {
            log.Log(Level.Error, mdat.Type is null ? "simcorr failed: mdat atom not found" : "simcorr failed: empty mdat atom");
            return false;
        }
        long seed = opts.Long("simcorr");
        int level = opts.Flag("corrlvl") ? (int)Math.Clamp(opts.Long("corrlvl"), 1, 10) : 5;
        var damage = new SimCorruption(mdat.Body, mdat.End - mdat.Body, (ulong)seed, level);
        log.Log(Level.Notice, $"simcorr enabled: seed={seed} mdat={mdat.Body}-{mdat.End} corrlvl={level} blocks={damage.Blocks.Count}");
        for (int i = 0; i < damage.Blocks.Count; i++)
            log.Log(Level.Info, $"simcorr block {i} offset={damage.Blocks[i].Ofs} size={damage.Blocks[i].Size} seed={damage.Blocks[i].Seed}");
        _scan.Overlay = _side.Overlay = _peek.Overlay = damage;
        return true;
    }

    private bool AddVideo(long ofs, long size, long ctts)
    {
        if (ofs < _from || ofs > _stop) return false;
        if (size <= 0 || size >= _size || ofs < 0 || ofs + size > _size)
        {
            log.Log(Level.Error, $"add_video_samples: invalid size ({size})");
            return false;
        }
        _samples.Add(new SampleRec(ofs, size, _noctts ? 0 : (int)ctts, true));
        _videoCount++;
        return true;
    }

    private bool AddAudio(long ofs, long size, int track = -1)
    {
        if (ofs < _from || ofs > _stop) return false;
        if (size <= 0 || size >= _size || ofs < 0 || ofs + size > _size)
        {
            log.Log(Level.Error, $"addAudioSample: invalid size ({size})");
            return false;
        }
        _samples.Add(new SampleRec(ofs, size, 0, false, track));
        return true;
    }

    public int Run()
    {
        try
        {
            _handle = File.OpenHandle(_inputPath, options: FileOptions.SequentialScan);
            _size = RandomAccess.GetLength(_handle);
        }
        catch (Exception e) when (IsFileError(e))
        {
            log.Log(Level.Error, "error opening input file");
            return 1;
        }
        _scan = new FileWindow(_handle, _size, ScanBlock, OnBlock);
        _side = new FileWindow(_handle, _size, ScanBlock / 2, _ => ct.ThrowIfCancellationRequested());
        _peek = new FileWindow(_handle, _size, 1 << 16, _ => ct.ThrowIfCancellationRequested());
        log.Log(Level.Debug, $"input size = {_size}");

        if (opts.Flag("simcorr") && !SimulateCorruption()) return 1;
        LoadReference();
        if (opts.Flag("log") && !log.OpenFile("movdump.txt"))
            log.Log(Level.Error, "Could not open file \"movdump.txt\" for logging!");
        log.Log(Level.Notice, "---------reffile parameters----------");
        log.Log(Level.Info, $"fingerprint: {(_ref.Ok ? _ref.Fingerprint : "")}");
        log.Log(Level.Info, $"video codec       : {_ref.Video?.Fourcc}");
        log.Log(Level.Info, $"audio codec       : {_ref.Audio.FirstOrDefault()?.Fourcc}");
        log.Log(Level.Notice, "---------reffile parameters complete-----");

        if (opts.Flag("auto")) AutoSelect();
        if (opts.Int("entropy") > 0) Entropy(opts.Int("entropy"));

        _scanning = true;
        if (opts.Flag("sim"))
        {
            log.Log(Level.Warning, "simulating successful scan...");
            foreach (var s in _ref.VideoSamples) AddVideo(s.Ofs, s.Size, s.Ctts);
            foreach (var s in _ref.Audio.SelectMany(a => a.Samples()))
            {
                ct.ThrowIfCancellationRequested();
                AddAudio(s.Ofs, s.Size);
            }
        }
        else
        {
            SetWindow();
            if (_qtrc) ReconstructQt();
            else Scan();
            ReportGapAudio();
            if (_stop < _size) log.Log(Level.Notice, $"stopped: maxofs reached ({_stop})");
        }
        _scanning = false;

        if (opts.Flag("verify")) VerifySamples();
        bool written = WriteOutputs();
        if (opts.Flag("verout")) VerifyOutput();
        log.Log(Level.Info, "scan end");
        if (written) Progress(100);
        return written ? 0 : 1;
    }

    private RefFile TryParse(string path)
    {
        try
        {
            return Mp4Reader.Parse(path);
        }
        catch (Exception e)
        {
            log.Log(Level.Debug, $"cannot parse {path}: {e.Message}");
            return new RefFile();
        }
    }

    private void LoadReference()
    {
        var input = TryParse(_inputPath);
        bool refIsInput = SamePath(_refPath, _inputPath);
        if (refIsInput) _ref = input;
        else if (File.Exists(_refPath)) _ref = TryParse(_refPath);
        if (!_ref.Ok) log.Log(Level.Warning, "error opening reffile => poor repair results!");
        else if (refIsInput) log.Log(Level.Notice, "using input file as reference!");

        string vf = opts.Str("vf"), af = opts.Str("af");
        var p = new Params
        {
            VCodec = vf == "" ? "" : Params.Remap(vf.PadRight(4)[..4]),
            ACodec = af.Length > 4 ? af[..4] : af,
            Fps = opts.Num("fps"),
            Width = opts.Int("fw"),
            Height = opts.Int("fh"),
            Channels = opts.Int("ac"),
            Rate = opts.Int("ar"),
            Bits = opts.Int("ab"),
            ATracks = opts.Int("at"),
        };
        bool refFirst = opts.Flag("refprio");
        p.Fill(Params.From(refFirst ? _ref : input));
        p.Fill(Params.From(refFirst ? input : _ref));
        p.Fill(new Params { Fps = 29.97, VTimescale = 600, ACodec = "mp4a", Channels = 2, Rate = 48000, Bits = 16, ATracks = 1 });

        _videoCodec = p.VCodec;
        _audioCodec = p.ACodec;
        (_width, _height, _channels, _rate, _bits, _audioTracks) = (p.Width, p.Height, p.Channels, p.Rate, p.Bits, p.ATracks);
        _videoTimescale = p.VTimescale;
        // The epsilon keeps ts / (ts / delta) from truncating to delta - 1.
        _videoDelta = (uint)Math.Max(1, p.VTimescale / p.Fps + 1e-6);
        _refVideoFourcc = _ref.Video?.Fourcc ?? "";

        _noctts = opts.Flag("noctts");
        _canonRepi = opts.Flag("canonrepi");
        _canonCrm = opts.Flag("canoncrm");
        _qtrc = opts.Flag("qtrc");
        _pcmFilter = opts.Flag("pcm");
        _aacFilter = opts.Flag("aac");
    }

    private static bool SamePath(string a, string b) =>
        a != "" && b != "" && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private void AutoSelect()
    {
        if (_videoCodec == "CRAW")
        {
            var head = _scan.Get(0, ScanBlock);
            bool isFtyp = head.Length >= 12 && head.Slice(4, 4).SequenceEqual("ftyp"u8);
            bool wrapped = isFtyp && head.Length > 0x10000C && head[0x100000..].IndexOf("\0\0\0\u0018ftypcrx "u8) >= 0;
            bool payload = HasCrmPayload(head);
            if (payload)
            {
                _canonCrm = true;
                log.Log(Level.Notice, "auto selected Canon CRM payload recovery candidate");
            }
            if (wrapped)
            {
                _canonCrm = true;
                log.Log(Level.Notice, "auto selected Canon CRM wrapped-container candidate");
            }
            else if (!payload && isFtyp)
            {
                _qtrc = true;
                log.Log(Level.Notice, "auto selected QT reconstruction candidate");
            }
        }
        if (!_canonRepi)
        {
            long end = Math.Min(_size, 0x40000);
            for (long k = _scan.Find("repi"u8, 0, end); k >= 0 && k + 12 <= end; k = _scan.Find("repi"u8, k + 1, end))
            {
                var type = _scan.Get(k + 8, 4)[..4];
                if (!type.SequenceEqual("vide"u8) && !type.SequenceEqual("lpcm"u8)) continue;
                _canonRepi = true;
                log.Log(Level.Notice, "auto selected Canon REPI recovery candidate");
                break;
            }
        }
        if (_ref.Video is { } v && v.Ctts.All(c => c.Value == 0))
        {
            _noctts = true;
            log.Log(Level.Notice, "auto selected no-ctts output candidate");
        }
    }

    private bool HasCrmPayload(ReadOnlySpan<byte> head)
    {
        for (int i = 0; ; i++)
        {
            int k = head[i..].IndexOf(CrmMagic);
            if (k < 0 || (i += k) + 8 > head.Length) return false;
            uint n = head.U32(i + 4);
            if (n > 0x100000 && n + 0x368L < 200_000_000 && i + n + 0x368L <= _size) return true;
        }
    }

    private void Entropy(int kb)
    {
        log.Log(Level.Info, $"entropy {kb} - {kb} -- 0.0");
        Span<long> counts = stackalloc long[256];
        for (long ofs = 0, end; ofs < _size; ofs = end)
        {
            end = Math.Min(_size, ofs + kb * 1024L);
            counts.Clear();
            for (long p = ofs; p < end;)
            {
                var s = _side.Get(p, 1);
                if (s.IsEmpty) return;
                if (s.Length > end - p) s = s[..(int)(end - p)];
                foreach (byte b in s) counts[b]++;
                p += s.Length;
            }
            double h = 0;
            foreach (long c in counts)
                if (c > 0) h -= (double)c / (end - ofs) * Math.Log2((double)c / (end - ofs));
            log.Log(Level.Info, $"entropy {ofs / 1024,10} - {end / 1024,10} -- {h / 8,8:F4}");
        }
    }
}
