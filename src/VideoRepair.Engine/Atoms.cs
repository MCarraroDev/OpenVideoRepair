namespace VideoRepair.Engine;

/// <summary>Recovery steps that rely on stray QuickTime atoms: -qtrc and the clip changes of -nfd.</summary>
internal sealed partial class Engine
{
    private const int MaxAtoms = 1 << 20;

    // -nfd state: atoms still ahead of the scan and the sample count seen at the previous one
    private List<(long Tag, string Type)> _clipAtoms = [];
    private int _clipAtom, _atomSamples = -1, _atomRepeats;
    /// <summary>Index in _samples where every clip after the first one starts.</summary>
    private readonly List<int> _clipStarts = [];

    /// <summary>Offsets of every occurrence of the given type codes in the input, in file order.</summary>
    private List<(long Tag, string Type)> FindAtoms(params string[] types)
    {
        var tags = types.Select(t => (Type: t, Bytes: System.Text.Encoding.ASCII.GetBytes(t))).ToArray();
        var found = new List<(long Tag, string Type)>();
        for (long ofs = 0; ofs + 4 <= _size && found.Count < MaxAtoms;)
        {
            var s = _side.Get(ofs, 4);
            if (s.Length < 4) break;
            foreach (var (type, bytes) in tags)
                for (int i = 0, k; (k = s[i..].IndexOf(bytes)) >= 0; i += k + 1) found.Add((ofs + i + k, type));
            ofs += s.Length - 3;
        }
        found.Sort();
        return found;
    }

    private bool IsFtyp(long tag) => tag >= 4 && PeekU32(tag - 4) is >= 16 and <= 0x400 and var size && size % 4 == 0;

    // -- New file detection (-nfd) -----------------------------------------------------

    private void PrepareClipSplit()
    {
        if (opts.Flag("nfd")) _clipAtoms = FindAtoms("ftyp", "mdat", "ctts", "stsc", "stco", "stsz", "co64");
    }

    /// <summary>
    /// Called before the video sample at ofs is added. Six table or file atoms in a row without a new sample, or a
    /// valid ftyp, mean that the samples so far belong to a finished clip of at least 30 samples.
    /// </summary>
    private void StartClipAt(long ofs)
    {
        const int MinSamples = 30, MinRepeats = 5;
        for (; _clipAtom < _clipAtoms.Count && _clipAtoms[_clipAtom].Tag < ofs; _clipAtom++)
        {
            int count = _samples.Count - (_clipStarts.Count > 0 ? _clipStarts[^1] : 0);
            _atomRepeats = count == _atomSamples ? _atomRepeats + 1 : 0;
            _atomSamples = count;
            var (tag, type) = _clipAtoms[_clipAtom];
            if (count < MinSamples || (_atomRepeats < MinRepeats && !(type == "ftyp" && IsFtyp(tag)))) continue;

            log.Log(Level.Notice, $"nfd at {tag} samples {count}");
            _clipStarts.Add(_samples.Count);
            // The next clip is matched against the reference from its beginning.
            _videoCount = _gapIndex = _pocCounter = _pocAgreed = 0;
            _pocValid = false;
            _hevcRestart = true;
        }
    }

    // -- QuickTime table reconstruction (-qtrc) ------------------------------------------

