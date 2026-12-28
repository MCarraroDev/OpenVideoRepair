using System.Buffers.Binary;
using System.Text;

namespace VideoRepair.Tests;

internal record struct Sample(long Offset, int Size, int Ctts);

internal sealed record Track(string Handler, List<Sample> Samples);

/// <summary>Minimal ISO BMFF reader, independent of the engine so it can check the engine's output.</summary>
internal static class Mp4
{
    private static uint U32(byte[] d, long o) => BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan((int)o));

    public static IEnumerable<(string Type, int Start, int Body, int End)> Boxes(byte[] d, int start, int end)
    {
        for (long pos = start; pos + 8 <= end;)
        {
            long size = U32(d, pos);
            int hdr = 8;
            if (size == 1 && pos + 16 <= end) { size = BinaryPrimitives.ReadInt64BigEndian(d.AsSpan((int)pos + 8)); hdr = 16; }
            else if (size == 0) size = end - pos;
            if (size < hdr || size > end - pos) yield break;
            yield return (Encoding.Latin1.GetString(d, (int)pos + 4, 4), (int)pos, (int)pos + hdr, (int)(pos + size));
            pos += size;
        }
    }

    public static void StripMoov(string src, string dst)
    {
        var d = File.ReadAllBytes(src);
        using var f = File.Create(dst);
        foreach (var b in Boxes(d, 0, d.Length))
            if (b.Type is "ftyp" or "mdat" or "wide")
                f.Write(d, b.Start, b.End - b.Start);
    }

    public static List<Track> Tracks(byte[] d)
    {
        var moov = Boxes(d, 0, d.Length).FirstOrDefault(b => b.Type == "moov");
        if (moov.Type is null) throw new InvalidDataException("no moov");
        return Boxes(d, moov.Body, moov.End).Where(b => b.Type == "trak").Select(t => ReadTrack(d, t.Body, t.End)).ToList();
    }

    private static Track ReadTrack(byte[] d, int start, int end)
    {
        var tables = new Dictionary<string, int>(); // box type -> body offset
        string handler = "";
        void Walk(int s, int e)
        {
            foreach (var b in Boxes(d, s, e))
            {
                if (b.Type is "mdia" or "minf" or "stbl") Walk(b.Body, b.End);
                else if (b.Type == "hdlr" && handler == "") handler = Encoding.Latin1.GetString(d, b.Body + 8, 4);
                else tables[b.Type] = b.Body;
            }
        }
        Walk(start, end);

        int stsz = tables["stsz"];
        int fixedSize = (int)U32(d, stsz + 4), count = (int)U32(d, stsz + 8);
        bool wide = tables.ContainsKey("co64");
        int co = tables[wide ? "co64" : "stco"];
        int chunks = (int)U32(d, co + 4);
        int stsc = tables["stsc"], runs = (int)U32(d, stsc + 4);

        var samples = new List<Sample>(count);
        for (int chunk = 0, run = 0; chunk < chunks && samples.Count < count; chunk++)
        {
            while (run + 1 < runs && U32(d, stsc + 8 + (run + 1) * 12) <= chunk + 1) run++;
            long ofs = wide ? BinaryPrimitives.ReadInt64BigEndian(d.AsSpan(co + 8 + chunk * 8)) : U32(d, co + 8 + chunk * 4);
            for (int i = (int)U32(d, stsc + 12 + run * 12); i > 0 && samples.Count < count; i--)
            {
                int size = fixedSize != 0 ? fixedSize : (int)U32(d, stsz + 12 + samples.Count * 4);
                samples.Add(new Sample(ofs, size, 0));
                ofs += size;
            }
        }

        if (tables.TryGetValue("ctts", out int ctts))
            for (int e = 0, n = 0; e < (int)U32(d, ctts + 4); e++)
                for (uint i = U32(d, ctts + 8 + e * 8); i > 0 && n < samples.Count; i--, n++)
                    samples[n] = samples[n] with { Ctts = (int)U32(d, ctts + 12 + e * 8) };

        return new Track(handler, samples);
    }
}
