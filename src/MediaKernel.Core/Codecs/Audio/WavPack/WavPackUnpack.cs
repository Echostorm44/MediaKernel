// MediaKernel - WavPack decoder: the mono decorrelation and the two value paths.
//
// A translation of wv_get_value_integer, wv_get_value_float and wv_unpack_mono from
// ffmpeg-master/libavcodec/wavpack.c. The decorrelation is where a WavPack block becomes audio:
// the entropy coder produces residuals, and these passes turn them back into samples by undoing,
// in reverse, what the encoder applied.

using System;
using System.Runtime.CompilerServices;

// LSB-first, because wavpack.c opens with `#define BITSTREAM_READER_LE`. See the note in
// WavPackEntropy.cs for why TTA's reader is reused rather than copied.
using LsbFirstBitReader = MediaKernel.Core.Codecs.Audio.Tta.TtaBitReader;

namespace MediaKernel.Core.Codecs.Audio.WavPack;

/// <summary>Which sample format a block decodes to, as the C's <c>type</c> argument.</summary>
/// <remarks>
/// Not a cosmetic distinction: <see cref="Int16Planar"/> computes the decorrelated sample with a
/// <b>32-bit</b> multiply that is allowed to wrap, and the other two with a <b>64-bit</b> one. The
/// C writes those as two separate expressions and a port that used one formula for both would be
/// wrong on one of them in exactly the cases that overflow.
/// </remarks>
public enum WavPackSampleType
{
    Int16Planar = 6,
    Int32Planar = 7,
    FloatPlanar = 8
}

/// <summary>
/// The fields a block's unpack needs beyond the entropy state.
/// </summary>
/// <remarks>
/// These come out of the block's metadata sub-blocks — the decorrelation terms and weights, the
/// int32 shift/and/or triple, the hybrid clip range and the float parameters — so gathering them
/// here is what lets the unpack be written and verified before the sub-block parser exists.
/// </remarks>
public struct WavPackUnpackState
{
    /// <summary>Entropy state, shared with <see cref="WavPackEntropy"/>.</summary>
    public WavPackEntropyState Entropy;

    /// <summary>Decorrelation passes, applied in order.</summary>
    public Decorr[] Decorr;

    /// <summary>How many of <see cref="Decorr"/> are live.</summary>
    public int Terms;

    /// <summary>Samples this block carries.</summary>
    public int Samples;

    // The int32 sub-block's parameters.
    public int ExtraBits;
    public int And;
    public int Or;
    public int Shift;
    public int PostShift;

    /// <summary>
    /// Whether the block carried an extra-bits sub-block, so the second reader has content.
    /// </summary>
    /// <remarks>
    /// Checked separately from <see cref="ExtraBits"/> being non-zero, as the C does: the int32
    /// sub-block can declare a width while the extra-bits data itself is absent or exhausted, and
    /// reading then would consume bits that are not there.
    /// </remarks>
    public bool GotExtraBits;

    public bool Hybrid;
    public int HybridMinClip;
    public int HybridMaxClip;

    /// <summary>
    /// Joint stereo: the block codes mid/side rather than left/right.
    /// </summary>
    /// <remarks>
    /// Undone at the very end of the stereo loop, after the decorrelation and after the 16-bit
    /// overflow refusal, so the passes operate on the coded pair and not the recovered one.
    /// </remarks>
    public bool Joint;

    // The float sub-block's parameters.
    public int FloatFlag;
    public int FloatShift;
    public int FloatMaxExp;
}

