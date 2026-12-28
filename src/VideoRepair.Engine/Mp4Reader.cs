using System.Buffers.Binary;
using System.Text;

namespace VideoRepair.Engine;

internal readonly record struct SampleRec(long Ofs, long Size, int Ctts, bool IsVideo, int Track = -1, bool Sync = true);

internal readonly record struct Box(string Type, long Start, long Body, long End);

internal sealed record AvcConfig(byte[] Raw, int LengthSize, byte[]? Sps, byte[]? Pps);

internal sealed record HvcConfig(byte[] Raw, int LengthSize, List<byte[]> Nalus);

/// <summary>Bytes between two video chunks: an audio chunk of one track, or anything else when Track is -1.</summary>
internal readonly record struct GapChunk(long Size, int Track);

/// <summary>Consecutive entries of <see cref="RefFile.Gaps"/> that no video chunk interrupts.</summary>
internal readonly record struct GapRun(int First, int Count, long Total);

internal sealed class RefTrack
{
    public string Handler = "";
    public string Fourcc = "";
    public uint Timescale;
    public long Duration;
    public int Width, Height;
    public byte[] Matrix = [];

    public uint FixedSize;
    public uint SampleCount;
    public uint[] SampleSizes = [];
    public long[] ChunkOffsets = [];
    public uint[] ChunkSpc = [];
    public List<(uint Count, uint Value)> Stts = [];
    public List<(uint Count, uint Value)> Ctts = [];

    public AvcConfig? Avcc;
    public HvcConfig? Hvcc;
    public byte[] Colr = [];

    public int Channels = 2, Bits = 16, Rate, Enda;
    public uint LpcmFlags;
    public byte[] AudioExtra = [];
    /// <summary>esds payload (version/flags + descriptors) of either a video or an audio entry.</summary>
    public byte[] Esds = [];

    public bool IsVideo => Handler == "vide";
    public bool IsAudio => Handler == "soun";
    public uint Delta => Stts.Count > 0 ? Stts[0].Value : 0;
    public long TableCount => FixedSize != 0 ? SampleCount : SampleSizes.Length;

    /// <summary>Samples in file order, computed on the fly: PCM tracks hold one entry per audio frame.</summary>
    public IEnumerable<SampleRec> Samples()
    {
        long si = 0, total = TableCount, run = Ctts.Count > 0 ? Ctts[0].Count : 0;
        int ci = 0;
        for (int c = 0; c < ChunkOffsets.Length; c++)
        {
            long cur = ChunkOffsets[c];
            for (uint k = 0; k < ChunkSpc[c] && si < total; k++, si++)
            {
                long size = FixedSize != 0 ? FixedSize : SampleSizes[si];
                while (run == 0 && ci < Ctts.Count) run = ++ci < Ctts.Count ? Ctts[ci].Count : 0;
                int ctts = 0;
                if (run > 0)
                {
                    ctts = IsVideo ? (int)Ctts[ci].Value : 0;
                    run--;
                }
                yield return new SampleRec(cur, size, ctts, IsVideo);
                cur += size;
            }
        }
    }

    /// <summary>Byte size of every chunk.</summary>
    public IEnumerable<long> ChunkSizes()
    {
        long si = 0, total = TableCount;
        foreach (uint per in ChunkSpc)
        {
            long end = Math.Min(total, si + per), sum = 0;
            if (FixedSize != 0) sum = (end - si) * FixedSize;
            else for (long i = si; i < end; i++) sum += SampleSizes[i];
            si = end;
            yield return sum;
        }
    }
}

internal sealed class RefFile
{
    public long Size;
    public byte[] Ftyp = [];
    public uint MovieTimescale = 1000;
    public List<RefTrack> Tracks = [];
    public List<RefTrack> Audio = [];
    public RefTrack? Video;
    public SampleRec[] VideoSamples = [];

    // metrics used by the scanners
    public long VMin, VMax;
    public long AudioChunkMax, AudioPerChunk;
    /// <summary>Everything the reference stores between its video chunks, in file order.</summary>
    public List<GapChunk> Gaps = [];
    public List<GapRun> GapRuns = [];
    /// <summary>One run of every distinct length, most frequent first.</summary>
    public GapRun[] GapKinds = [];
    /// <summary>Gap bytes that follow each video sample.</summary>
    public long[] GapAfter = [];
    /// <summary>GapAfter repeats every GapPeriod samples from GapPeriodStart on; 0 when it does not repeat.</summary>
    public int GapPeriod, GapPeriodStart;
    public string Fingerprint = "";

