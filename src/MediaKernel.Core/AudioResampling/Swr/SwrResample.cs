namespace MediaKernel.Core.AudioResampling.Swr;

/// <summary>Filter shapes <c>build_filter</c> can produce — <c>enum SwrFilterType</c>.</summary>
public enum SwrFilterType
{
    Cubic,
    BlackmanNuttall,
    Kaiser
}

/// <summary>
/// <c>ResampleContext</c> from <c>libswresample/resample.h</c>, fields in declared order.
/// </summary>
/// <remarks>
/// The data layout is ported before any algorithm, because in this file the layout *is* the
/// algorithm: <c>index</c>, <c>frac</c>, <c>src_incr</c> and the three <c>dst_incr</c> fields are
/// one integer position tracker spread over six names, and getting their relationship right is
/// most of getting the resampler right. <c>av_class</c>, <c>felem_size</c> and the <c>dsp</c>
/// function pointers are omitted: the first is FFmpeg's option plumbing, the second is implied by
/// the generic parameter, and the third is dispatch that C# does with generics over static
/// abstract members — the divergence the translation patterns record for
/// <c>#define</c>/<c>#include</c> templates.
/// </remarks>
public sealed class SwrResampleContext
{
    public float[] FilterBank = [];
    public int FilterLength;
    public int FilterAlloc;
    public int IdealDstIncr;
    public int DstIncr;
    public int DstIncrDiv;
    public int DstIncrMod;

    /// <summary>
    /// Position within the input, in phases.
    /// </summary>
    /// <remarks>
    /// <b>Starts negative</b>, at <c>-phase_count * ((filter_length-1)/2)</c>, which is the
    /// filter's own group delay expressed in phases. It is the kind of odd-looking initial value
    /// that is load-bearing: set it to zero and every output is half a filter early, which shows
    /// up as a constant offset against FFmpeg rather than as anything that looks like a bug.
    /// </remarks>
    public int Index;

    public int Frac;
    public int SrcIncr;
    public int CompensationDistance;
    public int PhaseCount;
    public int Linear;
    public SwrFilterType FilterType;
    public double KaiserBeta;
    public double Factor;
    public int FilterShift;
    public int PhaseCountCompensation;
}

