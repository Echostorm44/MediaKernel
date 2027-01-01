// Translated from Chromaprint's vendored copy of FFmpeg's resample2.c - `av_resample_init`,
// `build_filter`, `bessel` and `av_resample` - and the chunking in audio_processor.cpp that
// drives it.
//
// WHY A FINGERPRINTER NEEDS ITS OWN RESAMPLER AND CANNOT BORROW A BETTER ONE
//
// Chromaprint resamples everything to 11025Hz before it looks at the spectrum, and it does so
// with FFmpeg's OLD integer resampler - a polyphase FIR with 16 taps, 256 phases, a Kaiser
// window of beta 9 and a cutoff of 0.8, with the coefficients quantised to 16-bit integers. That
// is not the resampler anybody would choose today: modern swresample and soxr are both better by
// every measure of resampling quality.
//
// Being better is exactly the problem. The fingerprints in AcoustID's database were computed
// through THIS resampler, so a fingerprint computed through a cleaner one is a fingerprint of
// slightly different audio. Measured on eight real files from the user's library: resampling with
// ffmpeg's swresample instead of this produced 4 differing bits out of 56,576, which is 0.0071%
// - far below anything AcoustID's matcher would notice, and not zero. Pink noise, which is the
// worst case because it is spectrally flat and sits everywhere near the quantiser thresholds,
// gave 4 bits out of 4,480, or 0.09%.
//
// So this exists to make the answer EXACT rather than merely good enough, because an exact
// fingerprinter can be gated byte-for-byte against the reference and an approximate one can only
// be gated against a tolerance - and a tolerance here would hide a real error of the same size
// as the one it was set to permit.
//
// THE INTEGER ARITHMETIC IS THE SPECIFICATION, NOT AN OPTIMISATION
//
// The coefficients are rounded to int16 with `lrintf`, which is round-half-to-EVEN on a FLOAT -
// and the value being rounded is a double, so it is narrowed to float first. The accumulator is
// int32. The output is `(val + 16384) >> 15` with a hand-written clamp. Computing any of that in
// floating point would be more accurate and would produce a different fingerprint; every one of
// those choices is reproduced rather than improved.
//
// THE CHUNKING IS PART OF THE ANSWER TOO, which is the part that is easy to miss. Chromaprint
// buffers 32,768 mono samples and resamples when the buffer is FULL, then moves whatever the
// resampler did not consume to the front. The resampler's behaviour depends on its buffer
// boundaries - the first call reflects samples around the start, and each call stops when the
// filter would read past the end - so a port that resampled the whole file in one pass would get
// a different answer. Deterministic, though: the boundaries follow from the buffer size alone and
// not from how the audio arrived.

using System;

namespace MediaKernel.Core.Fingerprinting;

/// <summary>
/// FFmpeg's <c>av_resample</c> as Chromaprint vendors and configures it: 11025Hz out, 16 taps,
/// 256 phases, Kaiser beta 9, cutoff 0.8, no linear interpolation.
/// </summary>
internal sealed class ChromaprintResampler
{
    /// <summary>`FILTER_SHIFT` for the default configuration - the int16 filter path.</summary>
    private const int FilterShift = 15;

    /// <summary>`WINDOW_TYPE` for the default configuration: a Kaiser window with beta 9.</summary>
    private const int WindowType = 9;

    /// <summary>`kResampleFilterLength`.</summary>
    private const int FilterSize = 16;

    /// <summary>`kResamplePhaseShift`, so there are 256 phases.</summary>
    private const int PhaseShift = 8;

    /// <summary>`kResampleCutoff`.</summary>
    private const double Cutoff = 0.8;

    /// <summary>`kMaxBufferSize`: the buffer whose fullness decides when resampling happens.</summary>
    internal const int MaxBufferSize = 1024 * 32;

    private readonly short[] filterBank;
    private readonly int filterLength;
    private readonly int phaseMask;
    private readonly int srcIncr;
    private readonly int dstIncr;

    private readonly short[] buffer = new short[MaxBufferSize];
    private readonly short[] output = new short[MaxBufferSize];

    private int index;
    private int frac;
    private int buffered;

