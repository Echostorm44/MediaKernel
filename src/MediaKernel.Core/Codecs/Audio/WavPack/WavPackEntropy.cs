// MediaKernel - WavPack decoder: the entropy coder.
//
// A translation of get_tail, update_error_limit and wv_get_value from
// ffmpeg-master/libavcodec/wavpack.c. This is the part that turns bits into residuals, and it is
// adaptive: every value read moves the medians that decide how the next one is coded, so a single
// wrong update desynchronises the rest of the block rather than corrupting one sample.

using System;

// The bit reader WavPack needs is LSB-first, because wavpack.c opens with
// `#define BITSTREAM_READER_LE`. TTA's reader is exactly that - tta.c carries the same define -
// so it is REUSED under a clearer local name rather than copied. A second forty-line reader is
// precisely the duplication this codebase keeps paying for, and the alias costs nothing. The
// name itself is a documentation debt, recorded in the plan: the type belongs under a shared
// name, and moving a public type is a breaking change for a later release.
using LsbFirstBitReader = MediaKernel.Core.Codecs.Audio.Tta.TtaBitReader;

namespace MediaKernel.Core.Codecs.Audio.WavPack;

/// <summary>
/// The adaptive state one block's entropy decoding needs.
/// </summary>
/// <remarks>
/// These are the fields of <c>WavpackFrameContext</c> that <c>wv_get_value</c> reads and writes,
/// gathered rather than scattered: the three of them that persist across calls — <c>zero</c>,
/// <c>one</c> and <c>zeroes</c> — are what make the coder stateful, and a port that kept them as
/// locals would decode the first value correctly and nothing after it.
/// </remarks>
public struct WavPackEntropyState
{
    /// <summary>
    /// The two channels' medians and bitrate state, as the C's <c>ch[2]</c>.
    /// </summary>
    /// <remarks>
    /// An inline array of two rather than two named fields, which is both more faithful to the C
    /// and the only shape that works: a struct member cannot return a <c>ref</c> to another of
    /// its own fields, so a <c>Channel(int)</c> accessor over two fields does not compile. The
    /// array indexes the way the C does and the entropy coder needs that, because it reads BOTH
    /// channels' medians while decoding one.
    /// </remarks>
    public WavPackChannelPair Channels;

    /// <summary>Whether the next value is known to be zero, from the previous value's low bit.</summary>
    public int Zero;

    /// <summary>Whether the previous value was one.</summary>
    public int One;

    /// <summary>A run of zeroes still to be handed out.</summary>
    public int Zeroes;

    /// <summary>Whether this block is hybrid (lossy) coded.</summary>
    public bool Hybrid;

    /// <summary>Whether the hybrid mode is bitrate- rather than noise-shaped.</summary>
    public bool HybridBitrate;

    /// <summary>Whether the block carries two channels, the C's <c>stereo_in</c>.</summary>
    public bool StereoIn;

}

/// <summary>Two <see cref="WvChannel"/>, inline — the C's <c>WvChannel ch[2]</c>.</summary>
[System.Runtime.CompilerServices.InlineArray(2)]
public struct WavPackChannelPair
{
    private WvChannel element;
}

/// <summary>
/// WavPack's adaptive entropy coder.
/// </summary>
public static class WavPackEntropy
{
    /// <summary><c>LEVEL_DECAY(a)</c>: <c>((a) + 0x80) &gt;&gt; 8</c>.</summary>
    /// <remarks>
    /// A rounding shift, not a plain one. Kept as a method with the macro's name so the mapping
    /// back to the C stays findable.
    /// </remarks>
    public static int LevelDecay(int a) => (a + 0x80) >> 8;

    /// <summary>
    /// <c>get_tail</c>: the low bits of a value, with the shortest codes given to the middle.
    /// </summary>
    /// <remarks>
    /// Not a plain fixed-width read. <c>p</c> bits are taken, and when the result reaches a
    /// threshold <c>e</c> one more bit is read and the value re-expanded — so the range is covered
    /// by codes of two lengths with the shorter ones in the low part. <c>e</c> is computed with a
    /// <c>1LL</c> shift in the C, which matters when <c>k</c> is large enough that
    /// <c>1 &lt;&lt; (p + 1)</c> would overflow a 32-bit int.
    /// </remarks>
    public static uint GetTail(ref LsbFirstBitReader reader, uint k)
    {
        if (k < 1)
            return 0;

        int p = Log2Floor(k);
        long e = (1L << (p + 1)) - k - 1;
        long res = reader.GetBits(p);

        if (res >= e)
            res = res * 2 - e + reader.GetBit1();

        return (uint)res;
    }