/// <summary>
/// A translation of <c>libswresample/resample.c</c>.
/// </summary>
/// <remarks>
/// <para>
/// This exists because <c>AudioResampling/SincResampler.cs</c> is not a translation and is wrong
/// in a way no tone test can see. Measured: oversampling a half-scale tone from 44.1 kHz to
/// 192 kHz, its output's peak never exceeds its input's at any frequency — 0.000 dB excess at
/// 1 kHz through −0.006 dB at 20 kHz, where the worst case at 20 kHz is 16.7 dB and ffmpeg finds
/// 1.1 dB at 15 kHz. An interpolator that cannot overshoot is not reconstructing the signal, and
/// that is why Stage 5's true peak measurement had to be refused.
/// </para>
/// <para>
/// The parameters were never the problem: <c>resample_init</c> defaults to 32 taps, Kaiser with
/// beta 9.0, and with <c>exact_rational</c> reduces the phase count for 192000/44100 to 640 —
/// which is exactly what <c>ResampleQuality.High</c> already produced. The difference is inside
/// <c>build_filter</c>, and the decisive one is the normalisation: see <see cref="BuildFilter"/>.
/// </para>
/// </remarks>
public static class SwrResample
{
    /// <summary>
    /// <c>build_filter</c> — fills the polyphase filter bank.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Four things here differ from the implementation this replaces, and they are worth naming
    /// because each one looks like a detail:
    /// </para>
    /// <para>
    /// <b>1. The normalisation is taken from phase 0 and applied to every phase.</b> The C
    /// accumulates <c>norm</c> only while <c>ph == 0</c> and then divides all phases by that one
    /// value. The old code divided each phase by its own sum, "preserving DC gain" — which
    /// forces unity gain on every phase and so removes the gain variation *between* phases. That
    /// variation is the mechanism of inter-sample overshoot, which is why the old filter could
    /// never produce a value larger than the samples around it. It is the whole bug, and it came
    /// from reasoning about what normalisation is for instead of reading what the C does.
    /// </para>
    /// <para>
    /// <b>2. <c>center</c> is <c>(tapCount-1)/2</c></b>, not <c>tapCount/2</c> — 15 rather than
    /// 16 for the usual 32 taps, a half-tap shift of the entire kernel.
    /// </para>
    /// <para>
    /// <b>3. The window is evaluated at the phase-shifted distance.</b> <c>x</c> already contains
    /// <c>- ph/phaseCount</c>, and the Kaiser argument is <c>2x/(factor·tapCount·pi)</c>. The old
    /// code used the integer tap offset over <c>taps-1</c>, so the window sat asymmetrically on
    /// the sinc for every phase but zero.
    /// </para>
    /// <para>
    /// <b>4. Only half the phases are computed.</b> <c>phNb</c> is <c>phaseCount/2 + 1</c> for an
    /// even phase count, and phase <c>phaseCount - ph</c> is written as the *reverse* of phase
    /// <c>ph</c>. Along with the <c>sinLut</c> sign-alternation below, this is the C being fast
    /// rather than the C being clever: both are copied because the arithmetic order is what the
    /// last bits depend on.
    /// </para>
    /// <para>
    /// The <c>sinLut</c> trick: with <c>factor == 1.0</c> the sinc numerator is
    /// <c>sin(pi((i-center) - ph/P))</c>, which equals <c>±sin(pi·ph/P)</c> because the integer
    /// part only flips the sign. So the sine is evaluated once per phase and the sign alternates
    /// per tap, and <c>y = s/x</c> replaces a <c>sin()</c> call in the inner loop.
    /// </para>
    /// </remarks>
    public static void BuildFilter(Span<float> filter, double factor, int tapCount, int alloc,
                                   int phaseCount, int scale, SwrFilterType filterType,
                                   double kaiserBeta)
    {
        int phNb = phaseCount % 2 != 0 ? phaseCount : phaseCount / 2 + 1;
        int center = (tapCount - 1) / 2;
        double norm = 0;

        if (tapCount != 1 && tapCount % 2 != 0)
        {
            throw new ArgumentException(
                $"build_filter requires a tap count of 1 or an even number; got {tapCount}. " +
                "The C asserts this (resample.c:55) because the half-and-mirror construction " +
                "below depends on it.", nameof(tapCount));
        }

        var tab = new double[tapCount + 1];
        var sinLut = new double[phNb];

        // If upsampling, there is nothing to filter out — only to interpolate.
        if (factor > 1.0)
            factor = 1.0;

        if (factor == 1.0)
        {
            for (int ph = 0; ph < phNb; ph++)
                sinLut[ph] = Math.Sin(Math.PI * ph / phaseCount) * ((center & 1) != 0 ? 1 : -1);
        }

        for (int ph = 0; ph < phNb; ph++)
        {
            double s = sinLut[ph];

            for (int i = 0; i < tapCount; i++)
            {
                double x = Math.PI * ((double)(i - center) - (double)ph / phaseCount) * factor;
                double y;

                if (x == 0) y = 1.0;
                else if (factor == 1.0) y = s / x;
                else y = Math.Sin(x) / x;

                switch (filterType)
                {
                    case SwrFilterType.Cubic:
                    {
                        const double d = -0.5;   // first order derivative = -0.5
                        x = Math.Abs(((double)(i - center) - (double)ph / phaseCount) * factor);
                        if (x < 1.0) y = 1 - 3 * x * x + 2 * x * x * x + d * (-x * x + x * x * x);
                        else y = d * (-4 + 8 * x - 5 * x * x + x * x * x);
                        break;
                    }

                    case SwrFilterType.BlackmanNuttall:
                    {
                        double w = 2.0 * x / (factor * tapCount);
                        double t = -Math.Cos(w);
                        y *= 0.3635819 - 0.4891775 * t + 0.1365995 * (2 * t * t - 1)
                             - 0.0106411 * (4 * t * t * t - 3 * t);
                        break;
                    }

                    case SwrFilterType.Kaiser:
                    {
                        double w = 2.0 * x / (factor * tapCount * Math.PI);
                        y *= SwrMathematics.AvBesselI0(kaiserBeta * Math.Sqrt(Math.Max(1 - w * w, 0)));
                        break;
                    }

                    default:
                        // The C asserts here. An unhandled filter type must not fall through as
                        // an unwindowed sinc, which would be a quiet change of filter rather
                        // than a failure.
                        throw new ArgumentOutOfRangeException(nameof(filterType), filterType,
                            "Unhandled swresample filter type.");
                }

                tab[i] = y;
                s = -s;
                if (ph == 0)
                    norm += y;
            }

            // Normalise so that a uniform signal stays the same. norm is phase 0's sum, for
            // every phase — see the remarks; this single line is the defect that was fixed.
            for (int i = 0; i < tapCount; i++)
                filter[ph * alloc + i] = (float)(tab[i] * scale / norm);

            if (phaseCount % 2 != 0)
                continue;

            for (int i = 0; i < tapCount; i++)
                filter[(phaseCount - ph) * alloc + tapCount - 1 - i] = filter[ph * alloc + i];
        }
    }