    private void ReconstructQt()
    {
        const long MaxSamples = 100_000_000;
        log.Log(Level.Notice, "QT reconstruction...");
        var tracks = new List<(RefTrack Track, long Shift, Dictionary<string, byte[]> Tables)>();
        long shift = 0, lastFtyp = -1;
        string handler = "";
        bool open = false;
        foreach (var (tag, type) in FindAtoms("ftyp", "hdlr", "stbl", "stsc", "stco", "co64", "stsz", "ctts"))
        {
            ct.ThrowIfCancellationRequested();
            if (type == "ftyp")
            {
                if (!IsFtyp(tag)) continue;
                if (lastFtyp >= 0 && tag - lastFtyp <= 0x400) log.Log(Level.Warning, "too many successive ftyp atoms - ftyp ignored");
                else shift = tag - 4; // chunk offsets count from the start of their own file
                lastFtyp = tag;
                continue;
            }
            if (type == "stbl")
            {
                open = false;
                continue;
            }
            if (type == "hdlr")
            {
                // The second hdlr of a QuickTime track (dhlr) describes the data reference, not the media.
                var h = Peek(tag + 8, 8);
                if (h.Length >= 8 && !h.StartsWith("dhlr"u8)) handler = System.Text.Encoding.Latin1.GetString(h.Slice(4, 4));
                continue;
            }
            if (ReadTable(tag, type) is not { } table) continue;
            string key = type == "co64" ? "stco" : type;
            if (!open || tracks[^1].Tables.ContainsKey(key))
            {
                if (handler == "" && tracks.Count < _ref.Tracks.Count) handler = _ref.Tracks[tracks.Count].Handler;
                log.Log(Level.Info, handler switch { "vide" => "*** new video track ***", "soun" => "*** new audio track ***", _ => "*** new unknown track type ***" });
                tracks.Add((new RefTrack { Handler = handler }, shift, []));
                handler = "";
                open = true;
            }
            tracks[^1].Tables[key] = table;
            if (key != type) tracks[^1].Tables["co64"] = table;
        }

        var samples = new List<SampleRec>();
        int audio = 0;
        long outside = 0;
        foreach (var (track, start, tables) in tracks)
        {
            if (!track.IsVideo && !track.IsAudio) continue;
            bool wide = tables.ContainsKey("co64");
            Mp4Reader.ParseTables(track, tables.GetValueOrDefault("ctts"), tables.GetValueOrDefault("stsz"), tables.GetValueOrDefault("stsc"),
                wide ? default : tables.GetValueOrDefault("stco"), tables.GetValueOrDefault("co64"));
            int index = track.IsAudio ? audio++ : -1;
            if (track.TableCount is 0 or > MaxSamples || track.ChunkSpc.All(n => n == 0))
            {
                log.Log(Level.Error, "invalid data - cannot reconstruct track");
                continue;
            }
            log.Log(Level.Info, $"{track.Handler} track: samples={track.TableCount} filestart={start}");
            // Fixed-size audio samples are single PCM frames, so whole chunks are taken.
            var source = track.IsAudio && track.FixedSize != 0
                ? track.ChunkOffsets.Zip(track.ChunkSizes(), (ofs, size) => new SampleRec(ofs, size, 0, false))
                : track.Samples();
            foreach (var s in source)
            {
                if (s.Size == 0) continue;
                if (s.Size < 0 || s.Ofs < 0 || start + s.Ofs + s.Size > _size) outside++;
                else samples.Add(s with { Ofs = start + s.Ofs, Track = index });
            }
        }
        if (outside > 0) log.Log(Level.Warning, $"QT reconstruction: {outside} samples lie outside the file");
        if (samples.Count == 0) log.Log(Level.Error, "invalid data - cannot reconstruct");

        long last = -1;
        foreach (var s in samples.OrderBy(s => s.Ofs))
        {
            if (s.Ofs == last) continue; // the same tables can be stored twice
            last = s.Ofs;
            if (s.IsVideo) AddVideo(s.Ofs, s.Size, s.Ctts);
            else AddAudio(s.Ofs, s.Size, audio > 1 ? s.Track : -1);
        }
        log.Log(Level.Info, $"QT reconstruction done samples={_samples.Count}");
    }

    /// <summary>Payload of a sample table atom, or null when its size does not agree with its entry count.</summary>
    private byte[]? ReadTable(long tag, string type)
    {
        long size = tag < 4 ? 0 : PeekU32(tag - 4);
        if (size < 16 || tag - 4 + size > _size) return null;
        var h = Peek(tag + 4, 12);
        if (h.Length < 12 || h.U32(0) >> 24 > 1) return null;
        bool stsz = type == "stsz";
        long count = h.U32(stsz ? 8 : 4), entry = type switch { "stsc" => 12, "stsz" => h.U32(4) != 0 ? 0 : 4, "stco" => 4, _ => 8 };
        if (count == 0 || (stsz ? 20 : 16) + count * entry != size || size > int.MaxValue / 2) return null;
        var table = new byte[size - 8];
        for (int n, got = 0; got < table.Length; got += n)
        {
            var s = _side.Get(tag + 4 + got, 1);
            n = Math.Min(s.Length, table.Length - got);
            if (n == 0) return null;
            s[..n].CopyTo(table.AsSpan(got));
        }
        return table;
    }
}