    /// <summary>Takes resampled sound, which is only there until it returns.</summary>
    internal delegate void Consumer(ReadOnlySpan<short> samples);

    /// <summary>`av_resample_init(out_rate, in_rate, 16, 8, 0, 0.8)`.</summary>
    internal ChromaprintResampler(int outRate, int inRate)
    {
        double factor = Math.Min(outRate * Cutoff / inRate, 1.0);
        int phaseCount = 1 << PhaseShift;

        phaseMask = phaseCount - 1;
        filterLength = Math.Max((int)Math.Ceiling(FilterSize / factor), 1);
        filterBank = new short[filterLength * (phaseCount + 1)];

        BuildFilter(filterBank, factor, filterLength, phaseCount, 1 << FilterShift, WindowType);

        // The extra phase the linear-interpolation branch reads. `linear` is 0 here so nothing
        // reads it, but it is built because the C builds it and because a buffer whose tail is
        // uninitialised is the kind of difference that only shows up once somebody turns linear
        // interpolation on.
        Array.Copy(filterBank, 0, filterBank, filterLength * phaseCount + 1, filterLength - 1);
        filterBank[filterLength * phaseCount] = filterBank[filterLength - 1];

        srcIncr = outRate;
        dstIncr = inRate * phaseCount;
        index = -phaseCount * ((filterLength - 1) / 2);
        frac = 0;
    }

    /// <summary>
    /// `bessel`: the zeroth order modified Bessel function of the first kind.
    /// </summary>
    /// <remarks>
    /// The loop runs until the running value stops changing - <c>v != lastv</c> on doubles, not a
    /// fixed iteration count or an epsilon. Reproduced as written, because where it stops decides
    /// the last bits of every window coefficient.
    /// </remarks>
    private static double Bessel(double x)
    {
        double v = 1;
        double lastv = 0;
        double t = 1;

        x = x * x / 4;

        for (int i = 1; v != lastv; i++)
        {
            lastv = v;
            t *= x / (i * i);
            v += t;
        }

        return v;
    }

    /// <summary>
    /// `build_filter`: the polyphase bank, Kaiser windowed, normalised per phase and quantised.
    /// </summary>
    /// <remarks>
    /// <para>
    /// EACH PHASE IS NORMALISED SEPARATELY so that a constant input stays constant - the C's
    /// comment says "normalize so that an uniform color remains the same", which is a leftover
    /// from the image scaler this code is related to.
    /// </para>
    /// <para>
    /// THE QUANTISATION IS <c>av_clip(lrintf(tab[i] * scale / norm), ...)</c> AND BOTH HALVES
    /// MATTER. <c>lrintf</c> takes a FLOAT, so the double is narrowed first and then rounded
    /// half-to-even. Rounding the double directly, or rounding half-away-from-zero, changes
    /// individual coefficients by one and the resampled audio with them.
    /// </para>
    /// </remarks>
    private static void BuildFilter(short[] filter, double factor, int tapCount, int phaseCount,
                                    int scale, int type)
    {
        var tab = new double[tapCount];
        int center = (tapCount - 1) / 2;

        // "if upsampling, only need to interpolate, no filter"
        if (factor > 1.0)
            factor = 1.0;

        for (int ph = 0; ph < phaseCount; ph++)
        {
            double norm = 0;

            for (int i = 0; i < tapCount; i++)
            {
                double x = Math.PI * ((double)(i - center) - (double)ph / phaseCount) * factor;
                double y = x == 0 ? 1.0 : Math.Sin(x) / x;

                // WindowType is 9, so this is the `default` arm: a Kaiser window of beta 9.
                // The cubic and Blackman-Nuttall arms exist in the C for other configurations
                // and are unreachable here; they are left out rather than ported dead, and the
                // port checklist records that as the divergence it is.
                double w = 2.0 * x / (factor * tapCount * Math.PI);
                y *= Bessel(type * Math.Sqrt(Math.Max(1 - w * w, 0)));

                tab[i] = y;
                norm += y;
            }

            for (int i = 0; i < tapCount; i++)
            {
                // lrintf: narrow to float, then round half-to-even.
                float narrowed = (float)(tab[i] * scale / norm);
                long rounded = (long)Math.Round((double)narrowed, MidpointRounding.ToEven);

                filter[ph * tapCount + i] =
                    (short)Math.Clamp(rounded, short.MinValue, short.MaxValue);
            }
        }
    }