    /// <summary>
    /// <c>resample_init</c>, for the float sample format the player uses.
    /// </summary>
    /// <remarks>
    /// <para>
    /// FFmpeg's defaults, which are what <c>swr_alloc</c> leaves in place and therefore what
    /// <c>ffmpeg -af aresample</c> runs with: <c>cutoff</c> 0.97, <c>filter_size</c> 32,
    /// <c>phase_shift</c> 10, Kaiser, <c>kaiser_beta</c> 9.0, <c>exact_rational</c> on, and
    /// <c>linear_interp</c> <b>on</b> — <c>options.c:86</c>, which reaches this as <c>linear</c>.
    /// They are the gate's reference configuration, so they are the defaults here rather than a
    /// quality enum of our own.
    /// </para>
    /// <para>
    /// The <c>linear</c> default was written as <c>false</c> first, from an assumption rather than
    /// from the option table. It makes no difference for 44.1→192 kHz, where the ratio is exact
    /// and <c>dst_incr_mod</c> comes out zero so <c>multiple_resample</c> picks
    /// <see cref="ResampleCommon"/> either way — and every difference for a ratio like 44.1→48,
    /// where the remainder is non-zero and FFmpeg interpolates between phases.
    /// </para>
    /// </remarks>
    public static SwrResampleContext ResampleInit(int outRate, int inRate, int filterSize = 32,
                                                  int phaseShift = 10, bool linear = true,
                                                  double cutoff0 = 0,
                                                  SwrFilterType filterType = SwrFilterType.Kaiser,
                                                  double kaiserBeta = 9.0,
                                                  bool exactRational = true)
    {
        double cutoff = cutoff0 != 0 ? cutoff0 : 0.97;
        double factor = Math.Min(outRate * cutoff / inRate, 1.0);
        int phaseCount = 1 << phaseShift;
        int phaseCountCompensation = phaseCount;

        int filterLength = Math.Max((int)Math.Ceiling(filterSize / factor), 1);
        if (filterLength > 1)
            filterLength = (filterLength + 1) & ~1;   // FFALIGN(filterLength, 2)

        if (exactRational)
        {
            if (SwrMathematics.AvReduce(out int phaseCountExact, out _, outRate, inRate, int.MaxValue)
                && phaseCountExact <= phaseCount)
            {
                phaseCountCompensation = phaseCountExact * (phaseCount / phaseCountExact);
                phaseCount = phaseCountExact;
            }
        }

        var c = new SwrResampleContext
        {
            // AV_SAMPLE_FMT_FLTP: the C sets filter_shift to 0, so the scale below is 1 and the
            // bank holds the coefficients unscaled. The integer formats shift by 15 or 30.
            FilterShift = 0,
            PhaseCount = phaseCount,
            Linear = linear ? 1 : 0,
            Factor = factor,
            FilterLength = filterLength,
            FilterAlloc = (filterLength + 7) & ~7,    // FFALIGN(filterLength, 8)
            FilterType = filterType,
            KaiserBeta = kaiserBeta,
            PhaseCountCompensation = phaseCountCompensation
        };

        // (phaseCount + 1) rows, because the two copies below spill one row past the end.
        c.FilterBank = new float[c.FilterAlloc * (phaseCount + 1)];

        BuildFilter(c.FilterBank, factor, c.FilterLength, c.FilterAlloc, phaseCount,
                    1 << c.FilterShift, filterType, kaiserBeta);

        // The wrap guard. The C copies the first phase's taps to just past the last row and the
        // last tap of phase 0 to the row boundary itself, so the inner loop can address
        // phase_count without a bounds test. Copied with the same odd offsets — note the "+1" on
        // the destination of the first copy and the (filter_alloc - 1) length, which are not
        // symmetric and are not a typo in the C.
        Array.Copy(c.FilterBank, 0,
                   c.FilterBank, c.FilterAlloc * phaseCount + 1,
                   c.FilterAlloc - 1);
        c.FilterBank[c.FilterAlloc * phaseCount] = c.FilterBank[c.FilterAlloc - 1];

        c.CompensationDistance = 0;

        if (!SwrMathematics.AvReduce(out int srcIncr, out int dstIncr,
                                     outRate, inRate * (long)phaseCount, int.MaxValue / 2))
        {
            throw new InvalidOperationException(
                $"could not reduce {outRate}/{inRate * (long)phaseCount} for the resampler's " +
                "position arithmetic");
        }

        c.SrcIncr = srcIncr;
        c.DstIncr = dstIncr;

        // Scaled up so the fractional part has resolution, exactly as the C does: both are
        // doubled while both stay under 1<<20.
        while (c.DstIncr < (1 << 20) && c.SrcIncr < (1 << 20))
        {
            c.DstIncr *= 2;
            c.SrcIncr *= 2;
        }

        c.IdealDstIncr = c.DstIncr;
        c.DstIncrDiv = c.DstIncr / c.SrcIncr;
        c.DstIncrMod = c.DstIncr % c.SrcIncr;

        c.Index = -phaseCount * ((c.FilterLength - 1) / 2);
        c.Frac = 0;

        return c;
    }

