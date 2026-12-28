using System.Buffers.Binary;
using System.Text;

namespace VideoRepair.Engine;

internal readonly record struct OutSample(long Ofs, uint Size, uint Duration, int Ctts, bool Sync);

internal sealed class OutTrack
{
    public required bool IsVideo;
    public required string Fourcc;
    public required uint Timescale;
    public int Width, Height, Channels, Bits, Rate, Enda;
    public uint LpcmFlags;
    public byte[] Avcc = [], Hvcc = [], Colr = [], Esds = [], AudioExtra = [], Matrix = [];
    /// <summary>Reference stts, used when it covers exactly the recovered samples.</summary>
    public List<(uint Count, uint Value)>? Stts;
    public readonly List<OutSample> Samples = [];
}

/// <summary>Growing big-endian buffer with nested boxes; the moov is built here in memory.</summary>
internal sealed class BoxWriter
{
    private byte[] _buf = new byte[1 << 16];
    private int _len;

    public ReadOnlySpan<byte> Written => _buf.AsSpan(0, _len);

    /// <summary>Reserves n zeroed bytes.</summary>
    public Span<byte> Zero(int n)
    {
        if (_len + (long)n > _buf.Length) Array.Resize(ref _buf, checked((int)Math.Min(Array.MaxLength, Math.Max(_buf.Length * 2L, _len + (long)n))));
        _len += n;
        return _buf.AsSpan(_len - n, n);
    }

    public void U16(int v) => BinaryPrimitives.WriteUInt16BigEndian(Zero(2), (ushort)v);
    public void U32(long v) => BinaryPrimitives.WriteUInt32BigEndian(Zero(4), (uint)v);
    public void U64(long v) => BinaryPrimitives.WriteInt64BigEndian(Zero(8), v);
    public void F64(double v) => BinaryPrimitives.WriteDoubleBigEndian(Zero(8), v);
    public void Bytes(ReadOnlySpan<byte> b) => b.CopyTo(Zero(b.Length));

    public int Begin(ReadOnlySpan<byte> type)
    {
        int at = _len;
        U32(0);
        Bytes(type);
        return at;
    }

    public int BeginFull(ReadOnlySpan<byte> type, int flags = 0)
    {
        int at = Begin(type);
        U32(flags);
        return at;
    }

    public void End(int at) => BinaryPrimitives.WriteUInt32BigEndian(_buf.AsSpan(at), (uint)(_len - at));

    public void Box(ReadOnlySpan<byte> type, ReadOnlySpan<byte> payload)
    {
        int b = Begin(type);
        Bytes(payload);
        End(b);
    }
}

/// <summary>Sequential writer: ftyp, 64-bit mdat header patched at the end, payload in sample order, moov at the tail.</summary>
internal sealed class Mp4StreamWriter : IDisposable
{
    private readonly FileStream _f;
    private readonly long _mdatOfs;
    private readonly uint _timescale;
    private readonly List<OutTrack> _tracks;
    private long _pos;

    public Mp4StreamWriter(string path, uint movieTimescale, byte[] ftyp, List<OutTrack> tracks)
    {
        _timescale = movieTimescale;
        _tracks = tracks;
        _f = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        var head = new BoxWriter();
        if (ftyp.AsSpan().Slice(Math.Min(4, ftyp.Length)).StartsWith("ftyp"u8)) head.Bytes(ftyp);
        else head.Box("ftyp"u8, "isom\0\0\u0002\0isomiso2mp41"u8);
        _mdatOfs = head.Written.Length;
        head.U32(1);
        head.Bytes("mdat"u8);
        head.U64(0);
        _f.Write(head.Written);
        _pos = head.Written.Length;
    }

    public void Append(ReadOnlySpan<byte> data) => _f.Write(data);

    /// <summary>Registers the last <paramref name="size"/> appended bytes as one sample.</summary>
    public void EndSample(OutTrack track, uint size, uint duration, int ctts, bool sync = true)
    {
        track.Samples.Add(new OutSample(_pos, size, duration, ctts, sync));
        _pos += size;
    }

    public void Complete()
    {
        _f.Write(BuildMoov());
        _f.Position = _mdatOfs + 8;
        Span<byte> size = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(size, _pos - _mdatOfs);
        _f.Write(size);
        _f.Flush();
    }

    public void Dispose() => _f.Dispose();

    private static ReadOnlySpan<byte> Identity =>
    [
        0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x40, 0, 0, 0,
    ];

    private static List<(uint Count, uint Value)> Runs(List<OutSample> samples, Func<OutSample, uint> value)
    {
        var runs = new List<(uint Count, uint Value)>();
        foreach (var s in samples)
        {
            uint v = value(s);
            if (runs.Count > 0 && runs[^1].Value == v) runs[^1] = (runs[^1].Count + 1, v);
            else runs.Add((1, v));
        }
        return runs;
    }

    private static long Total(List<(uint Count, uint Value)> runs) => runs.Sum(r => (long)r.Count * r.Value);