/// <summary>
/// WavPack's decorrelation and the conversion from residual to sample.
/// </summary>
public static class WavPackUnpack
{
    /// <summary>
    /// <c>wv_get_value_integer</c>: a decorrelated residual as an integer sample.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The <c>and</c>/<c>or</c>/<c>shift</c> triple comes from the int32 sub-block and reconstructs
    /// samples an encoder shifted down. <c>bit = (S &amp; and) | or</c> then
    /// <c>bit = ((S + bit) &lt;&lt; shift) - bit</c> is not a plain shift: the correction term is
    /// added before the shift and subtracted after, which is what preserves the low bits the
    /// encoder discarded.
    /// </para>
    /// <para>
    /// The extra-bits reader is passed separately because it is a <i>second</i> bitstream — the
    /// C keeps <c>gb</c> and <c>gb_extra_bits</c> as distinct readers over different parts of the
    /// block, and reading the extra bits from the main one would consume residual bits.
    /// </para>
    /// </remarks>
    public static int GetValueInteger(ref WavPackUnpackState s, ref LsbFirstBitReader extraBits,
                                      ref uint crc, uint sample)
    {
        if (s.ExtraBits != 0)
        {
            sample *= 1u << s.ExtraBits;

            if (s.GotExtraBits && extraBits.BitsLeft >= s.ExtraBits)
            {
                sample |= extraBits.GetBits(s.ExtraBits);
                crc = crc * 9 + (sample & 0xffff) * 3 + (sample >> 16);
            }
        }

        uint bit = (sample & (uint)s.And) | (uint)s.Or;
        bit = ((sample + bit) << s.Shift) - bit;

        if (s.Hybrid)
            bit = (uint)Math.Clamp((int)bit, s.HybridMinClip, s.HybridMaxClip);

        return (int)(bit << s.PostShift);
    }

    /// <summary>
    /// <c>wv_get_value_float</c>: a decorrelated residual as an IEEE float.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The sign, exponent and mantissa are assembled by hand into a 32-bit pattern and
    /// reinterpreted — <c>value.u = (sign &lt;&lt; 31) | (exp &lt;&lt; 23) | S</c> through a union
    /// — so this is bit manipulation and not arithmetic, and
    /// <see cref="BitConverter.Int32BitsToSingle"/> is the faithful translation of that union.
    /// </para>
    /// <para>
    /// Three of the five <c>WV_FLT_*</c> flags steer it, and they are not alternatives: an
    /// encoder may send the shifted-in bits, or say they are all ones, or say they repeat the
    /// previous value, and the conditions are chained with <c>||</c> so the order matters.
    /// </para>
    /// <para>
    /// The early return guards against a nearly-exhausted extra-bits reader using the C's own
    /// figure — <c>1 + 23 + 8 + 1</c> bits, the most one value can consume — plus FFmpeg's input
    /// padding allowance, which is why <see cref="InputBufferPaddingBits"/> exists rather than
    /// being folded away.
    /// </para>
    /// </remarks>
    public static float GetValueFloat(ref WavPackUnpackState s, ref LsbFirstBitReader extraBits,
                                      ref uint crc, int sampleIn)
    {
        int exp = s.FloatMaxExp;
        uint sign;
        int sample = sampleIn;

        if (s.GotExtraBits)
        {
            const int MaxBits = 1 + 23 + 8 + 1;
            int leftBits = extraBits.BitsLeft;

            if (leftBits + InputBufferPaddingBits < MaxBits)
                return 0.0f;
        }

        if (sample != 0)
        {
            sample = (int)(sample * (1u << s.FloatShift));
            sign = sample < 0 ? 1u : 0u;
            if (sign != 0)
                sample = (int)(0u - (uint)sample);

            if ((uint)sample >= 0x1000000u)
            {
                if (s.GotExtraBits && extraBits.GetBit1() != 0)
                    sample = (int)extraBits.GetBits(23);
                else
                    sample = 0;

                exp = 255;
            }
            else if (exp != 0)
            {
                int shift = 23 - Log2Floor((uint)sample);
                exp = s.FloatMaxExp;

                if (exp <= shift)
                    shift = --exp;

                exp -= shift;

                if (shift != 0)
                {
                    sample <<= shift;

                    if ((s.FloatFlag & (int)WavPackConstants.FltShiftOnes) != 0
                        || (s.GotExtraBits
                            && (s.FloatFlag & (int)WavPackConstants.FltShiftSame) != 0
                            && extraBits.GetBit1() != 0))
                    {
                        sample |= (1 << shift) - 1;
                    }
                    else if (s.GotExtraBits
                             && (s.FloatFlag & (int)WavPackConstants.FltShiftSent) != 0)
                    {
                        sample |= (int)extraBits.GetBits(shift);
                    }
                }
            }
            else
            {
                exp = s.FloatMaxExp;
            }

            sample &= 0x7fffff;
        }
        else
        {
            sign = 0;
            exp = 0;

            if (s.GotExtraBits && (s.FloatFlag & (int)WavPackConstants.FltZeroSent) != 0)
            {
                if (extraBits.GetBit1() != 0)
                {
                    sample = (int)extraBits.GetBits(23);
                    if (s.FloatMaxExp >= 25)
                        exp = (int)extraBits.GetBits(8);
                    sign = (uint)extraBits.GetBit1();
                }
                else
                {
                    if ((s.FloatFlag & (int)WavPackConstants.FltZeroSign) != 0)
                        sign = (uint)extraBits.GetBit1();
                }
            }
        }

        crc = crc * 27 + (uint)sample * 9 + (uint)exp * 3 + sign;

        uint bits = (sign << 31) | ((uint)exp << 23) | (uint)sample;
        return BitConverter.UInt32BitsToSingle(bits);
    }