    /// <summary>
    /// <c>resample_one</c>: nearest-sample picking, for when there is no filter to apply.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>No filtering at all - it reads one input sample per output sample and drops or repeats
    /// as the ratio demands.</b> <c>multiple_resample</c> takes this path only when
    /// <c>filter_length == 1 &amp;&amp; phase_count == 1</c>, which needs a filter size of 1 and
    /// a phase shift of 0; ffmpeg's <c>aresample</c> exposes both, and nothing else reaches it.
    /// </para>
    /// <para>
    /// <b>The index is 32.32 fixed point and the <c>+ 1</c> on the increment is load-bearing.</b>
    /// <c>index2 &gt;&gt; 32</c> is the sample to read, so the fraction decides where each
    /// output lands; the C adds one to the increment - "(1LL&lt;&lt;32) * dst_incr / src_incr +
    /// 1" - which biases every step up by one 2^-32 of a sample. Dropping it changes which input
    /// sample a long run picks, late rather than early, so it is not rounding noise.
    /// </para>
    /// </remarks>
    public static void ResampleOne(Span<float> dest, ReadOnlySpan<float> source, int destSize,
                                   long index2, long increment)
    {
        for (int destIndex = 0; destIndex < destSize; destIndex++)
        {
            dest[destIndex] = source[(int)(index2 >> 32)];
            index2 += increment;
        }
    }