    public bool Ok => Video is not null || Audio.Count > 0;
}

/// <summary>Walks sibling boxes inside an in-memory box payload.</summary>
internal ref struct BoxIter(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;
    private int _pos;

    public ReadOnlySpan<byte> Type { get; private set; }
    public ReadOnlySpan<byte> Body { get; private set; }
    /// <summary>The whole box, header included.</summary>
    public ReadOnlySpan<byte> Whole { get; private set; }

    public bool Next()
    {
        var rest = _data[_pos..];
        if (!Mp4Reader.Header(rest, rest.Length, out int hdr, out long size)) return false;
        Whole = rest[..(int)size];
        Type = Whole.Slice(4, 4);
        Body = Whole[hdr..];
        _pos += (int)size;
        return true;
    }

    public static ReadOnlySpan<byte> Find(ReadOnlySpan<byte> data, ReadOnlySpan<byte> type)
    {
        var it = new BoxIter(data);
        while (it.Next())
            if (it.Type.SequenceEqual(type)) return it.Body;
        return default;
    }
}

internal static class Mp4Reader
{
    /// <summary>Decodes a box header; false when it is truncated or does not fit in <paramref name="avail"/>.</summary>
    public static bool Header(ReadOnlySpan<byte> s, long avail, out int hdr, out long size)
    {
        hdr = 8;
        size = 0;
        if (s.Length < 8) return false;
        size = s.U32(0);
        if (size == 1)
        {
            if (s.Length < 16) return false;
            hdr = 16;
            size = (long)s.U64(8);
        }
        else if (size == 0) size = avail;
        return size >= hdr && size <= avail;
    }

    public static IEnumerable<Box> Boxes(FileWindow win, long pos, long end)
    {
        while (pos + 8 <= end)
        {
            var s = win.Get(pos, 16);
            if (!Header(s, end - pos, out int hdr, out long size)) yield break;
            yield return new Box(Encoding.Latin1.GetString(s.Slice(4, 4)), pos, pos + hdr, pos + size);
            pos += size;
        }
    }

    public static void Dump(string path, Action<string> line)
    {
        using var handle = File.OpenHandle(path);
        using var win = new FileWindow(handle, RandomAccess.GetLength(handle), 1 << 16);
        line("---------------- QTDump -------------");
        Walk(0, win.Size, 0);

        void Walk(long start, long end, int depth)
        {
            foreach (var b in Boxes(win, start, end))
            {
                line($"{new string(' ', depth * 2)}{b.Type} ofs={b.Start} size={b.End - b.Start}");
                if (depth >= 3) continue;
                if (b.Type is "moov" or "trak" or "mdia" or "minf" or "stbl" or "dinf" or "edts" or "udta") Walk(b.Body, b.End, depth + 1);
                else if (b.Type == "meta") Walk(b.Body + 4, b.End, depth + 1);
            }
        }
    }

    public static RefFile Parse(string path)
    {
        using var handle = File.OpenHandle(path);
        using var win = new FileWindow(handle, RandomAccess.GetLength(handle), 1 << 16);
        var r = new RefFile { Size = win.Size };
        byte[]? moov = null;
        foreach (var b in Boxes(win, 0, win.Size))
        {
            if (b.Type == "ftyp" && r.Ftyp.Length == 0 && b.End - b.Start <= 0x100) r.Ftyp = ReadAll(handle, b.Start, b.End);
            else if (b.Type == "moov" && moov is null) moov = ReadAll(handle, b.Body, b.End);
        }
        if (moov is null) return r;

        var mvhd = BoxIter.Find(moov, "mvhd"u8);
        if (mvhd.Length >= 20) r.MovieTimescale = mvhd.U32(mvhd[0] == 1 ? 20 : 12);
        var it = new BoxIter(moov);
        while (it.Next())
        {
            if (!it.Type.SequenceEqual("trak"u8) || ParseTrak(it.Body) is not { } tr) continue;
            r.Tracks.Add(tr);
            if (tr.IsVideo) r.Video ??= tr;
            else if (tr.IsAudio) r.Audio.Add(tr);
        }
        ComputeMetrics(r);
        return r;
    }