    /// <summary>
    /// <c>AV_INPUT_BUFFER_PADDING_SIZE</c> in bits, which is how the C uses it here.
    /// </summary>
    /// <remarks>
    /// 64 bytes in FFmpeg, and the float path adds <c>8 *</c> it to the bits remaining before
    /// deciding the reader is exhausted. That allowance exists because FFmpeg guarantees padding
    /// past the end of every input buffer, so a reader may legitimately be past the declared end
    /// and still returning real zeroes. Carried rather than simplified away, because dropping it
    /// makes the guard fire early and silently return 0.0 for valid samples.
    /// </remarks>
    public const int InputBufferPaddingBits = 8 * 64;

    /// <summary>
    /// <c>wv_unpack_mono</c>: one block of one channel, residuals through the decorrelation.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The passes are applied in order and each one's output feeds the next, which is why
    /// <c>decorr->samplesA[j] = T = S</c> assigns to both: the stored history and the value the
    /// next pass sees are the same thing.
    /// </para>
    /// <para>
    /// <b>Terms above 8 look two samples back and the others look <c>pos</c> back.</b> For
    /// <c>t &gt; 8</c> the predictor is <c>2*A[0] - A[1]</c> or <c>(3*A[0] - A[1]) &gt;&gt; 1</c>
    /// by the term's low bit, computed in <b>unsigned</b> and shifted as a signed int — and
    /// <c>A[1]</c> is then replaced by <c>A[0]</c>, so the pair walks forward. For
    /// <c>t &lt;= 8</c> the history is a rotating window of eight and <c>j = (pos + t) &amp; 7</c>.
    /// </para>
    /// <para>
    /// <b>The weight update here is not <c>UPDATE_WEIGHT_CLIP</c>.</b> It is
    /// <c>weightA -= ((((T ^ A) &gt;&gt; 30) &amp; 2) - 1) * delta</c>, which reads bit 30 of the
    /// XOR to get ±1 and applies no clip at all. The macro exists and this path deliberately does
    /// not use it, so a port that reached for the obvious shared helper would clamp where the C
    /// does not.
    /// </para>
    /// <para>
    /// A short block — the bitstream running out before <c>samples</c> values — zero-fills the
    /// remainder rather than leaving it, which is what stops a truncated block playing whatever
    /// the buffer held before.
    /// </para>
    /// </remarks>
    public static void UnpackMono(ref WavPackUnpackState s, ref LsbFirstBitReader reader,
                                  ref LsbFirstBitReader extraBits,
                                  Span<short> destination16, Span<int> destination32,
                                  Span<float> destinationFloat, WavPackSampleType type)
    {
        int count = 0;
        int pos = 0;
        uint crc = 0xFFFFFFFF;
        uint crcExtraBits = 0xFFFFFFFF;

        s.Entropy.One = 0;
        s.Entropy.Zero = 0;
        s.Entropy.Zeroes = 0;

        bool last;
        int sample = 0;

        do
        {
            int residual = WavPackEntropy.GetValue(ref s.Entropy, ref reader, 0, out last);
            sample = 0;

            if (last)
                break;

            for (int i = 0; i < s.Terms; i++)
            {
                ref Decorr decorr = ref s.Decorr[i];
                int t = decorr.Value;
                int predictor;
                int j;

                if (t > 8)
                {
                    predictor = (t & 1) != 0
                        ? (int)(2u * (uint)decorr.SamplesA[0] - (uint)decorr.SamplesA[1])
                        : (int)(3u * (uint)decorr.SamplesA[0] - (uint)decorr.SamplesA[1]) >> 1;

                    decorr.SamplesA[1] = decorr.SamplesA[0];
                    j = 0;
                }
                else
                {
                    predictor = decorr.SamplesA[pos];
                    j = (pos + t) & 7;
                }

                sample = Predict(residual, decorr.WeightA, predictor, type);

                if (predictor != 0 && residual != 0)
                {
                    // Bit 30 of the XOR, giving ±1. NOT UpdateWeightClip, and not clipped.
                    decorr.WeightA -= ((((residual ^ predictor) >> 30) & 2) - 1) * decorr.Delta;
                }

                decorr.SamplesA[j] = residual = sample;
            }

            pos = (pos + 1) & 7;
            crc = crc * 3 + (uint)sample;

            switch (type)
            {
                case WavPackSampleType.FloatPlanar:
                    destinationFloat[count] =
                        GetValueFloat(ref s, ref extraBits, ref crcExtraBits, sample);
                    break;

                case WavPackSampleType.Int32Planar:
                    destination32[count] =
                        GetValueInteger(ref s, ref extraBits, ref crcExtraBits, (uint)sample);
                    break;

                default:
                    destination16[count] = (short)
                        GetValueInteger(ref s, ref extraBits, ref crcExtraBits, (uint)sample);
                    break;
            }

            count++;
        }
        while (!last && count < s.Samples);

        // A truncated block is zero-filled rather than left holding whatever was in the buffer.
        if (last && count < s.Samples)
        {
            switch (type)
            {
                case WavPackSampleType.FloatPlanar:
                    destinationFloat[count..s.Samples].Clear();
                    break;
                case WavPackSampleType.Int32Planar:
                    destination32[count..s.Samples].Clear();
                    break;
                default:
                    destination16[count..s.Samples].Clear();
                    break;
            }
        }
    }