    /// <summary>
    /// <c>update_error_limit</c>: the hybrid mode's allowance for this sample.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only hybrid (lossy) blocks reach this. The accumulator overflow check is the C's own and is
    /// a refusal rather than a wrap: <c>bitrate_acc &gt; UINT_MAX - bitrate_delta</c> returns
    /// invalid data, because a wrapped accumulator would quietly widen the error limit and the
    /// block would decode to something plausible and wrong.
    /// </para>
    /// <para>
    /// The stereo balance branch redistributes the two channels' bitrates and is not symmetric:
    /// when the balance exceeds one channel's share the other takes double and the first takes
    /// none, which is a clamp and not a scale.
    /// </para>
    /// </remarks>
    public static bool UpdateErrorLimit(ref WavPackEntropyState s)
    {
        Span<int> br = stackalloc int[2];
        Span<int> sl = stackalloc int[2];

        int channels = s.StereoIn ? 2 : 1;

        for (int i = 0; i < channels; i++)
        {
            ref WvChannel c = ref s.Channels[i];

            if (c.BitrateAcc > uint.MaxValue - c.BitrateDelta)
                return false;

            c.BitrateAcc += c.BitrateDelta;
            br[i] = (int)(c.BitrateAcc >> 16);
            sl[i] = LevelDecay(c.SlowLevel);
        }

        if (s.StereoIn && s.HybridBitrate)
        {
            int balance = (sl[1] - sl[0] + br[1] + 1) >> 1;

            if (balance > br[0])
            {
                br[1] = br[0] * 2;
                br[0] = 0;
            }
            else if (-balance > br[0])
            {
                br[0] *= 2;
                br[1] = 0;
            }
            else
            {
                br[1] = br[0] + balance;
                br[0] = br[0] - balance;
            }
        }

        for (int i = 0; i < channels; i++)
        {
            ref WvChannel c = ref s.Channels[i];

            if (s.HybridBitrate)
            {
                c.ErrorLimit = sl[i] - br[i] > -0x100
                    ? WavPackData.Exp2Of((short)(sl[i] - br[i] + 0x100))
                    : 0;
            }
            else
            {
                c.ErrorLimit = WavPackData.Exp2Of((short)br[i]);
            }
        }

        return true;
    }

