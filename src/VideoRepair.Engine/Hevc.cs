namespace VideoRepair.Engine;

internal sealed record HevcSps(int Log2Poc, bool SeparatePlanes);

internal readonly record struct HevcPps(int Id, bool OutputFlag, int ExtraBits);

/// <summary>The few HEVC parameter set and slice header fields that lead to the picture order count.</summary>
internal static class Hevc
{
    /// <summary>Longest slice header prefix read up to the POC, emulation bytes included.</summary>
    public const int SliceHeaderBytes = 32;

    public static HevcSps? ParseSps(ReadOnlySpan<byte> nal)
    {
        if (nal.Length < 4) return null;
        var rbsp = new byte[nal.Length];
        var br = new BitReader(rbsp.AsSpan(0, H264.Unescape(nal[2..], rbsp)));
        br.Bits(4); // vps id
        int subLayers = (int)br.Bits(3);
        br.Bit();
        br.Bits(96); // general profile, tier and level
        long present = 0;
        if (subLayers > 0) present = br.Bits(16);
        for (int i = 0; i < subLayers; i++)
        {
            if ((present >> (15 - 2 * i) & 1) != 0) br.Bits(88);
            if ((present >> (14 - 2 * i) & 1) != 0) br.Bits(8);
        }
        br.Ue(); // sps id
        bool separatePlanes = br.Ue() == 3 && br.Bit() != 0;
        br.Ue();
        br.Ue(); // picture size
        if (br.Bit() != 0)
            for (int i = 0; i < 4; i++) br.Ue(); // conformance window
        br.Ue();
        br.Ue(); // bit depths
        long log2Poc = br.Ue() + 4;
        return br.Fail || log2Poc > 16 ? null : new HevcSps((int)log2Poc, separatePlanes);
    }

    public static HevcPps? ParsePps(ReadOnlySpan<byte> nal)
    {
        if (nal.Length < 4) return null;
        var rbsp = new byte[nal.Length];
        var br = new BitReader(rbsp.AsSpan(0, H264.Unescape(nal[2..], rbsp)));
        long id = br.Ue();
        br.Ue();  // sps id
        br.Bit(); // dependent_slice_segments_enabled_flag
        bool outputFlag = br.Bit() != 0;
        int extra = (int)br.Bits(3);
        return br.Fail || id > 63 ? null : new HevcPps((int)id, outputFlag, extra);
    }

    /// <summary>slice_pic_order_cnt_lsb of the first slice of a picture, 0 for IDR pictures, or -1 when unreadable.</summary>
    public static int PocLsb(ReadOnlySpan<byte> nal, HevcSps sps, List<HevcPps> ppsList)
    {
        if (nal.Length < 4) return -1;
        int type = nal[0] >> 1;
        if (type is 19 or 20) return 0;
        if (nal.Length > SliceHeaderBytes) nal = nal[..SliceHeaderBytes];
        Span<byte> rbsp = stackalloc byte[SliceHeaderBytes];
        var br = new BitReader(rbsp[..H264.Unescape(nal[2..], rbsp)]);
        if (br.Bit() == 0) return -1; // not the first slice segment
        if (type is >= 16 and <= 23) br.Bit(); // no_output_of_prior_pics_flag
        long id = br.Ue();
        int k = ppsList.FindIndex(p => p.Id == id);
        if (k < 0) return -1;
        br.Bits(ppsList[k].ExtraBits);
        br.Ue(); // slice_type
        if (ppsList[k].OutputFlag) br.Bit();
        if (sps.SeparatePlanes) br.Bits(2);
        int lsb = (int)br.Bits(sps.Log2Poc);
        return br.Fail ? -1 : lsb;
    }
}