    /// <summary>
    /// <c>get_out_samples</c> (<c>swr_get_out_samples</c>): an upper bound on what a given input
    /// count can produce.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>An upper bound, and the C says why it is loose.</b> Its own comment: "The + 2 are added
    /// to allow implementations to be slightly inaccurate, they should not be needed currently.
    /// They also make it easier to proof that changes and optimizations do not break the upper
    /// bound." Two of them - one inside the numerator and one after the rescale - and both are
    /// kept, because a caller sizes a buffer with this and a bound that is occasionally one
    /// short is a buffer overrun in someone else's code.
    /// </para>
    /// <para>
    /// The rescale ROUNDS UP for the same reason. The compensation branch takes the larger of the
    /// plain bound and the compensated one, since compensation can only produce MORE output per
    /// input, never less.
    /// </para>
    /// </remarks>
    public static long GetOutSamples(SwrResampleContext c, int inBufferCount, int inSamples,
                                     int inSampleRate, int outSampleRate)
    {
        long num = inBufferCount + 2L + inSamples;
        num *= c.PhaseCount;
        num -= c.Index;
        num = SwrMathematics.AvRescaleRoundUp(num, outSampleRate,
                                              (long)inSampleRate * c.PhaseCount) + 2;

        if (c.CompensationDistance != 0)
        {
            if (num > int.MaxValue)
            {
                throw new InvalidOperationException(
                    $"swresample: {num} output samples is past int.MaxValue, which the C reports "
                    + "as EINVAL rather than returning.");
            }

            num = Math.Max(num, (((num * c.IdealDstIncr) - 1) / c.DstIncr) + 1);
        }

        return num;
    }

    /// <summary>
    /// <c>rebuild_filter_bank_with_compensation</c>: a second filter bank, at the phase count
    /// compensation needs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Compensation changes the output rate slightly, and a filter bank built for an exact
    /// rational ratio cannot express that.</b> <c>resample_init</c> reduces the phase count to
    /// the exact ratio when it can - that is what <c>exact_rational</c> buys - and keeps the
    /// unreduced count in <c>phase_count_compensation</c>. This rebuilds the bank at that larger
    /// count so the increments have somewhere to move. When the two counts are equal there is
    /// nothing to do, which is the common case and the first line.
    /// </para>
    /// <para>
    /// <b>The two copies at the end are the wrap-around taps</b>, and they are not symmetric: one
    /// copies the first <c>filter_alloc - 1</c> elements to just past the end of the bank, the
    /// other copies the LAST element of the first filter to the position before it. The C's
    /// assertion that <c>frac</c> and <c>dst_incr_mod</c> are both zero is why this can only run
    /// before any sample has been resampled.
    /// </para>
    /// </remarks>
    public static void RebuildFilterBankWithCompensation(SwrResampleContext c)
    {
        int phaseCount = c.PhaseCountCompensation;

        if (phaseCount == c.PhaseCount)
            return;

        if (c.Frac != 0 || c.DstIncrMod != 0)
        {
            throw new InvalidOperationException(
                "swresample: the filter bank cannot be rebuilt once resampling has advanced - "
                + $"frac is {c.Frac} and dst_incr_mod is {c.DstIncrMod}, and the C asserts both "
                + "are zero here. Compensation has to be set before the first sample.");
        }

        var newBank = new float[c.FilterAlloc * (phaseCount + 1)];

        BuildFilter(newBank, c.Factor, c.FilterLength, c.FilterAlloc, phaseCount,
                    1 << c.FilterShift, c.FilterType, c.KaiserBeta);

        // The wrap-around taps, in the C's order and lengths.
        Array.Copy(newBank, 0, newBank, (c.FilterAlloc * phaseCount) + 1, c.FilterAlloc - 1);
        newBank[c.FilterAlloc * phaseCount] = newBank[c.FilterAlloc - 1];

        if (!SwrMathematics.AvReduce(out int newSrcIncr, out int newDstIncr, c.SrcIncr,
                                     c.DstIncr * (long)(phaseCount / c.PhaseCount),
                                     int.MaxValue / 2))
        {
            throw new InvalidOperationException(
                "swresample: the compensated increments could not be reduced, which the C "
                + "reports as EINVAL.");
        }

        c.SrcIncr = newSrcIncr;
        c.DstIncr = newDstIncr;

        while (c.DstIncr < (1 << 20) && c.SrcIncr < (1 << 20))
        {
            c.DstIncr *= 2;
            c.SrcIncr *= 2;
        }

        c.IdealDstIncr = c.DstIncr;
        c.DstIncrDiv = c.DstIncr / c.SrcIncr;
        c.DstIncrMod = c.DstIncr % c.SrcIncr;
        c.Index *= phaseCount / c.PhaseCount;
        c.PhaseCount = phaseCount;
        c.FilterBank = newBank;
    }