    private long ToMovieTime(long mediaDuration, OutTrack t) => (long)Math.Round((double)mediaDuration * _timescale / t.Timescale);

    /// <summary>
    /// Duration of the track on the presentation timeline. Holes left by lost pictures make it longer than the sum of
    /// the sample durations, and an edit list of only that length would hide the last pictures.
    /// </summary>
    private static long Presentation(OutTrack t)
    {
        long time = 0, end = 0;
        foreach (var (s, duration) in t.Samples.Zip(Durations(t).SelectMany(r => Enumerable.Repeat(r.Value, (int)r.Count))))
        {
            end = Math.Max(end, time + s.Ctts + duration);
            time += duration;
        }
        return Math.Max(time, end - Math.Max(0, t.Samples.Count > 0 ? t.Samples[0].Ctts : 0));
    }

    private static List<(uint Count, uint Value)> Durations(OutTrack t) => t.Stts ?? Runs(t.Samples, s => s.Duration);

    private ReadOnlySpan<byte> BuildMoov()
    {
        var w = new BoxWriter();
        var durations = _tracks.Select(t => (t.IsVideo, Dur: ToMovieTime(Presentation(t), t))).ToList();
        int v = durations.FindIndex(d => d.IsVideo);

        int moov = w.Begin("moov"u8);
        int mvhd = w.BeginFull("mvhd"u8);
        w.Zero(8);
        w.U32(_timescale);
        w.U32(v >= 0 ? durations[v].Dur : durations.Max(d => d.Dur));
        w.U32(0x00010000);
        w.U16(0x0100);
        w.Zero(10);
        w.Bytes(Identity);
        w.Zero(24);
        w.U32(_tracks.Count + 1);
        w.End(mvhd);
        for (int i = 0; i < _tracks.Count; i++) WriteTrak(w, _tracks[i], i + 1);
        w.End(moov);
        return w.Written;
    }

    private void WriteTrak(BoxWriter w, OutTrack t, int id)
    {
        // Samples that are contiguous in mdat share a chunk.
        var chunks = new List<(long Ofs, uint Count)>();
        long prevEnd = -1;
        foreach (var s in t.Samples)
        {
            if (s.Ofs == prevEnd) chunks[^1] = (chunks[^1].Ofs, chunks[^1].Count + 1);
            else chunks.Add((s.Ofs, 1));
            prevEnd = s.Ofs + s.Size;
        }
        var stts = Durations(t);
        long mediaDur = Total(stts), movieDur = ToMovieTime(Presentation(t), t);

        int trak = w.Begin("trak"u8);

        int b = w.BeginFull("tkhd"u8, 0x0F);
        w.Zero(8);
        w.U32(id);
        w.Zero(4);
        w.U32(movieDur);
        w.Zero(12);
        w.U16(0x0100);
        w.U16(0);
        w.Bytes(t.IsVideo && t.Matrix.Length == 36 && t.Matrix.AsSpan().ContainsAnyExcept((byte)0) ? t.Matrix : Identity);
        w.U32(t.IsVideo ? (long)t.Width << 16 : 0);
        w.U32(t.IsVideo ? (long)t.Height << 16 : 0);
        w.End(b);

        if (t.IsVideo && movieDur != 0)
        {
            // Shift the composition timeline so the first frame starts at 0 when ctts starts above 0.
            int edts = w.Begin("edts"u8);
            b = w.BeginFull("elst"u8);
            w.U32(1);
            w.U32(movieDur);
            w.U32(t.Samples.Count > 0 ? Math.Max(0, t.Samples[0].Ctts) : 0);
            w.U32(0x00010000);
            w.End(b);
            w.End(edts);
        }

        int mdia = w.Begin("mdia"u8);
        b = w.BeginFull("mdhd"u8);
        w.Zero(8);
        w.U32(t.Timescale);
        w.U32(mediaDur);
        w.U16(0x55C4);
        w.U16(0);
        w.End(b);
        WriteHdlr(w, "mhlr"u8, t.IsVideo ? "vide"u8 : "soun"u8);

        int minf = w.Begin("minf"u8);
        b = w.BeginFull(t.IsVideo ? "vmhd"u8 : "smhd"u8, t.IsVideo ? 1 : 0);
        w.Zero(2);
        if (t.IsVideo) for (int i = 0; i < 3; i++) w.U16(0x8000);
        else w.Zero(2);
        w.End(b);
        WriteHdlr(w, "dhlr"u8, "alis"u8);
        int dinf = w.Begin("dinf"u8);
        b = w.BeginFull("dref"u8);
        w.U32(1);
        w.End(w.BeginFull("alis"u8, 1));
        w.End(b);
        w.End(dinf);

        int stbl = w.Begin("stbl"u8);
        WriteStsd(w, t);
        WritePairs(w, "stts"u8, stts);
        if (t.IsVideo) WritePairs(w, "ctts"u8, Runs(t.Samples, s => (uint)s.Ctts));

        if (t.IsVideo && t.Samples.Exists(s => !s.Sync))
        {
            // The first sample always counts: without a sync sample to start from, players skip ahead to the next one.
            var sync = Enumerable.Range(0, t.Samples.Count).Where(i => i == 0 || t.Samples[i].Sync).ToList();
            b = w.BeginFull("stss"u8);
            w.U32(sync.Count);
            foreach (int i in sync) w.U32(i + 1);
            w.End(b);
        }

        var stsc = new List<(int First, uint Count)>();
        for (int i = 0; i < chunks.Count; i++)
            if (stsc.Count == 0 || stsc[^1].Count != chunks[i].Count) stsc.Add((i + 1, chunks[i].Count));
        b = w.BeginFull("stsc"u8);
        w.U32(stsc.Count);
        foreach (var (first, count) in stsc)
        {
            w.U32(first);
            w.U32(count);
            w.U32(1);
        }
        w.End(b);

        b = w.BeginFull("stsz"u8);
        w.U32(0);
        w.U32(t.Samples.Count);
        foreach (var s in t.Samples) w.U32(s.Size);
        w.End(b);

        b = w.BeginFull("co64"u8);
        w.U32(chunks.Count);
        foreach (var (ofs, _) in chunks) w.U64(ofs);
        w.End(b);

        w.End(stbl);
        w.End(minf);
        w.End(mdia);
        w.End(trak);
    }