    private static byte[] ReadAll(Microsoft.Win32.SafeHandles.SafeFileHandle handle, long start, long end)
    {
        var buf = new byte[checked((int)(end - start))];
        for (int n, got = 0; got < buf.Length; got += n)
        {
            n = RandomAccess.Read(handle, buf.AsSpan(got), start + got);
            if (n == 0) throw new EndOfStreamException();
        }
        return buf;
    }

    private static RefTrack? ParseTrak(ReadOnlySpan<byte> trak)
    {
        var tr = new RefTrack();
        var tkhd = BoxIter.Find(trak, "tkhd"u8);
        // The version 1 header carries 64-bit times, so its matrix sits 12 bytes later than in version 0.
        int m = tkhd.Length > 0 && tkhd[0] == 1 ? 52 : 40;
        if (tkhd.Length >= m + 44)
        {
            tr.Matrix = tkhd.Slice(m, 36).ToArray();
            tr.Width = (int)(tkhd.U32(m + 36) >> 16);
            tr.Height = (int)(tkhd.U32(m + 40) >> 16);
        }
        var mdia = BoxIter.Find(trak, "mdia"u8);
        var mdhd = BoxIter.Find(mdia, "mdhd"u8);
        if (mdhd.Length >= 32 && mdhd[0] == 1)
        {
            tr.Timescale = mdhd.U32(20);
            tr.Duration = (long)mdhd.U64(24);
        }
        else if (mdhd.Length >= 20)
        {
            tr.Timescale = mdhd.U32(12);
            tr.Duration = mdhd.U32(16);
        }
        var hdlr = BoxIter.Find(mdia, "hdlr"u8);
        if (hdlr.Length >= 12) tr.Handler = Encoding.Latin1.GetString(hdlr.Slice(8, 4));
        var stbl = BoxIter.Find(BoxIter.Find(mdia, "minf"u8), "stbl"u8);
        if (stbl.IsEmpty) return null;

        ParseStsd(BoxIter.Find(stbl, "stsd"u8), tr);
        tr.Stts = Pairs(BoxIter.Find(stbl, "stts"u8));
        ParseTables(tr, BoxIter.Find(stbl, "ctts"u8), BoxIter.Find(stbl, "stsz"u8), BoxIter.Find(stbl, "stsc"u8),
            BoxIter.Find(stbl, "stco"u8), BoxIter.Find(stbl, "co64"u8));
        return tr;
    }

    /// <summary>Fills the sample layout of a track from the payloads of its table boxes.</summary>
    public static void ParseTables(RefTrack tr, ReadOnlySpan<byte> ctts, ReadOnlySpan<byte> stsz, ReadOnlySpan<byte> stsc, ReadOnlySpan<byte> stco, ReadOnlySpan<byte> co64)
    {
        tr.Ctts = Pairs(ctts);
        if (stsz.Length >= 12)
        {
            tr.FixedSize = stsz.U32(4);
            tr.SampleCount = stsz.U32(8);
            if (tr.FixedSize == 0) tr.SampleSizes = Table32(stsz[12..], tr.SampleCount);
        }

        if (co64.Length >= 8)
        {
            tr.ChunkOffsets = new long[Math.Min(co64.U32(4), (co64.Length - 8) / 8)];
            for (int i = 0; i < tr.ChunkOffsets.Length; i++) tr.ChunkOffsets[i] = (long)co64.U64(8 + i * 8);
        }
        else if (stco.Length >= 8) tr.ChunkOffsets = Array.ConvertAll(Table32(stco[8..], stco.U32(4)), v => (long)v);

        tr.ChunkSpc = new uint[tr.ChunkOffsets.Length];
        if (stsc.Length >= 8)
        {
            int n = (int)Math.Min(stsc.U32(4), (stsc.Length - 8) / 12);
            for (int i = 0; i < n; i++)
            {
                long first = stsc.U32(8 + i * 12), next = i + 1 < n ? stsc.U32(20 + i * 12) : long.MaxValue;
                if (first < 1) continue;
                for (long c = first; c < next && c <= tr.ChunkSpc.Length; c++) tr.ChunkSpc[c - 1] = stsc.U32(12 + i * 12);
            }
        }
    }

