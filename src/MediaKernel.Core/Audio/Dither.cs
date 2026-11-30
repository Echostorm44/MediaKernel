// MediaKernel - swresample's dither: the noise added when narrowing a sample format.
//
// A translation of swri_get_dither and swri_dither_init from
// ffmpeg-master/libswresample/dither.c. Narrowing 24-bit or float audio to 16 bits quantises every
// sample onto a coarser grid, and doing it by rounding alone correlates the error with the signal,
// which is audible as a gritty distortion on quiet passages rather than as hiss. Adding a small
// amount of noise first decorrelates it: the error becomes noise, which the ear tolerates far
// better than distortion.

using System;

namespace MediaKernel.Core.Audio;

/// <summary>
/// Dither modes, as swresample's <c>SwrDitherType</c>.
/// </summary>
/// <remarks>
/// The numbering is the C's, because <c>swri_dither_init</c> compares against it with
/// <c>&lt;</c> and <c>&gt;</c> rather than by name — the gap before
/// <see cref="NoiseShapingBase"/> is deliberate and the refusal below depends on it.
/// </remarks>
public enum DitherMethod
{
    /// <summary>No dither; the sample is rounded.</summary>
    None = 0,

    /// <summary>One uniform draw per sample, centred by subtracting a half.</summary>
    Rectangular = 1,

    /// <summary>Two uniform draws subtracted, giving a triangular distribution.</summary>
    Triangular = 2,

    /// <summary>
    /// Triangular noise with a high-pass applied, which is the usual choice.
    /// </summary>
    /// <remarks>
    /// The high-pass moves the noise energy towards frequencies the ear is less sensitive to, so
    /// the same amount of dither is less audible. It is what ffmpeg falls back to when a
    /// noise-shaping mode is asked for at a sample rate that has no filter.
    /// </remarks>
    TriangularHighpass = 3,

    /// <summary>
    /// The base of the noise-shaping modes, which are not part of ffmpeg's public API.
    /// </summary>
    /// <remarks>
    /// Named here because <c>swri_dither_init</c> <b>refuses</b> any method between
    /// <see cref="TriangularHighpass"/> and this value — they are a reserved gap, not modes — and
    /// a port that treated the enum as contiguous would silently accept them.
    /// </remarks>
    NoiseShapingBase = 64
}