    /// <summary>
    /// `av_resample` with <c>linear = 0</c> and no compensation, which is how Chromaprint calls it.
    /// </summary>
    /// <remarks>
    /// Returns how many output samples were produced and reports how many input samples were
    /// consumed, exactly as the C's <c>*consumed</c> does - the caller moves the remainder to the
    /// front of its buffer and calls again.
    /// </remarks>
    private int Resample(Span<short> dst, ReadOnlySpan<short> src, int srcSize, out int consumed)
    {
        int localIndex = index;
        int localFrac = frac;
        int dstIncrFrac = dstIncr % srcIncr;
        int wholeDstIncr = dstIncr / srcIncr;

        int dstIndex = 0;

        for (; dstIndex < dst.Length; dstIndex++)
        {
            int filterOffset = filterLength * (localIndex & phaseMask);
            int sampleIndex = localIndex >> PhaseShift;
            int val = 0;

            if (sampleIndex < 0)
            {
                // The start of the stream: the filter reaches back before sample zero and the C
                // REFLECTS, by absolute value modulo the buffer size. Not zero-padding, which is
                // what a reimplementation would reach for, and which would change the first few
                // output samples and therefore the first subfingerprint.
                for (int i = 0; i < filterLength; i++)
                    val += src[Math.Abs(sampleIndex + i) % srcSize] * filterBank[filterOffset + i];
            }
            else if (sampleIndex + filterLength > srcSize)
            {
                // The filter would read past the end of what we have. Stop, and let the caller
                // bring more.
                break;
            }
            else
            {
                for (int i = 0; i < filterLength; i++)
                    val += src[sampleIndex + i] * filterBank[filterOffset + i];
            }

            // The C's rounding shift and its hand-written clamp, which is a branchless
            // saturation: anything outside int16 becomes the nearer bound.
            val = (val + (1 << (FilterShift - 1))) >> FilterShift;
            dst[dstIndex] = (uint)(val + 32768) > 65535 ? (short)((val >> 31) ^ 32767) : (short)val;

            localFrac += dstIncrFrac;
            localIndex += wholeDstIncr;

            if (localFrac >= srcIncr)
            {
                localFrac -= srcIncr;
                localIndex++;
            }
        }

        consumed = Math.Max(localIndex, 0) >> PhaseShift;

        if (localIndex >= 0)
            localIndex &= phaseMask;

        frac = localFrac;
        index = localIndex;

        return dstIndex;
    }

    /// <summary>
    /// `AudioProcessor::Consume`: takes sound in pieces of any size and hands on what comes out.
    /// </summary>
    /// <remarks>
    /// `AudioProcessor::ConsumeAligned` resamples when its 32,768-sample buffer is full and
    /// `Flush` resamples whatever is left at the end. The boundaries matter - see the file header
    /// - so they are reproduced, and they do not depend on how the sound arrives.
    /// </remarks>
    internal void Feed(ReadOnlySpan<short> mono, Consumer consumer)
    {
        while (mono.Length > 0)
        {
            int take = Math.Min(MaxBufferSize - buffered, mono.Length);
            mono[..take].CopyTo(buffer.AsSpan(buffered));
            mono = mono[take..];
            buffered += take;

            if (buffered == MaxBufferSize)
                Drain(consumer);
        }
    }

    /// <summary>`AudioProcessor::Flush`: whatever is in the buffer at the end.</summary>
    internal void Finish(Consumer consumer)
    {
        if (buffered > 0)
            Drain(consumer);
    }

    private void Drain(Consumer consumer)
    {
        int produced = Resample(output, buffer, buffered, out int consumed);
        int remaining = Math.Max(0, buffered - consumed);

        if (remaining > 0)
            Array.Copy(buffer, consumed, buffer, 0, remaining);

        buffered = remaining;
        consumer(output.AsSpan(0, produced));
    }
}
