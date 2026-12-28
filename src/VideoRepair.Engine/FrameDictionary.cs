using System.Buffers.Binary;
using System.Security.Cryptography;

namespace VideoRepair.Engine;

/// <summary>
/// Content index of the reference audio frames. Raw AAC has no frame headers, so frames can only be cut out
/// of a gap where their exact bytes are already known from the reference.
/// </summary>
internal sealed class FrameDictionary
{
    public const int MaxFrame = 1 << 16;
    private const int MaxSamePrefix = 256;

    private readonly record struct Frame(ulong Prefix, int Size, ulong Hash1, ulong Hash2);

    private readonly record struct Entry(Frame Frame, int Track, int Index);

    private readonly List<(int Track, List<Frame> Frames)> _tracks = [];
    private readonly Dictionary<(ulong Prefix, int Short), List<Entry>> _byPrefix = [];
    private readonly int[] _next;
    private int _current;
    private int _shortSizes; // bit n: some frame has n bytes, fewer than a full prefix

    public int Count { get; private set; }

    public FrameDictionary(string path, RefFile r, CancellationToken ct)
    {
        using var handle = File.OpenHandle(path);
        using var win = new FileWindow(handle, RandomAccess.GetLength(handle), 1 << 20, _ => ct.ThrowIfCancellationRequested());
        for (int t = 0; t < r.Audio.Count; t++)
        {
            var a = r.Audio[t];
            // Output tracks share the format of the first one, so frames of another format cannot be stored.
            if (a.Fourcc != r.Audio[0].Fourcc || a.Rate != r.Audio[0].Rate || a.Channels != r.Audio[0].Channels) continue;
            var frames = new List<Frame>();
            foreach (var s in a.Samples())
            {
                if (s.Size is < 2 or > MaxFrame) continue;
                var data = win.Get(s.Ofs, (int)s.Size);
                if (data.Length < s.Size) continue;
                data = data[..(int)s.Size];
                if (!data.ContainsAnyExcept((byte)0)) continue; // would match every zero-filled area
                var f = Describe(data);
                var key = (f.Prefix, f.Size < 8 ? f.Size : 0);
            if (!_byPrefix.TryGetValue(key, out var list)) _byPrefix[key] = list = [];
                if (list.Count < MaxSamePrefix && !list.Exists(e => e.Frame == f)) list.Add(new Entry(f, _tracks.Count, frames.Count));
                if (f.Size < 8) _shortSizes |= 1 << f.Size;
                frames.Add(f);
            }
            _tracks.Add((t, frames));
            Count += frames.Count;
        }
        _next = new int[_tracks.Count];
    }

    /// <summary>Size of the reference frame at the start of data, or 0. The frame that follows the last match is preferred.</summary>
    public int Match(ReadOnlySpan<byte> data, out int track)
    {
        track = -1;
        if (data.Length < 2) return 0;
        for (int k = 0; k < _next.Length; k++)
        {
            int t = (_current + k) % _next.Length;
            if (_next[t] < _tracks[t].Frames.Count && Same(data, _tracks[t].Frames[_next[t]])) return Accept(t, _next[t], out track);
        }
        Entry best = default;
        // A frame shorter than the prefix has its own key per length.
        for (int n = Math.Min(8, data.Length); n >= 2; n--)
        {
            if (n < 8 && (_shortSizes & 1 << n) == 0) continue;
            if (!_byPrefix.TryGetValue((Prefix(data[..n]), n < 8 ? n : 0), out var list)) continue;
            foreach (var e in list)
                if (e.Frame.Size > best.Frame.Size && Same(data, e.Frame)) best = e;
            if (best.Frame.Size > 0) return Accept(best.Track, best.Index, out track);
        }
        return 0;
    }

    private int Accept(int t, int index, out int track)
    {
        _current = t;
        _next[t] = index + 1;
        track = _tracks[t].Track;
        return _tracks[t].Frames[index].Size;
    }

    private static bool Same(ReadOnlySpan<byte> data, Frame f) =>
        data.Length >= f.Size && Prefix(data[..Math.Min(8, f.Size)]) == f.Prefix && Describe(data[..f.Size]) == f;

    private static ulong Prefix(ReadOnlySpan<byte> data)
    {
        Span<byte> b = stackalloc byte[8];
        b.Clear();
        data[..Math.Min(8, data.Length)].CopyTo(b);
        return BinaryPrimitives.ReadUInt64LittleEndian(b);
    }

    private static Frame Describe(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return new Frame(Prefix(data), data.Length, BinaryPrimitives.ReadUInt64LittleEndian(hash), BinaryPrimitives.ReadUInt64LittleEndian(hash[8..]));
    }
}