/// <summary>
/// The dither noise swresample adds when narrowing a sample format.
/// </summary>
public static class Dither
{
    /// <summary>
    /// <c>swri_get_dither</c>: fills a buffer with one channel's dither noise.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Two passes, and the first generates two extra values.</b> The high-pass in the second
    /// pass reads <c>tmp[i]</c>, <c>tmp[i+1]</c> and <c>tmp[i+2]</c>, so the first pass runs to
    /// <c>len + 2</c> — that is the whole of what <c>TMP_EXTRA</c> is for, and a port that
    /// generated only <c>len</c> values would read past the end on the last two samples.
    /// </para>
    /// <para>
    /// <b>The triangular modes consume two seeds per sample, rectangular consumes one.</b> So the
    /// pseudo-random sequences are not the same stream sampled differently — they diverge from the
    /// first sample, and a port that drew once and reused the value for both would match
    /// rectangular and nothing else.
    /// </para>
    /// <para>
    /// <b>The seed is deterministic</b>, which is what makes this comparable at all:
    /// <c>swresample.c</c> passes <c>(12345678913579 * channel + 3141592) % 2718281828</c>, so
    /// the noise for a given channel is the same on every run and in every build.
    /// </para>
    /// <para>
    /// <b>The division is by <c>UINT_MAX</c>, not by 2^32.</b> One less than the power of two, so
    /// the values reach very slightly past the nominal range — a difference of one part in four
    /// billion that is nevertheless a different double, and therefore a different rounded sample
    /// now and then.
    /// </para>
    /// </remarks>
    /// <param name="destination">Receives <paramref name="length"/> noise values.</param>
    /// <param name="length">How many samples of noise to produce.</param>
    /// <param name="seed">The channel's seed; see <see cref="SeedForChannel"/>.</param>
    /// <param name="method">Which distribution.</param>
    /// <param name="noiseScale">
    /// <c>dither.noise_scale</c> from <see cref="Initialise"/>, which carries the output width.
    /// </param>
    public static void Generate(Span<double> destination, int length, uint seed,
                                DitherMethod method, double noiseScale)
    {
        if (length <= 0)
            return;

        if (destination.Length < length)
        {
            throw new ArgumentException(
                $"the destination holds {destination.Length} samples but {length} were asked for",
                nameof(destination));
        }

        if (method is DitherMethod.None or >= DitherMethod.NoiseShapingBase
            or > DitherMethod.TriangularHighpass)
        {
            // Unknown input fails loudly. The C asserts `method < SWR_DITHER_NB` inside the
            // loop; the reserved gap and the noise-shaping modes are refused by Initialise
            // before they reach here, and None means this should not have been called.
            throw new ArgumentOutOfRangeException(
                nameof(method), method,
                "only the rectangular and the two triangular modes generate noise this way; "
                + "noise shaping applies its filter in a separate pass and None adds nothing");
        }

        // TMP_EXTRA = 2, because the high-pass reads two values ahead.
        const int Extra = 2;
        int generated = length + Extra;
        double[]? rented = null;
        Span<double> tmp = generated <= 256
            ? stackalloc double[256]
            : (rented = System.Buffers.ArrayPool<double>.Shared.Rent(generated));

        try
        {
            for (int i = 0; i < generated; i++)
            {
                double v;
                seed = seed * 1664525u + 1013904223u;

                if (method == DitherMethod.Rectangular)
                {
                    v = (double)seed / uint.MaxValue - 0.5;
                }
                else
                {
                    // TWO draws, subtracted. This is what makes the distribution triangular, and
                    // it is also why the sequence diverges from rectangular's immediately.
                    v = (double)seed / uint.MaxValue;
                    seed = seed * 1664525u + 1013904223u;
                    v -= (double)seed / uint.MaxValue;
                }

                tmp[i] = v;
            }

            for (int i = 0; i < length; i++)
            {
                double v = method == DitherMethod.TriangularHighpass
                    // A three-tap difference, normalised by sqrt(6) so the variance is unchanged.
                    ? (-tmp[i] + 2 * tmp[i + 1] - tmp[i + 2]) / Math.Sqrt(6)
                    : tmp[i];

                destination[i] = v * noiseScale;
            }
        }
        finally
        {
            if (rented is not null)
                System.Buffers.ArrayPool<double>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// The seed <c>swresample.c</c> uses for a given channel.
    /// </summary>
    /// <remarks>
    /// <c>(12345678913579ULL * ch + 3141592) % 2718281828U</c>, computed in 64 bits before the
    /// modulus — in 32 bits the multiply wraps and gives a different seed for every channel but
    /// the first, which would match ffmpeg on mono and on nothing else.
    /// </remarks>
    public static uint SeedForChannel(int channel) =>
        (uint)((12345678913579UL * (ulong)(uint)channel + 3141592UL) % 2718281828UL);

    /// <summary>
    /// What <see cref="Initialise"/> worked out.
    /// </summary>
    /// <param name="Method">
    /// The method to use, which is not always the one asked for: a noise-shaping mode with no
    /// filter for the sample rate falls back to <see cref="DitherMethod.TriangularHighpass"/>,
    /// and a conversion that needs no dither comes back as <see cref="DitherMethod.None"/>.
    /// </param>
    /// <param name="NoiseScale">
    /// The scale <see cref="Dither.Generate"/> multiplies each noise value by.
    /// </param>
    /// <remarks>
    /// <b>For a noise-shaping mode this is 1, not the format scale</b>, and that is not an
    /// oversight in either direction. <c>swri_dither_init</c> sets <c>noise_scale</c> to the
    /// format scale like everything else, and then <c>swr_init</c> in <c>swresample.c</c>
    /// <i>overrides it back to 1</i> for any method above the noise-shaping base. The shaping
    /// loop adds the noise to a value already in output-code units, so unscaled noise is the only
    /// dimensionally sensible choice — and the override lives in a different file from the
    /// function that reads it, which is why reading <c>dither.c</c> alone cannot find it.
    /// </remarks>
    /// <param name="Shaping">
    /// The noise-shaping filter chosen, or <c>null</c> when the mode adds plain noise.
    /// </param>
    /// <param name="InverseScale">
    /// <c>ns_scale_1</c> for the shaper, already adjusted for the filter's gain. Zero when no
    /// shaping is in use. <b>It is not the reciprocal of either scale</b> — see
    /// <see cref="NoiseShaper.AdjustInverseScale"/>.
    /// </param>
    /// <param name="FellBackFromShaping">
    /// Whether a noise-shaping mode was asked for and no filter matched the output rate, so the
    /// triangular high-pass was substituted. Surfaced rather than only logged: a caller that asked
    /// for Shibata and silently got something else should be able to tell.
    /// </param>
    public readonly record struct DitherSetup(DitherMethod Method, double NoiseScale,
                                              NoiseShapingTaps? Shaping = null,
                                              double InverseScale = 0,
                                              bool FellBackFromShaping = false,
                                              double ShapingScale = 0);

    /// <summary>
    /// <c>swri_dither_init</c>: the scale for a given format pair, and whether to dither at all.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A zero scale means no dither, and that is a conversion fact rather than a preference.</b>
    /// Widening a format, or leaving it unchanged, has no quantisation error to decorrelate — so
    /// the C sets the method to 0 and returns, and a port that dithered anyway would add noise to
    /// a conversion that was previously exact.
    /// </para>
    /// <para>
    /// <b><c>output_sample_bits &amp; 31</c> is a bit test, not a comparison.</b> It is false for
    /// 0 and for 32, so a 32-bit output into a 32-bit format is the one S32→S32 case that does
    /// <i>not</i> get a scale of 1. Reading it as <c>!= 32</c> is wrong for 0 and for 64.
    /// </para>
    /// <para>
    /// <b>The scales are powers of two chosen so one unit of noise is one unit of the output
    /// grid.</b> Float input divides, because its samples are in −1..1; integer input multiplies,
    /// because its samples are already counts.
    /// </para>
    /// </remarks>
    /// <param name="method">The requested method.</param>
    /// <param name="inputFormat">The internal sample format the noise is added in.</param>
    /// <param name="outputFormat">The format being converted to.</param>
    /// <param name="userScale">
    /// <c>dither.scale</c>, the user's multiplier. 1 leaves the computed scale alone.
    /// </param>
    /// <param name="outputSampleBits">
    /// <c>dither.output_sample_bits</c>: how many bits of a 32-bit output are really used, or 0
    /// when it is the full width.
    /// </param>
    /// <param name="outputSampleRate">
    /// The output rate, which the noise-shaping filters are selected by. Only consulted for a
    /// shaping mode, so it may be left at zero for the plain ones.
    /// </param>
    public static DitherSetup Initialise(DitherMethod method,
                                         DitherSampleFormat inputFormat,
                                         DitherSampleFormat outputFormat,
                                         double userScale = 1.0,
                                         int outputSampleBits = 0,
                                         int outputSampleRate = 0)
    {
        // The reserved gap between the triangular high-pass and the noise-shaping base is
        // REFUSED, not clamped. Those values are not modes.
        if (method > DitherMethod.TriangularHighpass && method <= DitherMethod.NoiseShapingBase)
        {
            throw new ArgumentOutOfRangeException(
                nameof(method), method,
                $"dither methods between {DitherMethod.TriangularHighpass} and "
                + $"{DitherMethod.NoiseShapingBase} are a reserved gap in swresample's enum, not "
                + "modes, and the C returns EINVAL for them");
        }

        double scale = 0;

        if (inputFormat is DitherSampleFormat.Float or DitherSampleFormat.Double)
        {
            // Float input is in -1..1, so the scale DIVIDES down to one output step.
            scale = outputFormat switch
            {
                DitherSampleFormat.Int32 => 1.0 / (1L << 31),
                DitherSampleFormat.Int16 => 1.0 / (1L << 15),
                DitherSampleFormat.UInt8 => 1.0 / (1L << 7),
                _ => 0
            };
        }

        // A bit test, not a comparison: false for 0 and for 32.
        if (inputFormat == DitherSampleFormat.Int32 && outputFormat == DitherSampleFormat.Int32
            && (outputSampleBits & 31) != 0)
        {
            scale = 1;
        }

        if (inputFormat == DitherSampleFormat.Int32 && outputFormat == DitherSampleFormat.Int16)
            scale = 1 << 16;

        if (inputFormat == DitherSampleFormat.Int32 && outputFormat == DitherSampleFormat.UInt8)
            scale = 1 << 24;

        if (inputFormat == DitherSampleFormat.Int16 && outputFormat == DitherSampleFormat.UInt8)
            scale = 1 << 8;

        scale *= userScale;

        if (outputFormat == DitherSampleFormat.Int32 && outputSampleBits != 0)
            scale *= 1 << (32 - outputSampleBits);

        // Nothing to decorrelate: the conversion widens or is a no-op.
        if (scale == 0)
            return new DitherSetup(DitherMethod.None, 0);

        if (method <= DitherMethod.NoiseShapingBase)
            return new DitherSetup(method, scale);

        // ── a noise-shaping mode: find the filter for this output rate ──
        var wanted = (NoiseShapingFilter)method;
        NoiseShapingTaps? filter = NoiseShapingData.Find(wanted, outputSampleRate);

        if (filter is null)
        {
            // The C warns and substitutes the triangular high-pass. That is the right behaviour -
            // refusing would stop a conversion ffmpeg completes - but the substitution is
            // REPORTED here rather than only logged, so a caller that asked for Shibata and got
            // something else can tell.
            return new DitherSetup(DitherMethod.TriangularHighpass, scale,
                                   FellBackFromShaping: true);
        }

        int outputBytes = outputFormat switch
        {
            DitherSampleFormat.UInt8 => 1,
            DitherSampleFormat.Int16 => 2,
            DitherSampleFormat.Int32 or DitherSampleFormat.Float => 4,
            DitherSampleFormat.Double => 8,
            _ => throw new ArgumentOutOfRangeException(nameof(outputFormat), outputFormat,
                     "no byte width is known for this format")
        };

        // ns_scale_1 starts as 1/scale and is then pulled in by the filter's gain.
        double inverseScale = NoiseShaper.AdjustInverseScale(
            1.0 / scale, filter.Value.GainCentiBels, outputBytes);

        // THE NOISE SCALE IS 1, not `scale`. swri_dither_init sets noise_scale to the format
        // scale along with everything else, and then swr_init overrides it back to 1 for any
        // shaping mode - a different file from the one that reads it. The shaping loop adds the
        // noise to a value already in output-code units, so unscaled noise is the only
        // dimensionally sensible choice; using the format scale makes the noise about 32,000
        // times too small, which does not break the filter - it just stops the dither doing
        // anything, and the output then differs from ffmpeg's from the first sample.
        return new DitherSetup(method, NoiseScale: 1.0, filter, inverseScale,
                               ShapingScale: scale);
    }
}

/// <summary>
/// The packed sample formats <c>swri_dither_init</c> distinguishes.
/// </summary>
/// <remarks>
/// The C calls <c>av_get_packed_sample_fmt</c> on both arguments first, so planar and packed are
/// the same thing here and there is no point carrying the distinction.
/// </remarks>
public enum DitherSampleFormat
{
    UInt8,
    Int16,
    Int32,
    Float,
    Double
}
/// <summary>
/// The per-channel state a noise shaper carries between calls.
/// </summary>
/// <remarks>
/// <para>
/// <b>The error buffer is twice the tap count, deliberately.</b> The shaping loop reads
/// <c>taps</c> consecutive errors starting at a moving position, and writes each new error to
/// <i>both</i> <c>pos</c> and <c>pos + taps</c> — so the window never has to wrap mid-read. A
/// buffer of exactly <c>taps</c> with a modulo in the inner loop would be the same filter and a
/// slower one, and it is not what the C does.
/// </para>
/// <para>
/// <b>The position walks backwards.</b> <c>pos = pos ? pos - 1 : taps - 1</c>, so the newest error
/// is always at the lowest index of the window and the coefficients line up without reversal.
/// </para>
/// </remarks>
public sealed class NoiseShaperState
{
    private readonly float[][] errors;

    /// <summary>How many taps the chosen filter has.</summary>
    public int Taps { get; }

    /// <summary>Where in the circular error buffer the newest error sits.</summary>
    public int Position { get; set; }

    public NoiseShaperState(int channels, int taps)
    {
        if (channels <= 0)
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "need a channel");

        if (taps <= 0)
            throw new ArgumentOutOfRangeException(nameof(taps), taps, "need at least one tap");

        Taps = taps;
        errors = new float[channels][];
        for (int i = 0; i < channels; i++)
            errors[i] = new float[taps * 2];   // doubled, so the window never wraps
    }

    /// <summary>One channel's error history.</summary>
    public float[] Errors(int channel) => errors[channel];

    /// <summary>Clears the history, as a flush does.</summary>
    public void Reset()
    {
        foreach (float[] channel in errors)
            Array.Clear(channel);

        Position = 0;
    }
}

/// <summary>
/// swresample's noise-shaping dither.
/// </summary>
/// <remarks>
/// <para>
/// Plain dither decorrelates the quantisation error; <b>noise shaping goes further and moves it</b>
/// — a FIR filter over the accumulated error pushes the noise energy into frequencies the ear is
/// least sensitive to, so the same total noise power is substantially less audible. That is why
/// there are seven named filters rather than one: each is a different psychoacoustic weighting,
/// designed for a particular sample rate.
/// </para>
/// <para>
/// <b>This is not the same shape as plain dither.</b> Plain dither is generated once into a buffer
/// and added; the shaper has to see each output sample's error before it can compute the next
/// input, so it runs sample by sample and cannot be hoisted.
/// </para>
/// </remarks>
public static class NoiseShaper
{
    /// <summary>
    /// <c>swri_noise_shaping</c>: filters the accumulated error into the output.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Three different precisions, and all three are the C's.</b> The accumulator is
    /// <c>double</c> (<c>double d</c>); the two scales are <c>float</c> (<c>float S</c>,
    /// <c>float S_1</c>); and the <b>coefficients are float too</b> — the table in
    /// <c>noise_shaping_data.c</c> is <c>double const</c>, but <c>swri_dither_init</c> copies it
    /// into a <c>float ns_coeffs[NS_TAPS]</c>, narrowing on the way. The error history is float
    /// as well. Keeping any of it in double is "more accurate" in the way that always means wrong
    /// here, and it matters more than usual: this is a feedback filter, so a difference in the
    /// last bits compounds through the recursion rather than staying put.
    /// </para>
    /// <para>
    /// <b>The inner loop unrolls by four and over-reads by one tap when the count is 3 modulo
    /// 4.</b> The C asserts the coefficient at index <c>taps</c> is zero rather than guarding
    /// against it, and the table supplies that zero — so the padding is part of the data, not an
    /// implementation detail. See <see cref="NoiseShapingData"/>.
    /// </para>
    /// <para>
    /// <b>The error written back is <c>d1 - d</c></b>: the difference between the rounded output
    /// and what the filter asked for, which is the quantisation error this sample introduced. It
    /// is stored <i>before</i> the output is scaled, so the history is in filter units and not in
    /// output units.
    /// </para>
    /// </remarks>
    /// <param name="state">Per-channel error history; carried between calls.</param>
    /// <param name="coefficients">
    /// The filter taps as the <b>context</b> holds them: <see cref="float"/>, zero-padded.
    /// </param>
    /// <param name="noise">Dither noise for this block, one value per sample.</param>
    /// <param name="source">Input samples for one channel, in the internal format's units.</param>
    /// <param name="destination">Receives the shaped, rounded output.</param>
    /// <param name="channel">Which channel's history to use.</param>
    /// <param name="scale"><c>ns_scale</c>.</param>
    /// <param name="inverseScale"><c>ns_scale_1</c>, which is not simply 1/scale.</param>
    /// <param name="minimum">Lower clamp, the output format's minimum.</param>
    /// <param name="maximum">Upper clamp.</param>
    public static void Shape(NoiseShaperState state, ReadOnlySpan<float> coefficients,
                             ReadOnlySpan<float> noise, ReadOnlySpan<float> source,
                             Span<float> destination, int channel,
                             float scale, float inverseScale,
                             float minimum, float maximum)
    {
        int taps = state.Taps;

        if (coefficients.Length < taps)
        {
            throw new ArgumentException(
                $"the filter has {taps} taps but only {coefficients.Length} coefficients were "
                + "given; the shaping loop reads one past the tap count when the count is 3 "
                + "modulo 4, which is why the table is zero-padded",
                nameof(coefficients));
        }

        float[] errors = state.Errors(channel);
        int position = state.Position;
        int count = Math.Min(source.Length, Math.Min(destination.Length, noise.Length));

        for (int i = 0; i < count; i++)
        {
            // float scales, double accumulator - the C's types, not a simplification.
            double d = source[i] * inverseScale;

            int j = 0;
            for (; j < taps - 2; j += 4)
            {
                d -= coefficients[j] * errors[position + j]
                     + coefficients[j + 1] * errors[position + j + 1]
                     + coefficients[j + 2] * errors[position + j + 2]
                     + coefficients[j + 3] * errors[position + j + 3];
            }

            if (j < taps)
                d -= coefficients[j] * errors[position + j];

            position = position != 0 ? position - 1 : taps - 1;

            double rounded = Math.Round(d + noise[i], MidpointRounding.ToEven);

            // Written to BOTH halves, which is what lets the window be read without wrapping.
            // And it is the error in FILTER units: stored before the output scale is applied.
            errors[position + taps] = errors[position] = (float)(rounded - d);

            // The store NARROWS to the element type, which for the float internal format is
            // float - so the clamp and the narrowing both happen here, in that order.
            destination[i] = Math.Clamp((float)(rounded * scale), minimum, maximum);
        }

        state.Position = position;
    }

