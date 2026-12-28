namespace VideoRepair.Engine;

/// <summary>
/// Walks the macroblocks of MPEG-1/2 slices without reconstructing them. Pictures carry no length, so this is the
/// only way to tell where the last slice ends and audio begins.
/// </summary>
internal sealed class Mpeg2Syntax
{
    private const int Quant = 1, Forward = 2, Backward = 4, Pattern = 8, Intra = 16;
    private const int Coefficient = 0, EndOfBlock = 1, Escape = 2;

    /// <summary>Lookup table for "code=value" items; "+n" adds n bits of any value to the code.</summary>
    private sealed class Vlc
    {
        private readonly (byte Length, byte Value)[] _table;
        private readonly int _bits;

        public Vlc(string spec)
        {
            var items = spec.Split(' ');
            _bits = items.Max(i => i.Split('=', '+')[0].Length);
            _table = new (byte, byte)[1 << _bits];
            foreach (var item in items)
            {
                string code = item.Split('=', '+')[0];
                int plus = item.IndexOf('+'), equals = item.IndexOf('='), free = _bits - code.Length;
                int extra = plus < 0 ? 0 : int.Parse(item.AsSpan(plus + 1)), value = equals < 0 ? 0 : int.Parse(item[(equals + 1)..].Split('+')[0]);
                Array.Fill(_table, ((byte)(code.Length + extra), (byte)value), Convert.ToInt32(code, 2) << free, 1 << free);
            }
        }

        public int Read(ref BitReader br)
        {
            var (length, value) = _table[br.Peek(_bits)];
            br.Skip(length == 0 ? int.MaxValue : length); // an unassigned code ends the walk
            return value;
        }
    }

    // Tables B.1 to B.4, B.9, B.10 and B.12 to B.15 of ISO/IEC 13818-2.
    private static readonly Vlc AddressIncrement = new("1=1 011=2 010=3 0011=4 0010=5 00011=6 00010=7 0000111=8 0000110=9 00001011=10 00001010=11 "
        + "00001001=12 00001000=13 00000111=14 00000110=15 0000010111=16 0000010110=17 0000010101=18 0000010100=19 0000010011=20 0000010010=21 "
        + "00000100011=22 00000100010=23 00000100001=24 00000100000=25 00000011111=26 00000011110=27 00000011101=28 00000011100=29 00000011011=30 "
        + "00000011010=31 00000011001=32 00000011000=33 00000001000=34 00000001111=35");
    private static readonly Vlc[] MacroblockType =
    [
        new("1=16 01=17"),
        new("1=10 01=8 001=2 00011=16 00010=11 00001=9 000001=17"),
        new("10=6 11=14 010=4 011=12 0010=2 0011=10 00011=16 00010=15 000011=11 000010=13 000001=17"),
    ];
    private static readonly Vlc CodedBlockPattern = new("111=60 1101=4 1100=8 1011=16 1010=32 10011=12 10010=48 10001=20 10000=40 01111=28 01110=44 "
        + "01101=52 01100=56 01011=1 01010=61 01001=2 01000=62 001111=24 001110=36 001101=3 001100=63 0010111=5 0010110=9 0010101=17 0010100=33 "
        + "0010011=6 0010010=10 0010001=18 0010000=34 00011111=7 00011110=11 00011101=19 00011100=35 00011011=13 00011010=49 00011001=21 00011000=41 "
        + "00010111=14 00010110=50 00010101=22 00010100=42 00010011=15 00010010=51 00010001=23 00010000=43 00001111=25 00001110=37 00001101=26 "
        + "00001100=38 00001011=29 00001010=45 00001001=53 00001000=57 00000111=30 00000110=46 00000101=54 00000100=58 000000111=31 000000110=47 "
        + "000000101=55 000000100=59 000000011=27 000000010=39 000000001=0");
    private static readonly Vlc MotionCode = new("1=0 01=1+1 001=1+1 0001=1+1 000011=1+1 000010=1+2 0000011=1+1 00000101=1+2 000001001=1+1 000001000=1+2 00000011=1+3");
    private static readonly Vlc DcLuma = new("100=0 00=1 01=2 101=3 110=4 1110=5 11110=6 111110=7 1111110=8 11111110=9 111111110=10 111111111=11");
    private static readonly Vlc DcChroma = new("00=0 01=1 10=2 110=3 1110=4 11110=5 111110=6 1111110=7 11111110=8 111111110=9 1111111110=10 1111111111=11");
    private const string LongCodes = " 000001=2 00000001+5 000000001+5 0000000001+5 00000000001+5 000000000001+5";
    private static readonly Vlc Coefficients0 = new("10=1 11+1 011+1 010+2 00101+1 0011+2 00100+4 0001+3 00001+3 0000001+4" + LongCodes);
    private static readonly Vlc Coefficients1 = new("0110=1 10+1 010+1 110+1 0111+1 1110+2 11110+3 1111100+1 1111101+2 111111+3 00101+1 0011+2 00100+4 "
        + "0001+3 00001+3 000000100+1 000000101+1 000000111+1 0000001100+1 0000001101+1" + LongCodes);

    private int _width, _height, _chroma = 1, _type, _structure = 3;
    private readonly int[] _fcode = new int[4]; // forward x, y, backward x, y
    private bool _progressive, _framePredFrameDct, _concealment, _intraVlc;

    /// <summary>MPEG-1 has no extensions that could confirm a picture header.</summary>
    public bool Mpeg1 { get; private set; }

    private int Columns => (_width + 15) / 16;

    /// <summary>Slice rows of the current picture, which is also the start code of its last slices.</summary>
    public int Rows => (_progressive || Mpeg1 ? (_height + 15) / 16 : (_height + 31) / 32 * 2) / (_structure == 3 ? 1 : 2);