    /// <summary>
    /// <c>set_compensation</c>: skew the output rate by <paramref name="sampleDelta"/> samples
    /// over the next <paramref name="compensationDistance"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is what a player uses to hold audio against an external clock: rather than dropping
    /// or inserting samples, the resampler's step is nudged so the drift is absorbed smoothly.
    /// <c>multiple_resample</c> counts the distance down and restores the ideal increment when
    /// it reaches zero.
    /// </para>
    /// <para>
    /// <b>A distance of zero means STOP compensating, and it is not the same as a delta of
    /// zero.</b> With a distance the increment is skewed; without one it is reset to ideal. The
    /// filter bank is rebuilt only when both are non-zero, because that is the only case that
    /// needs the finer phase count.
    /// </para>
    /// </remarks>
    public static void SetCompensation(SwrResampleContext c, int sampleDelta,
                                       int compensationDistance)
    {
        if (compensationDistance != 0 && sampleDelta != 0)
            RebuildFilterBankWithCompensation(c);

        c.CompensationDistance = compensationDistance;

        c.DstIncr = compensationDistance != 0
            ? (int)(c.IdealDstIncr - (c.IdealDstIncr * (long)sampleDelta / compensationDistance))
            : c.IdealDstIncr;

        c.DstIncrDiv = c.DstIncr / c.SrcIncr;
        c.DstIncrMod = c.DstIncr % c.SrcIncr;
    }


    /// <summary>
    /// <c>resample_common</c> from <c>resample_template.c</c>, for float samples.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The dot product below uses <b>two accumulators</b> over even and odd taps, summed only at
    /// the end. That is not a micro-optimisation to tidy away: float addition is not associative,
    /// so a single-accumulator loop computes a different result and can never be bit-exact
    /// against <c>-cpuflags 0</c>. The existing <c>ConvolveSse</c> uses two <c>Vector128</c>
    /// accumulators, which is a third summation order again.
    /// </para>
    /// <para>
    /// Returns the number of input samples consumed, which is what the caller advances its buffer
    /// by.
    /// </para>
    /// </remarks>
    public static int ResampleCommon(SwrResampleContext c, Span<float> dest,
                                     ReadOnlySpan<float> src, int n, bool updateContext)
    {
        int index = c.Index;
        int frac = c.Frac;
        int sampleIndex = 0;

        while (index >= c.PhaseCount)
        {
            sampleIndex++;
            index -= c.PhaseCount;
        }

        for (int dstIndex = 0; dstIndex < n; dstIndex++)
        {
            int filterBase = c.FilterAlloc * index;

            // FELEM2 is float for AV_SAMPLE_FMT_FLTP — resample_template.c:47, not double.
            // Accumulating in double here would be "more accurate" and would disagree with
            // ffmpeg on the last bits of every sample, which is the only thing the gate
            // measures. FOFFSET is 0 for the float formats.
            float val = 0;
            float val2 = 0;
            int i;

            for (i = 0; i + 1 < c.FilterLength; i += 2)
            {
                val += src[sampleIndex + i] * c.FilterBank[filterBase + i];
                val2 += src[sampleIndex + i + 1] * c.FilterBank[filterBase + i + 1];
            }
            if (i < c.FilterLength)
                val += src[sampleIndex + i] * c.FilterBank[filterBase + i];

            dest[dstIndex] = val + val2;

            frac += c.DstIncrMod;
            index += c.DstIncrDiv;
            if (frac >= c.SrcIncr)
            {
                frac -= c.SrcIncr;
                index++;
            }

            while (index >= c.PhaseCount)
            {
                sampleIndex++;
                index -= c.PhaseCount;
            }
        }

        if (updateContext)
        {
            c.Frac = frac;
            c.Index = index;
        }

        return sampleIndex;
    }