    /// <summary>
    /// The <c>ns_scale_1</c> adjustment <c>swri_dither_init</c> applies for the chosen filter.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Not simply the reciprocal of the scale.</b> The filter's gain is used to pull the
    /// inverse scale in a little —
    /// <c>ns_scale_1 *= 1 - exp(gain_cB * ln10 * 0.005) * 2 / (1 &lt;&lt; (8 * bytes))</c> — which
    /// leaves headroom so the shaped signal clips rarely. The filter's author chose each gain for
    /// that purpose and the C's own comment says clips are "not guaranteed none", which is why the
    /// shaping loop clamps rather than asserting.
    /// </para>
    /// <para>
    /// <c>0.005</c> is <c>1/200</c>: centibels to bels is <c>/100</c>, and the extra factor of two
    /// is the conversion from a power ratio to an amplitude one. Written as one constant in the C,
    /// which is easy to read as a tolerance rather than as a unit conversion.
    /// </para>
    /// </remarks>
    public static double AdjustInverseScale(double inverseScale, int gainCentiBels,
                                            int outputBytesPerSample)
    {
        if (outputBytesPerSample is < 1 or > 8)
        {
            throw new ArgumentOutOfRangeException(
                nameof(outputBytesPerSample), outputBytesPerSample,
                "a sample format is between 1 and 8 bytes wide");
        }

        // M_LN10 * 0.005 - natural log of ten, then centibels to a power ratio halved.
        const double Ln10 = 2.30258509299404568402;
        double headroom = 1 - Math.Exp(gainCentiBels * Ln10 * 0.005) * 2
                              / (1 << (8 * outputBytesPerSample));

        return inverseScale * headroom;
    }
}