    /// <summary>
    /// <c>wv_unpack_stereo</c>: one block of two channels, residuals through the decorrelation.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two values are read per output frame, channel 0 then channel 1, each with its own
    /// end-of-stream check — and they cannot be read in one call, because
    /// <c>wv_get_value</c> carries adaptation between calls.
    /// </para>
    /// <para>
    /// <b>Both weight-update forms appear here, chosen by the term sign.</b> Positive terms use
    /// the same unclipped bit-30 form mono does; <c>t == -1</c> and the <c>-2</c>/<c>-3</c> branch
    /// use <see cref="WavPackMedianMath.UpdateWeightClip"/>, which clamps to ±1024. A port that
    /// homogenised them — in either direction — would be wrong on two thirds of the branches, and
    /// the two forms sit a dozen lines apart in the C.
    /// </para>
    /// <para>
    /// <b>The negative terms are cross-channel and sequential.</b> At <c>t == -1</c> the left
    /// channel is decorrelated first and the right is then predicted from the <i>just-computed</i>
    /// left rather than from history. At <c>-2</c> and <c>-3</c> it runs the other way round, and
    /// <c>-3</c> additionally swaps the predictor with <c>samplesA[0]</c> before the left uses it.
    /// Order is the algorithm in all three.
    /// </para>
    /// <para>
    /// <b>16-bit output carries a refusal the wider formats do not.</b> If the two channel
    /// magnitudes together exceed <c>1 &lt;&lt; 19</c> the block is rejected as invalid rather
    /// than clamped — computed in 64 bits, because the sum of two <see cref="int"/> magnitudes can
    /// overflow 32.
    /// </para>
    /// <para>
    /// <b>Joint stereo is undone last</b>, after the refusal, and the expression order is
    /// load-bearing: <c>L += (R -= L &gt;&gt; 1)</c> recovers the right channel from the
    /// <i>original</i> left, then adds the new right to the left. Two statements in the other
    /// order halve the stereo image silently.
    /// </para>
    /// </remarks>
    /// <returns><c>true</c> when the block decoded, <c>false</c> when it was refused.</returns>
    public static bool UnpackStereo(ref WavPackUnpackState s, ref LsbFirstBitReader reader,
                                    ref LsbFirstBitReader extraBits,
                                    Span<short> left16, Span<short> right16,
                                    Span<int> left32, Span<int> right32,
                                    Span<float> leftFloat, Span<float> rightFloat,
                                    WavPackSampleType type)
    {
        int count = 0;
        int pos = 0;
        uint crc = 0xFFFFFFFF;
        uint crcExtraBits = 0xFFFFFFFF;

        s.Entropy.One = 0;
        s.Entropy.Zero = 0;
        s.Entropy.Zeroes = 0;

        bool last;

        do
        {
            int l = WavPackEntropy.GetValue(ref s.Entropy, ref reader, 0, out last);
            if (last)
                break;

            int r = WavPackEntropy.GetValue(ref s.Entropy, ref reader, 1, out last);
            if (last)
                break;

            for (int i = 0; i < s.Terms; i++)
            {
                ref Decorr decorr = ref s.Decorr[i];
                int t = decorr.Value;
                int l2, r2;

                if (t > 0)
                {
                    int a, b, j;

                    if (t > 8)
                    {
                        if ((t & 1) != 0)
                        {
                            a = (int)(2u * (uint)decorr.SamplesA[0] - (uint)decorr.SamplesA[1]);
                            b = (int)(2u * (uint)decorr.SamplesB[0] - (uint)decorr.SamplesB[1]);
                        }
                        else
                        {
                            a = (int)(3u * (uint)decorr.SamplesA[0]
                                       - (uint)decorr.SamplesA[1]) >> 1;
                            b = (int)(3u * (uint)decorr.SamplesB[0]
                                       - (uint)decorr.SamplesB[1]) >> 1;
                        }

                        decorr.SamplesA[1] = decorr.SamplesA[0];
                        decorr.SamplesB[1] = decorr.SamplesB[0];
                        j = 0;
                    }
                    else
                    {
                        a = decorr.SamplesA[pos];
                        b = decorr.SamplesB[pos];
                        j = (pos + t) & 7;
                    }

                    l2 = Predict(l, decorr.WeightA, a, type);
                    r2 = Predict(r, decorr.WeightB, b, type);

                    // The UNCLIPPED form, as mono uses. The negative branches below clip.
                    if (a != 0 && l != 0)
                        decorr.WeightA -= ((((l ^ a) >> 30) & 2) - 1) * decorr.Delta;
                    if (b != 0 && r != 0)
                        decorr.WeightB -= ((((r ^ b) >> 30) & 2) - 1) * decorr.Delta;

                    decorr.SamplesA[j] = l = l2;
                    decorr.SamplesB[j] = r = r2;
                }
                else if (t == -1)
                {
                    // Left from its own history, then right from the JUST-COMPUTED left.
                    l2 = Predict(l, decorr.WeightA, decorr.SamplesA[0], type);
                    WavPackMedianMath.UpdateWeightClip(ref decorr.WeightA, decorr.Delta,
                                                       decorr.SamplesA[0], l);
                    l = l2;

                    r2 = Predict(r, decorr.WeightB, l2, type);
                    WavPackMedianMath.UpdateWeightClip(ref decorr.WeightB, decorr.Delta, l2, r);
                    r = r2;
                    decorr.SamplesA[0] = r;
                }
                else
                {
                    // t == -2 or -3: right first, then left from the right.
                    r2 = Predict(r, decorr.WeightB, decorr.SamplesB[0], type);
                    WavPackMedianMath.UpdateWeightClip(ref decorr.WeightB, decorr.Delta,
                                                       decorr.SamplesB[0], r);
                    r = r2;

                    if (t == -3)
                    {
                        // The swap: the left channel predicts from the PREVIOUS samplesA[0],
                        // which is replaced by the new right in the same breath.
                        r2 = decorr.SamplesA[0];
                        decorr.SamplesA[0] = r;
                    }

                    l2 = Predict(l, decorr.WeightA, r2, type);
                    WavPackMedianMath.UpdateWeightClip(ref decorr.WeightA, decorr.Delta, r2, l);
                    l = l2;
                    decorr.SamplesB[0] = l;
                }
            }

            // 16-bit only, and a refusal rather than a clamp. In 64 bits, because the sum of two
            // int magnitudes overflows 32.
            if (type == WavPackSampleType.Int16Planar
                && Math.Abs((long)l) + Math.Abs((long)r) > (1 << 19))
            {
                return false;
            }

            pos = (pos + 1) & 7;

            // Order is load-bearing: the right channel is recovered from the ORIGINAL left, then
            // added to it. Two statements in the other order halve the stereo image silently.
            if (s.Joint)
            {
                r = (int)((uint)r - (uint)(l >> 1));
                l = (int)((uint)l + (uint)r);
            }

            crc = (crc * 3 + (uint)l) * 3 + (uint)r;

            switch (type)
            {
                case WavPackSampleType.FloatPlanar:
                    leftFloat[count] = GetValueFloat(ref s, ref extraBits, ref crcExtraBits, l);
                    rightFloat[count] = GetValueFloat(ref s, ref extraBits, ref crcExtraBits, r);
                    break;

                case WavPackSampleType.Int32Planar:
                    left32[count] = GetValueInteger(ref s, ref extraBits, ref crcExtraBits,
                                                    (uint)l);
                    right32[count] = GetValueInteger(ref s, ref extraBits, ref crcExtraBits,
                                                     (uint)r);
                    break;

                default:
                    left16[count] = (short)GetValueInteger(ref s, ref extraBits,
                                                           ref crcExtraBits, (uint)l);
                    right16[count] = (short)GetValueInteger(ref s, ref extraBits,
                                                            ref crcExtraBits, (uint)r);
                    break;
            }

            count++;
        }
        while (!last && count < s.Samples);

        if (last && count < s.Samples)
        {
            switch (type)
            {
                case WavPackSampleType.FloatPlanar:
                    leftFloat[count..s.Samples].Clear();
                    rightFloat[count..s.Samples].Clear();
                    break;
                case WavPackSampleType.Int32Planar:
                    left32[count..s.Samples].Clear();
                    right32[count..s.Samples].Clear();
                    break;
                default:
                    left16[count..s.Samples].Clear();
                    right16[count..s.Samples].Clear();
                    break;
            }
        }

        return true;
    }

    /// <summary>
    /// The decorrelation step, whose arithmetic width depends on the output format.
    /// </summary>
    /// <remarks>
    /// Extracted because the stereo path writes it <b>eight</b> times in the C and getting one of
    /// them wrong would be invisible: 16-bit multiplies in 32 bits and is allowed to wrap, the
    /// wider formats widen to 64 first. The addition truncates to 32 bits either way, so adding
    /// before or after the narrowing gives the same bits — but the <i>multiply</i> does not.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Predict(int residual, int weight, int predictor, WavPackSampleType type) =>
        type != WavPackSampleType.Int16Planar
            ? residual + (int)((weight * (long)predictor + 512) >> 10)
            : residual + (int)(uint)((int)((uint)weight * (uint)predictor + 512) >> 10);

    /// <summary><c>av_log2</c>: the index of the highest set bit, and 0 for zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Log2Floor(uint value) =>
        value == 0 ? 0 : 31 - System.Numerics.BitOperations.LeadingZeroCount(value);
}
