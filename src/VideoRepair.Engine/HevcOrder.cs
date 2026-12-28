namespace VideoRepair.Engine;

/// <summary>Composition offsets of HEVC pictures, computed from their order counts once all of them are known.</summary>
internal sealed partial class Engine
{
    private const int MaxReorder = 16; // largest decoded picture buffer

    private readonly record struct HevcPicture(int Sample, int Type, int TemporalId, int? Lsb, bool Restart, bool InReference)
    {
        public bool IsIrap => Type is >= 16 and <= 21;
        public bool IsLeading => Type is >= 6 and <= 9;
        /// <summary>The count starts at the coded low bits. CRA pictures inside a stream keep counting instead.</summary>
        public bool Resets => Restart || Type is >= 16 and <= 20;
    }

    /// <summary>Pictures that nothing outside of them can interleave with: an IRAP picture and what follows it.</summary>
    private sealed record HevcSequence(bool Continues, bool LostStart)
    {
        public readonly List<(HevcPicture Picture, long? Poc)> Pictures = [];
        public readonly HashSet<long> Pocs = [];
    }

    private readonly List<HevcPicture> _hevcPictures = [];
    private bool _hevcRestart = true; // the next picture has no connection with the ones before it

    /// <summary>
    /// Derives the picture order counts and splits the pictures into sequences. A count that contradicts the picture
    /// type or both neighbours comes from a damaged header; it stays unknown and does not influence later pictures.
    /// </summary>
    private List<HevcSequence> HevcSequences(List<HevcPicture> pictures)
    {
        const int MaxJump = 2 * MaxReorder; // some encoders count fields
        var sequences = new List<HevcSequence>();
        long max = 1L << _hevcSps!.Log2Poc, previous = 0;
        long? irap = null;
        bool leading = false;
        for (int i = 0; i < pictures.Count; i++)
        {
            var p = pictures[i];
            long? poc = p.Resets ? p.Lsb : Near(i);
            if (!p.Resets && poc is { } far && Math.Abs(far - previous) > MaxJump && Near(i + 1) is { } next && Math.Abs(next - previous) <= MaxJump) poc = null;
            if (p.IsIrap || p.Restart || sequences.Count == 0)
            {
                sequences.Add(new HevcSequence(Continues: !p.Resets && sequences.Count > 0, LostStart: false));
                irap = p.IsIrap ? poc : null;
                leading = true;
            }
            else
            {
                leading &= p.IsLeading; // leading pictures behind trailing ones belong to a lost IRAP picture
                if (poc is { } x && irap is { } start && (leading ? x >= start || x < start - MaxReorder : !p.IsLeading && x <= start)) poc = null;
                if (poc is { } used && sequences[^1].Pocs.Contains(used))
                {
                    // One repeated count is damage; from two on, the picture that restarted the count is lost.
                    if (Near(i + 1) is { } y && sequences[^1].Pocs.Contains(y))
                    {
                        sequences.Add(new HevcSequence(Continues: false, LostStart: true));
                        previous = 0;
                        (irap, poc) = (null, Near(i));
                    }
                    else poc = null;
                }
            }
            sequences[^1].Pictures.Add((p, poc));
            if (poc is not { } known) continue;
            sequences[^1].Pocs.Add(known);
            // RASL, RADL and sub-layer non-reference pictures do not serve as reference for the count.
            if (p.TemporalId == 0 && p.Type is not (0 or 2 or 4 or (>= 6 and <= 14))) previous = known;
        }
        return sequences;

        // The count with the coded low bits that is closest to the previous reference; null for a picture that restarts it.
        long? Near(int i)
        {
            if (i >= pictures.Count || pictures[i].Resets || pictures[i].Lsb is not { } lsb) return null;
            long up = (lsb - previous) & (max - 1);
            return previous + (up > max / 2 ? up - max : up);
        }
    }

    /// <summary>
    /// Sets the composition offsets. Lost pictures leave a hole in the presentation, so that the others keep their
    /// original times and stay in step with the audio.
    /// </summary>
    private void ApplyHevcOrder()
    {
        if (_noctts || _hevcSps is null) return;
        var refs = _ref.VideoSamples;
        int origin = refs.Length > 0 ? refs[0].Ctts : 0;
        // Offsets that are not whole frames belong to a variable frame rate, which the picture order cannot supply.
        bool constant = _ref.Video is not { } v || (v.Stts.Count <= 2 && v.Ctts.TrueForAll(c => ((int)c.Value - origin) % (int)_videoDelta == 0));
        var sequences = HevcSequences(_hevcPictures);

        long step = 0; // greatest common divisor of all distances: 2 where fields are counted
        foreach (var pocs in sequences.Select(s => s.Pocs))
            foreach (long poc in pocs)
                for (long n = Math.Abs(poc - pocs.First()); n != 0;) (step, n) = (n, step % n);
        step = Math.Max(1, step);

        long offset = 0, end = 0; // position of count 0 and first position behind the previous sequence
        long last = -1; // position of the previous picture
        int index = 0;
        var used = new HashSet<long>();
        foreach (var sequence in sequences)
        {
            long first = sequence.Pocs.Count > 0 ? (long)Math.Floor((double)sequence.Pocs.Min() / step) : 0;
            // A continued count that ends before the previous sequence does wrapped around during a long loss.
            if (!sequence.Continues || (sequence.Pocs.Count > 0 && Position(sequence.Pocs.Max()) < end)) offset = end - (sequence.LostStart && first <= MaxReorder ? 0 : first);
            // Pictures with a known count choose first; the others share the holes. The end may be a little too late.
            var positions = sequence.Pictures.ConvertAll(p => p.Poc is { } poc && Position(poc) >= Math.Max(0, end - MaxReorder / 2) && used.Add(Position(poc))
                ? Position(poc) : (long?)null);
            long top = positions.Max() ?? end - 1;
            for (int i = 0; i < positions.Count; i++, index++)
            {
                var picture = sequence.Pictures[i].Picture;
                last = positions[i] ??= FreePosition(Math.Min(last + 1, top), end, ref top, used);
                int ctts = constant || !picture.InReference ? (int)(last - index) * (int)_videoDelta + origin : _samples[picture.Sample].Ctts;
                _samples[picture.Sample] = _samples[picture.Sample] with { Ctts = ctts, Sync = picture.IsIrap };
            }
            // A single picture far behind all others would delay everything that follows.
            var known = positions.OfType<long>().Order().ToList();
            while (known.Count > 1 && known[^1] - known[^2] > MaxReorder / 2) known.RemoveAt(known.Count - 1);
            end = Math.Max(end, known[^1] + 1);
        }

        long Position(long poc) => offset + (long)Math.Floor((double)poc / step);
    }

    /// <summary>
    /// Takes the hole in [min, top] nearest to the given position, which most likely belongs to the picture itself, or
    /// the first position behind top when there is none within reorder distance.
    /// </summary>
    private static long FreePosition(long near, long min, ref long top, HashSet<long> used)
    {
        for (int distance = 0; distance <= MaxReorder; distance++)
        {
            if (near - distance >= min && used.Add(near - distance)) return near - distance;
            if (near + distance <= top && used.Add(near + distance)) return near + distance;
        }
        while (!used.Add(++top)) { }
        return top;
    }
}
