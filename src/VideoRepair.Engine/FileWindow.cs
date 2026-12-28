using System.Buffers;
using Microsoft.Win32.SafeHandles;

namespace VideoRepair.Engine;

/// <summary>Reusable sliding window over a file read with RandomAccess. Spans are valid until the next Get/Find.</summary>
internal sealed class FileWindow(SafeFileHandle handle, long size, int capacity, Action<long>? onLoad = null) : IDisposable
{
    private readonly byte[] _buf = ArrayPool<byte>.Shared.Rent(capacity);
    private long _start;
    private int _len;
    private SimCorruption? _overlay;

    public long Size => size;

    /// <summary>Simulated damage applied to everything read from now on; the file itself is not touched.</summary>
    public SimCorruption? Overlay
    {
        set
        {
            _overlay = value;
            _len = 0; // drop bytes that were read without it
        }
    }

    public bool Has(long ofs, int n) => ofs >= _start && ofs + n <= _start + _len;

    /// <summary>Bytes from <paramref name="ofs"/> to the end of the window; at least <paramref name="min"/> unless EOF.</summary>
    public ReadOnlySpan<byte> Get(long ofs, int min)
    {
        if (ofs < 0 || ofs >= size) return default;
        if (!Has(ofs, (int)Math.Min(min, size - ofs))) Load(ofs);
        return ofs < _start + _len ? _buf.AsSpan((int)(ofs - _start), (int)(_start + _len - ofs)) : default;
    }

    /// <summary>First match lying entirely inside [from, to), or -1.</summary>
    public long Find(ReadOnlySpan<byte> pattern, long from, long to)
    {
        to = Math.Min(to, size);
        while (from + pattern.Length <= to)
        {
            var s = Get(from, pattern.Length);
            if (s.Length < pattern.Length) return -1;
            if (s.Length > to - from) s = s[..(int)(to - from)];
            int i = s.IndexOf(pattern);
            if (i >= 0) return from + i;
            from += s.Length - pattern.Length + 1;
        }
        return -1;
    }

    private void Load(long ofs)
    {
        onLoad?.Invoke(ofs);
        _start = ofs;
        _len = 0;
        int want = (int)Math.Min(capacity, size - ofs);
        while (_len < want)
        {
            int n = RandomAccess.Read(handle, _buf.AsSpan(_len, want - _len), ofs + _len);
            if (n == 0) break;
            _len += n;
        }
        _overlay?.Apply(ofs, _buf.AsSpan(0, _len));
    }

    public void Dispose() => ArrayPool<byte>.Shared.Return(_buf);
}
