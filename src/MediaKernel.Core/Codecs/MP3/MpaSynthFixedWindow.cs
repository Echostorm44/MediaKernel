// The hand-translated half of the fixed-point MPEG audio synthesis filterbank, from
// ffmpeg-master/libavcodec/mpegaudiodsp_template.c compiled with USE_FLOATS undefined.
//
// Separate from MpaSynthFixed.cs because that file is GENERATED - dct32 is 86 macro calls whose
// `1<<s` scaling cannot be folded into the constants, so expanding it by hand is the mistake the
// "macro around table values" lesson describes. This half is short enough to translate directly
// and has no macro expansion in it, so it is written rather than generated.

using System;
using System.Runtime.CompilerServices;

namespace MediaKernel.Core.Codecs.MP3;

internal static partial class MpaSynthFixed
{
    /// <summary>
    /// <c>round_sample</c>: shift the accumulator down, <b>keeping the remainder</b>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The mask is error feedback, not a tidy-up.</b> The C does
    /// <c>*sum &amp;= (1 &lt;&lt; OUT_SHIFT) - 1</c> after taking the high bits, so the bits that
    /// did not fit are carried into the next sample through <c>dither_state</c>. Dropping them
    /// and starting from zero loses resolution on every output and raises the noise floor - and
    /// it would pass any comparison that allowed a tolerance, which is why the gate for this
    /// compares exactly.
    /// </para>
    /// <para>
    /// The result is clamped to signed 16-bit, which is the format's output width - hence
    /// <see cref="OutShift"/> using 15 rather than 16, one bit being the sign.
    /// </para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static short RoundSample(ref long sum)
    {
        int value = (int)(sum >> OutShift);
        sum &= (1L << OutShift) - 1;

        return (short)Math.Clamp(value, short.MinValue, short.MaxValue);
    }

    /// <summary>
    /// <c>ff_mpadsp_apply_window_fixed</c>: windowed accumulation, thirty-two samples out.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The accumulator is <see cref="long"/> because each term is a full 32x32 product: the
    /// window is Q16 and the subband samples Q23, which is what makes <see cref="OutShift"/> 24.
    /// </para>
    /// <para>
    /// Two outputs come out of each iteration of the middle loop, from opposite ends of the
    /// frame, so the synthesis buffer is read once for both. <c>sum2</c> is <b>added into</b>
    /// <c>sum</c> rather than rounded on its own, because the second output is built from what
    /// the first left behind - which only works because <see cref="RoundSample"/> keeps that
    /// remainder.
    /// </para>
    /// </remarks>
    public static void ApplyWindow(int[] synthBuf, int offset, int[] window,
                                   Span<short> samples, int increment, ref int ditherState)
    {
        // Copy the current 32 entries past the end so the stride-64 reads below can wrap without
        // a bounds test in the inner loop.
        Array.Copy(synthBuf, offset, synthBuf, offset + 512, 32);

        int at = 0;
        int at2 = 31 * increment;
        int w = 0;
        int w2 = 31;

        long sum = ditherState;

        for (int t = 0; t < 8; t++)
            sum += (long)window[w + t * 64] * synthBuf[offset + 16 + t * 64];

        for (int t = 0; t < 8; t++)
            sum -= (long)window[w + 32 + t * 64] * synthBuf[offset + 48 + t * 64];

        samples[at] = RoundSample(ref sum);
        at += increment;
        w++;

        for (int j = 1; j < 16; j++)
        {
            long sum2 = 0;

            for (int t = 0; t < 8; t++)
            {
                long tmp = synthBuf[offset + 16 + j + t * 64];
                sum += (long)window[w + t * 64] * tmp;
                sum2 -= (long)window[w2 + t * 64] * tmp;
            }

            for (int t = 0; t < 8; t++)
            {
                long tmp = synthBuf[offset + 48 - j + t * 64];
                sum -= (long)window[w + 32 + t * 64] * tmp;
                sum2 -= (long)window[w2 + 32 + t * 64] * tmp;
            }

            samples[at] = RoundSample(ref sum);
            at += increment;

            sum += sum2;
            samples[at2] = RoundSample(ref sum);
            at2 -= increment;

            w++;
            w2--;
        }

        for (int t = 0; t < 8; t++)
            sum -= (long)window[w + 32 + t * 64] * synthBuf[offset + 32 + t * 64];

        samples[at] = RoundSample(ref sum);

        // Whatever is left over starts the next call.
        ditherState = (int)sum;
    }

    /// <summary>
    /// <c>ff_mpa_synth_filter_fixed</c>: DCT into the circular buffer, then window out of it.
    /// </summary>
    /// <remarks>
    /// The offset walks <i>backwards</i> in steps of 32 through 512 entries, which is what gives
    /// the filter its sixteen-block memory. It belongs to the caller so one buffer serves one
    /// channel, and a stereo decoder needs two.
    /// </remarks>
    public static void SynthFilter(int[] synthBuf, ref int offset, int[] window,
                                   ref int ditherState, Span<short> samples, int increment,
                                   ReadOnlySpan<int> subbandSamples)
    {
        Dct32(synthBuf.AsSpan(offset, 32), subbandSamples);
        ApplyWindow(synthBuf, offset, window, samples, increment, ref ditherState);

        offset = (offset - 32) & 511;
    }
}