    private static uint[] Table32(ReadOnlySpan<byte> data, uint count)
    {
        var t = new uint[Math.Min(count, data.Length / 4)];
        for (int i = 0; i < t.Length; i++) t[i] = data.U32(i * 4);
        return t;
    }

    private static List<(uint, uint)> Pairs(ReadOnlySpan<byte> box)
    {
        var list = new List<(uint, uint)>();
        if (box.Length < 8) return list;
        int n = (int)Math.Min(box.U32(4), (box.Length - 8) / 8);
        for (int i = 0; i < n; i++) list.Add((box.U32(8 + i * 8), box.U32(12 + i * 8)));
        return list;
    }

    /// <summary>First sample entry of an stsd box.</summary>
    private static void ParseStsd(ReadOnlySpan<byte> stsd, RefTrack tr)
    {
        if (stsd.Length < 16 || stsd.U32(4) < 1) return;
        var e = stsd[8..];
        uint size = e.U32(0);
        if (size >= 8 && size < e.Length) e = e[..(int)size];
        tr.Fourcc = Encoding.Latin1.GetString(e.Slice(4, 4));

        if (tr.IsVideo && e.Length >= 86)
        {
            tr.Width = e.U16(32);
            tr.Height = e.U16(34);
            var it = new BoxIter(e[86..]);
            while (it.Next())
            {
                if (it.Type.SequenceEqual("avcC"u8)) tr.Avcc = ParseAvcc(it.Body);
                else if (it.Type.SequenceEqual("hvcC"u8)) tr.Hvcc = ParseHvcc(it.Body);
                else if (it.Type.SequenceEqual("colr"u8)) tr.Colr = it.Body.ToArray();
                else if (it.Type.SequenceEqual("esds"u8)) tr.Esds = it.Body.ToArray();
            }
        }
        else if (tr.IsAudio && e.Length >= 36)
        {
            int version = e.U16(16), ext = 36;
            tr.Channels = e.U16(24);
            tr.Bits = e.U16(26);
            tr.Rate = e.U16(32);
            if (version == 1 && e.Length >= 52) ext = 52;
            else if (version == 2 && e.Length >= 72)
            {
                tr.Rate = (int)BinaryPrimitives.ReadDoubleBigEndian(e[40..]);
                tr.Channels = (int)e.U32(48);
                tr.Bits = (int)e.U32(56);
                tr.LpcmFlags = e.U32(60);
                tr.Enda = (tr.LpcmFlags & 2) != 0 ? 1 : 2;
                ext = 72;
            }
            // QuickTime version 1 entries always say 16 bits; the fourcc is authoritative for wider PCM.
            tr.Bits = tr.Fourcc switch { "in24" => 24, "in32" or "fl32" => 32, "fl64" => 64, _ => tr.Bits };
            var it = new BoxIter(e[ext..]);
            while (it.Next())
            {
                if (it.Type.SequenceEqual("esds"u8)) tr.Esds = it.Body.ToArray();
                else if (it.Type.SequenceEqual("wave"u8))
                {
                    var enda = BoxIter.Find(it.Body, "enda"u8);
                    if (enda.Length >= 2) tr.Enda = enda.U16(0);
                    var esds = BoxIter.Find(it.Body, "esds"u8);
                    if (!esds.IsEmpty) tr.Esds = esds.ToArray();
                }
                else if (!it.Type.SequenceEqual("btrt"u8) && tr.AudioExtra.Length == 0) tr.AudioExtra = it.Whole.ToArray();
            }
        }
    }

    private static AvcConfig ParseAvcc(ReadOnlySpan<byte> p)
    {
        var raw = p.ToArray();
        if (p.Length < 7) return new AvcConfig(raw, 4, null, null);
        int pos = 6;
        var sps = NalArray(p, ref pos, p[5] & 0x1F);
        var pps = pos < p.Length ? NalArray(p, ref pos, p[pos++]) : [];
        return new AvcConfig(raw, (p[4] & 3) + 1, sps.FirstOrDefault(), pps.FirstOrDefault());
    }

    private static HvcConfig ParseHvcc(ReadOnlySpan<byte> p)
    {
        var nalus = new List<byte[]>();
        if (p.Length < 23) return new HvcConfig(p.ToArray(), 4, nalus);
        int pos = 23;
        for (int i = 0; i < p[22] && pos + 3 <= p.Length; i++)
        {
            int count = p.U16(pos + 1);
            pos += 3;
            nalus.AddRange(NalArray(p, ref pos, count));
        }
        return new HvcConfig(p.ToArray(), (p[21] & 3) + 1, nalus);
    }