    private static void WriteHdlr(BoxWriter w, ReadOnlySpan<byte> component, ReadOnlySpan<byte> subtype)
    {
        int b = w.BeginFull("hdlr"u8);
        w.Bytes(component);
        w.Bytes(subtype);
        w.Zero(13);
        w.End(b);
    }

    private static void WritePairs(BoxWriter w, ReadOnlySpan<byte> type, List<(uint Count, uint Value)> runs)
    {
        int b = w.BeginFull(type);
        w.U32(runs.Count);
        foreach (var (count, value) in runs)
        {
            w.U32(count);
            w.U32(value);
        }
        w.End(b);
    }

    private static void WriteStsd(BoxWriter w, OutTrack t)
    {
        byte[] fourcc = Encoding.Latin1.GetBytes(t.Fourcc.PadRight(4)[..4]);
        int stsd = w.BeginFull("stsd"u8);
        w.U32(1);
        int entry = w.Begin(fourcc);
        w.Zero(6);
        w.U16(1); // data reference index
        if (t.IsVideo) WriteVideoEntry(w, t);
        else WriteAudioEntry(w, t, fourcc);
        w.End(entry);
        w.End(stsd);
    }

    private static void WriteVideoEntry(BoxWriter w, OutTrack t)
    {
        w.Zero(12);
        w.U32(0x200); // spatial quality
        w.U16(t.Width);
        w.U16(t.Height);
        w.U32(0x00480000);
        w.U32(0x00480000);
        w.U32(0);
        w.U16(1);
        w.Zero(32); // compressor name
        w.U16(0x18);
        w.U16(0xFFFF);
        if (t.Hvcc.Length > 0) w.Box("hvcC"u8, t.Hvcc);
        else if (t.Avcc.Length > 0) w.Box("avcC"u8, t.Avcc);
        if (t.Colr.Length > 0) w.Box("colr"u8, t.Colr);
        if (t.Esds.Length > 0) w.Box("esds"u8, t.Esds);
    }

    private static void WriteAudioEntry(BoxWriter w, OutTrack t, byte[] fourcc)
    {
        int bytes = t.Bits / 8, frame = bytes * t.Channels;
        bool v2 = t.Fourcc == "lpcm", v1 = !v2 && t.Enda != 0;
        w.U16(v2 ? 2 : v1 ? 1 : 0);
        w.Zero(6);
        w.U16(v2 ? 3 : t.Channels);
        w.U16(v2 || v1 ? 16 : t.Bits);
        w.U16(v2 ? 0xFFFE : 0);
        w.U16(0);
        w.U32(v2 ? 0x00010000 : (long)(t.Rate & 0xFFFF) << 16);
        if (v2)
        {
            w.U32(72); // size of the fixed part of the entry
            w.F64(t.Rate);
            w.U32(t.Channels);
            w.U32(0x7F000000);
            w.U32(t.Bits);
            w.U32(t.LpcmFlags != 0 ? t.LpcmFlags : t.Enda == 1 ? 0x0E : 0x0C);
            w.U32(frame);
            w.U32(1);
        }
        else if (v1)
        {
            w.U32(1);
            w.U32(Math.Max(1, bytes));
            w.U32(Math.Max(1, frame));
            w.U32(t.Bits == 8 ? 1 : 2);
            int wave = w.Begin("wave"u8);
            w.Box("frma"u8, fourcc);
            int enda = w.Begin("enda"u8);
            w.U16(t.Enda);
            w.End(enda);
            w.U32(8); // terminator atom
            w.U32(0);
            w.End(wave);
        }
        else
        {
            if (t.Esds.Length > 0) w.Box("esds"u8, t.Esds);
            w.Bytes(t.AudioExtra);
        }
    }
}