    /// <summary>
    /// <c>wv_get_value</c>: one residual, and the median updates it causes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The shape is three stages. First a run of zeroes may be in progress or may be started,
    /// which is only possible when <b>both</b> channels' first medians are below two and neither
    /// the <c>zero</c> nor the <c>one</c> flag is set — the condition reads both channels even
    /// when decoding one, which is why they live in a shared state rather than per channel.
    /// Starting a run <b>clears both channels' medians to zero</b>, not just this channel's.
    /// </para>
    /// <para>
    /// Then a unary-ish magnitude <c>t</c>, with 16 as an escape into a second unary value, and
    /// the <c>one</c>/<c>zero</c> flags carried out of its low bit — so consecutive values are
    /// coupled and a port that treated them independently would desynchronise after the first
    /// odd value.
    /// </para>
    /// <para>
    /// Then <c>base</c> and <c>add</c> from the medians, with a different median update for each
    /// of the four cases of <c>t</c>, and either a tail read or, in hybrid mode, a binary search
    /// bounded by the error limit. The sign is a single bit at the end and the return is
    /// <c>~ret</c> rather than <c>-ret</c> for a negative — one's complement, which differs from
    /// negation by one and is the sort of thing that makes a decode almost right.
    /// </para>
    /// <para>
    /// <paramref name="last"/> is the C's <c>*last</c>: set when the bitstream ran out, which is
    /// a normal end-of-block condition and not an error to throw on.
    /// </para>
    /// </remarks>
    public static int GetValue(ref WavPackEntropyState s, ref LsbFirstBitReader reader,
                               int channel, out bool last)
    {
        last = false;
        int t;

        // Both channels' medians, as the C reads them, even when decoding mono.
        if ((uint)s.Channels[0].Median[0] < 2u && (uint)s.Channels[1].Median[0] < 2u
            && s.Zero == 0 && s.One == 0)
        {
            if (s.Zeroes != 0)
            {
                s.Zeroes--;
                if (s.Zeroes != 0)
                {
                    ref WvChannel cc = ref s.Channels[channel];
                    cc.SlowLevel -= LevelDecay(cc.SlowLevel);
                    return 0;
                }
            }
            else
            {
                t = (int)reader.GetUnary(33);
                if (t >= 2)
                {
                    if (t >= 32 || reader.BitsLeft < t - 1)
                        return Fail(out last);
                    t = (int)reader.GetBits(t - 1) | (1 << (t - 1));
                }
                else
                {
                    if (reader.BitsLeft < 0)
                        return Fail(out last);
                }

                s.Zeroes = t;
                if (s.Zeroes != 0)
                {
                    // BOTH channels' medians, not just this one's.
                    for (int n = 0; n < 3; n++)
                    {
                        s.Channels[0].Median[n] = 0;
                        s.Channels[1].Median[n] = 0;
                    }

                    ref WvChannel cc = ref s.Channels[channel];
                    cc.SlowLevel -= LevelDecay(cc.SlowLevel);
                    return 0;
                }
            }
        }

        if (s.Zero != 0)
        {
            t = 0;
            s.Zero = 0;
        }
        else
        {
            t = (int)reader.GetUnary(33);
            if (reader.BitsLeft < 0)
                return Fail(out last);

            if (t == 16)
            {
                int t2 = (int)reader.GetUnary(33);
                if (t2 < 2)
                {
                    if (reader.BitsLeft < 0)
                        return Fail(out last);
                    t += t2;
                }
                else
                {
                    if (t2 >= 32 || reader.BitsLeft < t2 - 1)
                        return Fail(out last);
                    t += (int)reader.GetBits(t2 - 1) | (1 << (t2 - 1));
                }
            }

            // The two branches differ by the +1 only; both take `one` from the low bit first.
            if (s.One != 0)
            {
                s.One = t & 1;
                t = (t >> 1) + 1;
            }
            else
            {
                s.One = t & 1;
                t >>= 1;
            }

            s.Zero = s.One != 0 ? 0 : 1;
        }

        // Hybrid mode updates its allowance once per sample pair, on channel 0 only.
        if (s.Hybrid && channel == 0)
        {
            if (!UpdateErrorLimit(ref s))
                return Fail(out last);
        }

        ref WvChannel c = ref s.Channels[channel];
        int basis, add;

        if (t == 0)
        {
            basis = 0;
            add = WavPackMedianMath.GetMed(ref c, 0) - 1;
            WavPackMedianMath.DecMed(ref c, 0);
        }
        else if (t == 1)
        {
            basis = WavPackMedianMath.GetMed(ref c, 0);
            add = WavPackMedianMath.GetMed(ref c, 1) - 1;
            WavPackMedianMath.IncMed(ref c, 0);
            WavPackMedianMath.DecMed(ref c, 1);
        }
        else if (t == 2)
        {
            basis = WavPackMedianMath.GetMed(ref c, 0) + WavPackMedianMath.GetMed(ref c, 1);
            add = WavPackMedianMath.GetMed(ref c, 2) - 1;
            WavPackMedianMath.IncMed(ref c, 0);
            WavPackMedianMath.IncMed(ref c, 1);
            WavPackMedianMath.DecMed(ref c, 2);
        }
        else
        {
            // (t - 2U) is unsigned in the C, so a t of 1 or 0 cannot reach here and the
            // multiplication cannot be negative.
            basis = WavPackMedianMath.GetMed(ref c, 0) + WavPackMedianMath.GetMed(ref c, 1)
                  + (int)(WavPackMedianMath.GetMed(ref c, 2) * (uint)(t - 2));
            add = WavPackMedianMath.GetMed(ref c, 2) - 1;
            WavPackMedianMath.IncMed(ref c, 0);
            WavPackMedianMath.IncMed(ref c, 1);
            WavPackMedianMath.IncMed(ref c, 2);
        }

        int ret;

        if (c.ErrorLimit == 0)
        {
            ret = basis + (int)GetTail(ref reader, (uint)add);
            if (reader.BitsLeft <= 0)
                return Fail(out last);
        }
        else
        {
            // A binary search over the remaining range, one bit per step, stopping once the
            // interval is inside the error limit. This is where hybrid mode spends fewer bits.
            int mid = (int)(((uint)basis * 2u + (uint)add + 1) >> 1);

            while (add > c.ErrorLimit)
            {
                if (reader.BitsLeft <= 0)
                    return Fail(out last);

                if (reader.GetBit1() != 0)
                {
                    add -= mid - basis;
                    basis = mid;
                }
                else
                {
                    add = mid - basis - 1;
                }

                mid = (int)(((uint)basis * 2u + (uint)add + 1) >> 1);
            }

            ret = mid;
        }

        int sign = reader.GetBit1();

        if (s.HybridBitrate)
            c.SlowLevel += WavPackData.Log2Of((uint)ret) - LevelDecay(c.SlowLevel);

        // ONE'S COMPLEMENT, not negation: ~ret is -ret - 1, and the difference of one is exactly
        // the kind of error that makes a decode almost right.
        return sign != 0 ? ~ret : ret;
    }

    private static int Fail(out bool last)
    {
        last = true;
        return 0;
    }

    /// <summary><c>av_log2</c>: the index of the highest set bit, and 0 for zero.</summary>
    private static int Log2Floor(uint value) =>
        value == 0 ? 0 : 31 - System.Numerics.BitOperations.LeadingZeroCount(value);
}
