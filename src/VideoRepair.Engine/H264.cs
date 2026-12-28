using System.Buffers.Binary;

namespace VideoRepair.Engine;

/// <summary>MSB-first bit reader. Reading past the end sets <see cref="Fail"/> instead of throwing.</summary>
internal ref struct BitReader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;
    private int _pos;

    public bool Fail { get; private set; }

    public int Bit()
    {
        if (_pos >= _data.Length * 8)
        {
            Fail = true;
            return 0;
        }
        int b = (_data[_pos >> 3] >> (7 - (_pos & 7))) & 1;
        _pos++;
        return b;
    }

    public long Bits(int n)
    {
        long v = 0;
        while (n-- > 0) v = (v << 1) | (long)Bit();
        return v;
    }

    public int Position => _pos;

    /// <summary>The next n (at most 25) bits without consuming them; zeros past the end.</summary>
    public int Peek(int n)
    {
        uint v = 0;
        int at = _pos >> 3;
        for (int i = 0; i < 4; i++) v = v << 8 | (at + i < _data.Length ? _data[at + i] : 0u);
        return (int)(v << (_pos & 7) >> (32 - n));
    }

    public void Skip(int n)
    {
        if (n > _data.Length * 8 - _pos) Fail = true;
        else _pos += n;
    }

    public long Ue()
    {
        int zeros = 0;
        while (Bit() == 0)
        {
            if (Fail || ++zeros > 32)
            {
                Fail = true;
                return 0;
            }
        }
        return (1L << zeros) - 1 + Bits(zeros);
    }

    public long Se()
    {
        long k = Ue();
        return (k & 1) != 0 ? (k + 1) / 2 : -(k / 2);
    }
}

internal sealed record H264Sps(int Log2FrameNum, int PocType, int Log2Poc, bool FrameMbsOnly);

internal readonly record struct H264Slice(bool Ok, long FirstMb, long SliceType, long PpsId, int FrameNum, int PocLsb)
{
    /// <summary>The only slice shape the scanner accepts as the start of a picture.</summary>
    public bool StartsPicture => FirstMb == 0 && PpsId == 0 && SliceType <= 9;
}

internal static class H264
{
    /// <summary>Longest slice header prefix the parser can consume, emulation bytes included.</summary>
    public const int SliceHeaderBytes = 96;

    /// <summary>Removes emulation prevention bytes; returns the number of bytes written.</summary>
    public static int Unescape(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int n = 0;
        for (int i = 0; i < src.Length; i++)
        {
            if (i + 2 < src.Length && src[i] == 0 && src[i + 1] == 0 && src[i + 2] == 3)
            {
                dst[n++] = 0;
                dst[n++] = 0;
                i += 2;
            }
            else dst[n++] = src[i];
        }
        return n;
    }

    public static H264Sps? ParseSps(ReadOnlySpan<byte> nal)
    {
        if (nal.Length < 4) return null;
        var rbsp = new byte[nal.Length];
        var br = new BitReader(rbsp.AsSpan(0, Unescape(nal[1..], rbsp)));
        long profile = br.Bits(8);
        br.Bits(16);
        br.Ue(); // sps id
        if (profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            long chroma = br.Ue();
            if (chroma == 3) br.Bit();
            br.Ue();
            br.Ue();
            br.Bit();
            if (br.Bit() != 0)
            {
                for (int i = 0; i < (chroma == 3 ? 12 : 8); i++)
                {
                    if (br.Bit() == 0) continue;
                    long last = 8, next = 8;
                    for (int j = 0; j < (i < 6 ? 16 : 64); j++)
                    {
                        if (next != 0) next = (last + br.Se() + 256) & 255;
                        if (next != 0) last = next;
                    }
                }
            }
        }
        long log2Fn = br.Ue() + 4, pocType = br.Ue(), log2Poc = 0;
        if (pocType == 0) log2Poc = br.Ue() + 4;
        else if (pocType == 1)
        {
            br.Bit();
            br.Se();
            br.Se();
            for (long n = br.Ue(); n > 0 && !br.Fail; n--) br.Se();
        }
        br.Ue();  // max_num_ref_frames
        br.Bit(); // gaps_in_frame_num
        br.Ue();
        br.Ue();  // picture size
        bool frameMbsOnly = br.Bit() != 0;
        // 16 is the H.264 limit for both fields; anything above means a corrupt SPS.
        return br.Fail || log2Fn > 16 || log2Poc > 16 ? null : new H264Sps((int)log2Fn, (int)pocType, (int)log2Poc, frameMbsOnly);
    }

    public static H264Slice ParseSlice(ReadOnlySpan<byte> nal, int nalType, H264Sps? sps)
    {
        if (nal.Length < 2) return default;
        if (nal.Length > SliceHeaderBytes) nal = nal[..SliceHeaderBytes];
        Span<byte> rbsp = stackalloc byte[SliceHeaderBytes];
        var br = new BitReader(rbsp[..Unescape(nal[1..], rbsp)]);
        long firstMb = br.Ue(), sliceType = br.Ue(), pps = br.Ue();
        int frameNum = (int)br.Bits(sps?.Log2FrameNum ?? 4);
        // Without an SPS the Python clone reads field_pic_flag too; kept for identical results.
        if (sps is not { FrameMbsOnly: true } && br.Bit() != 0) br.Bit();
        if (nalType == 5) br.Ue(); // idr_pic_id
        int pocLsb = sps is null || sps.PocType == 0 ? (int)br.Bits(sps?.Log2Poc ?? 4) : 0;
        return br.Fail ? default : new H264Slice(true, firstMb, sliceType, pps, frameNum, pocLsb);
    }

    public static bool ValidNal(byte header, long length)
    {
        if ((header & 0x80) != 0) return false;
        int type = header & 0x1F;
        return type is 1 or 5 ? length is >= 5 and < 1_500_032 : type is (>= 2 and <= 13) or 19 && length < 800;
    }
}

internal static class SpanExt
{
    public static ushort U16(this ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt16BigEndian(s[o..]);
    public static uint U32(this ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt32BigEndian(s[o..]);
    public static ulong U64(this ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt64BigEndian(s[o..]);
}
