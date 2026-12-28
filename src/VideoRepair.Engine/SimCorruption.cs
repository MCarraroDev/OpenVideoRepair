namespace VideoRepair.Engine;

/// <summary>Deterministic damage for -simcorr: blocks of an mdat payload replaced by pseudo-random bytes.</summary>
internal sealed class SimCorruption
{
    private const ulong Gamma = 0x9e3779b97f4a7c15;

    internal readonly record struct Block(long Ofs, long Size, ulong Seed);

    public readonly List<Block> Blocks = [];

    public SimCorruption(long start, long length, ulong seed, int level)
    {
        ulong state = seed, l = (ulong)level, len = (ulong)length;
        ulong count = Math.Min(8 * l + 8, len / (0x4000000 - l * 0x500000) + l + 2), max = Math.Max(1, len / 200 * l + len % 200 * l / 200);
        for (ulong i = 0; i < count; i++)
        {
            ulong c = Next() % 100, r = Next();
            ulong size = c < 65 - 3 * l ? 1 + r % (24 * l + 16)
                : c < 90 - l ? 24 * l + 17 + r % (2048 * l + 512)
                : c < 98 ? 2048 * l + 513 + r % (12288 * l + 4096)
                : 12288 * l + 4097 + r % (65536 * l + 32768);
            if (max * 200 < 400) size = 1;
            size = Math.Min(size, Math.Min(max, len));
            long ofs = start + (len == size ? 0 : (long)(Next() % (len - size)));
            Blocks.Add(new Block(ofs, (long)size, Next()));
        }
        Blocks.Sort((a, b) => a.Ofs.CompareTo(b.Ofs));

        ulong Next() => Mix(state += Gamma);
    }

    private static ulong Mix(ulong z)
    {
        z = (z ^ (z >> 30)) * 0xbf58476d1ce4e5b9;
        z = (z ^ (z >> 27)) * 0x94d049bb133111eb;
        return z ^ (z >> 31);
    }

    /// <summary>Overlays the damage on bytes read from file offset <paramref name="ofs"/>.</summary>
    public void Apply(long ofs, Span<byte> data)
    {
        foreach (var b in Blocks)
        {
            long from = Math.Max(ofs, b.Ofs), to = Math.Min(ofs + data.Length, b.Ofs + b.Size);
            for (long p = from; p < to; p++) data[(int)(p - ofs)] = (byte)Mix(b.Seed + (ulong)(p - b.Ofs + 1) * Gamma);
        }
    }
}