    /// <summary>Takes over a sequence header, a picture header or one of their extensions, start code included.</summary>
    public void Header(ReadOnlySpan<byte> s)
    {
        if (s.Length < 10) return;
        var br = new BitReader(s[4..]);
        if (s[3] == 0xB3)
        {
            (_width, _height, _chroma, _progressive, Mpeg1) = ((int)br.Bits(12), (int)br.Bits(12), 1, true, true);
        }
        else if (s[3] == 0)
        {
            br.Skip(10);
            _type = (int)br.Bits(3);
            br.Skip(16);
            for (int i = 0; i < 4; i += 2)
            {
                br.Skip(1);
                _fcode[i] = _fcode[i + 1] = (int)br.Bits(3);
            }
            (_structure, _framePredFrameDct, _concealment, _intraVlc) = (3, true, false, false);
        }
        else if (s[3] == 0xB5)
        {
            long id = br.Bits(4);
            if (id == 1)
            {
                br.Skip(8);
                Mpeg1 = false;
                _progressive = br.Bit() != 0;
                _chroma = (int)br.Bits(2);
                _width |= (int)br.Bits(2) << 12;
                _height |= (int)br.Bits(2) << 12;
            }
            else if (id == 8)
            {
                for (int i = 0; i < 4; i++) _fcode[i] = (int)br.Bits(4);
                br.Skip(2);
                _structure = (int)br.Bits(2);
                br.Skip(1);
                _framePredFrameDct = br.Bit() != 0;
                _concealment = br.Bit() != 0;
                br.Skip(1);
                _intraVlc = br.Bit() != 0;
            }
        }
    }

    /// <summary>Length of the slice at the start of data when it completes the picture; 0 when it does not or is damaged.</summary>
    public int LastSliceLength(ReadOnlySpan<byte> data)
    {
        // shortcut: pictures above 2800 lines extend the slice row, add it if such MPEG-2 material exists
        if (data.Length < 6 || _type is < 1 or > 3 || _structure == 0 || _chroma == 0 || _height > 2800) return 0;
        var br = new BitReader(data[4..]);
        br.Skip(5);
        while (br.Bit() != 0 && !br.Fail) br.Skip(8);

        int address = -1;
        while (!br.Fail)
        {
            int step;
            while ((step = AddressIncrement.Read(ref br)) >= 34 && !br.Fail)
                if (step == 34) address += 33;
            address += step;
            if (address >= Columns) return 0;
            Macroblock(ref br);
            if (br.Fail) return 0;
            if (address == Columns - 1)
            {
                int pad = -br.Position & 7;
                return br.Bits(pad) == 0 && !br.Fail ? 4 + br.Position / 8 : 0;
            }
            if (br.Peek(23) == 0) return 0;
        }
        return 0;
    }

    private void Macroblock(ref BitReader br)
    {
        int type = MacroblockType[_type - 1].Read(ref br);
        bool frame = _structure == 3, intra = (type & Intra) != 0;
        int motion = frame ? 2 : 1; // frame prediction in frame pictures, field prediction in field pictures
        if ((type & (Forward | Backward)) != 0 && !(frame && _framePredFrameDct)) motion = (int)br.Bits(2);
        if (frame && !_framePredFrameDct && (type & (Intra | Pattern)) != 0) br.Skip(1);
        if ((type & Quant) != 0) br.Skip(5);
        if ((type & Forward) != 0 || (intra && _concealment)) MotionVectors(ref br, 0, motion);
        if ((type & Backward) != 0) MotionVectors(ref br, 2, motion);
        if (intra && _concealment) br.Skip(1);

        int blocks = _chroma switch { 1 => 6, 2 => 8, _ => 12 }, coded = (1 << blocks) - 1;
        if (!intra)
        {
            coded = (type & Pattern) != 0 ? CodedBlockPattern.Read(ref br) : 0;
            if (coded != 0 || (type & Pattern) != 0) coded = coded << (blocks - 6) | (int)br.Bits(blocks - 6);
        }
        for (int i = 0; i < blocks && !br.Fail; i++)
            if ((coded >> (blocks - 1 - i) & 1) != 0) Block(ref br, intra, i < 4);
    }

    private void MotionVectors(ref BitReader br, int direction, int motion)
    {
        bool frame = _structure == 3, dual = motion == 3;
        // Two vectors: field prediction in frame pictures, 16x8 prediction in field pictures.
        int count = motion == (frame ? 1 : 2) ? 2 : 1;
        bool select = !dual && (!frame || motion == 1);
        if (motion == 0) br.Skip(int.MaxValue);
        for (int v = 0; v < count; v++)
        {
            if (select) br.Skip(1);
            for (int axis = 0; axis < 2; axis++)
            {
                if (MotionCode.Read(ref br) != 0) br.Skip(Math.Max(0, _fcode[direction + axis] - 1));
                if (dual && br.Bit() != 0) br.Skip(1);
            }
        }
    }

    private void Block(ref BitReader br, bool intra, bool luma)
    {
        int count = 0;
        var table = intra && _intraVlc ? Coefficients1 : Coefficients0;
        if (intra)
        {
            br.Skip((luma ? DcLuma : DcChroma).Read(ref br));
            count = 1;
        }
        else if (br.Peek(1) == 1)
        {
            br.Skip(2); // "1s" means run 0, level 1 only for the first coefficient
            count = 1;
        }
        for (; !br.Fail; count++)
        {
            int code = table.Read(ref br);
            if (code == EndOfBlock) return;
            if (count >= 64) br.Skip(int.MaxValue);
            if (code != Escape) continue;
            br.Skip(6);
            if (!Mpeg1) br.Skip(12);
            else if ((br.Bits(8) & 0x7F) == 0) br.Skip(8);
        }
    }
}