    private static List<byte[]> NalArray(ReadOnlySpan<byte> p, ref int pos, int count)
    {
        var list = new List<byte[]>();
        for (; count > 0 && pos + 2 <= p.Length; count--)
        {
            int end = Math.Min(p.Length, pos + 2 + p.U16(pos));
            list.Add(p[(pos + 2)..end].ToArray());
            pos = end;
        }
        return list;
    }

    private static void ComputeMetrics(RefFile r)
    {
        var v = r.Video;
        if (v is not null)
        {
            // A corrupt sample table must not exhaust memory; the caller treats this as an unreadable reference.
            if (v.TableCount > 100_000_000) throw new InvalidDataException("sample table too large");
            r.VideoSamples = v.Samples().ToArray();
            if (r.VideoSamples.Length > 0)
            {
                r.VMin = r.VideoSamples.Min(s => s.Size);
                r.VMax = r.VideoSamples.Max(s => s.Size);
            }
        }
        if (r.Audio.Count > 0)
        {
            r.AudioChunkMax = r.Audio.SelectMany(a => a.ChunkSizes()).DefaultIfEmpty().Max();
            if (r.AudioChunkMax == 0) r.AudioChunkMax = 0x177C8;
            r.AudioPerChunk = r.Audio.Max(a => a.ChunkSpc.LastOrDefault());
        }

        ComputeGaps(r);
        r.Fingerprint = $"&vcls=&vcod={v?.Fourcc}&acod={r.Audio.FirstOrDefault()?.Fourcc}&vdim={v?.Width ?? 0}x{v?.Height ?? 0}"
            + $"&esd=&avcc={v?.Avcc?.Raw.Length > 0}&hvcc={v?.Hvcc?.Raw.Length > 0}";
    }

    private static void ComputeGaps(RefFile r)
    {
        const int MaxHole = 1 << 20; // larger holes are other boxes, not padding between chunks
        var chunks = new List<(long Start, long Size, int Track, bool Video, uint Samples)>();
        foreach (var tr in r.Tracks)
        {
            int i = 0;
            foreach (long size in tr.ChunkSizes())
            {
                if (size > 0) chunks.Add((tr.ChunkOffsets[i], size, r.Audio.IndexOf(tr), tr.IsVideo, tr == r.Video ? tr.ChunkSpc[i] : 0));
                i++;
            }
        }
        chunks.Sort();

        r.GapAfter = new long[r.VideoSamples.Length];
        long seen = 0, prevEnd = -1;
        int first = 0;
        foreach (var c in chunks)
        {
            if (prevEnd >= 0 && c.Start - prevEnd is > 0 and < MaxHole and var hole) r.Gaps.Add(new GapChunk(hole, -1));
            if (c.Video)
            {
                CloseRun();
                seen += c.Samples;
            }
            else r.Gaps.Add(new GapChunk(c.Size, c.Track));
            prevEnd = c.Start + c.Size;
        }
        CloseRun();
        r.GapKinds = r.GapRuns.GroupBy(g => g.Total).OrderByDescending(g => g.Count()).Select(g => g.First()).ToArray();

        // The start and the end of a file are often interleaved irregularly, so they do not take part.
        int from = r.GapAfter.Length / 4, to = r.GapAfter.Length - Math.Max(2, r.GapAfter.Length / 8);
        for (int p = 1; p <= Math.Min((to - from) / 2, 2000) && r.GapPeriod == 0; p++)
        {
            int i = from + p;
            while (i < to && r.GapAfter[i] == r.GapAfter[i - p]) i++;
            if (i >= to) (r.GapPeriod, r.GapPeriodStart) = (p, from);
        }

        void CloseRun()
        {
            if (r.Gaps.Count == first) return;
            var run = new GapRun(first, r.Gaps.Count - first, r.Gaps.Skip(first).Sum(g => g.Size));
            r.GapRuns.Add(run);
            if (seen > 0 && seen <= r.GapAfter.Length) r.GapAfter[seen - 1] = run.Total;
            first = r.Gaps.Count;
        }
    }
}