    /// <summary>
    /// <c>resample_linear</c> from <c>resample_template.c:149</c>, for float samples.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Interpolates between two <i>adjacent phases</i> of the bank rather than between samples:
    /// it convolves twice, once with phase <c>index</c> and once with phase <c>index + 1</c>
    /// (addressed as <c>filter[i + filter_alloc]</c>), and mixes the two by
    /// <c>frac / src_incr</c>. That is what gives the bank's 640 phases an effectively continuous
    /// resolution, and it is why the bank is allocated with <c>phase_count + 1</c> rows — the last
    /// phase reads the row after it, which is the wrap guard <c>ResampleInit</c> fills.
    /// </para>
    /// <para>
    /// For the float formats (<c>FILTER_SHIFT == 0</c>) the C precomputes
    /// <c>inv_src_incr = 1.0 / src_incr</c> and <i>multiplies</i>, where the integer paths divide.
    /// The order is copied: <c>(v2 - val) * inv_src_incr * frac</c> is not the same float as
    /// <c>(v2 - val) * frac / src_incr</c>.
    /// </para>
    /// <para>
    /// Note the inner loop here does <b>not</b> split into two accumulators the way
    /// <see cref="ResampleCommon"/> does — it runs one tap at a time over both phases. That
    /// asymmetry is in the C, and the two functions agree only when <c>frac</c> and
    /// <c>dst_incr_mod</c> are both zero, which is the condition the caller tests before choosing
    /// between them.
    /// </para>
    /// </remarks>
    public static int ResampleLinear(SwrResampleContext c, Span<float> dest,
                                     ReadOnlySpan<float> src, int n, bool updateContext)
    {
        int index = c.Index;
        int frac = c.Frac;
        int sampleIndex = 0;

        double invSrcIncr = 1.0 / c.SrcIncr;

        while (index >= c.PhaseCount)
        {
            sampleIndex++;
            index -= c.PhaseCount;
        }

        for (int dstIndex = 0; dstIndex < n; dstIndex++)
        {
            int filterBase = c.FilterAlloc * index;

            float val = 0;   // FOFFSET
            float v2 = 0;

            for (int i = 0; i < c.FilterLength; i++)
            {
                val += src[sampleIndex + i] * c.FilterBank[filterBase + i];
                v2 += src[sampleIndex + i] * c.FilterBank[filterBase + i + c.FilterAlloc];
            }

            val += (float)((v2 - val) * invSrcIncr * frac);

            dest[dstIndex] = val;

            frac += c.DstIncrMod;
            index += c.DstIncrDiv;
            if (frac >= c.SrcIncr)
            {
                frac -= c.SrcIncr;
                index++;
            }

            while (index >= c.PhaseCount)
            {
                sampleIndex++;
                index -= c.PhaseCount;
            }
        }

        if (updateContext)
        {
            c.Frac = frac;
            c.Index = index;
        }

        return sampleIndex;
    }
}
