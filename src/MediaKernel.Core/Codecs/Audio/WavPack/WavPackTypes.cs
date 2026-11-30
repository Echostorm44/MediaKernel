// MediaKernel - WavPack decoder: the data layout and the two helper curves.
//
// A translation of ffmpeg-master/libavcodec/wavpack.h and wavpackdata.c. The structs come first
// and before any algorithm, which is this project's porting rule: in WavPack the decorrelation
// state IS the algorithm, and a port that invented its own shape would spend the rest of its life
// rediscovering this one.

using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace MediaKernel.Core.Codecs.Audio.WavPack;

/// <summary>
/// The constants from <c>wavpack.h</c>.
/// </summary>
public static class WavPackConstants
{
    /// <summary>Decorrelation passes a stream may carry.</summary>
    public const int MaxTerms = 16;

    /// <summary>Samples one pass looks back — <b>not</b> the same as <see cref="MaxTerms"/>.</summary>
    /// <remarks>
    /// Eight, not sixteen. The two constants differ by a factor of two and mean different things:
    /// a stream may carry up to sixteen decorrelation PASSES, and each pass looks back at most
    /// eight SAMPLES. Sizing the history by the pass limit wastes memory; sizing the pass array by
    /// the sample limit silently drops half a stream's passes.
    /// </remarks>
    public const int MaxTerm = 8;

    public const int HeaderSize = 32;

    public const uint Mono = 0x00000004;
    public const uint JointStereo = 0x00000010;
    public const uint CrossDecorr = 0x00000020;
    public const uint FloatData = 0x00000080;
    public const uint Int32Data = 0x00000100;
    public const uint FalseStereo = 0x40000000;
    public const uint DsdData = 0x80000000;

    public const uint HybridMode = 0x00000008;
    public const uint HybridShape = 0x00000008;
    public const uint HybridBitrate = 0x00000200;
    public const uint HybridBalance = 0x00000400;
    public const uint InitialBlock = 0x00000800;
    public const uint FinalBlock = 0x00001000;

    /// <summary>
    /// Mono audio, which is either a mono stream or a stereo one whose channels are identical.
    /// </summary>
    /// <remarks>
    /// <c>WV_MONO_DATA</c> is the OR of two different situations and the decoder treats them the
    /// same: <c>WV_MONO</c> is a one-channel stream, <c>WV_FALSE_STEREO</c> a two-channel stream
    /// the encoder found to be dual mono. Testing only the first decodes a false-stereo block as
    /// if it carried two independent channels.
    /// </remarks>
    public const uint MonoData = Mono | FalseStereo;

    public const uint SingleBlock = InitialBlock | FinalBlock;

    public const uint FltShiftOnes = 0x01;
    public const uint FltShiftSame = 0x02;
    public const uint FltShiftSent = 0x04;
    public const uint FltZeroSent = 0x08;
    public const uint FltZeroSign = 0x10;

    public const int MaxChannels = 1 << 12;
    public const int MaxSamples = 150000;

    /// <summary>
    /// The sixteen sample rates a block header can name.
    /// </summary>
    /// <remarks>
    /// The decoder's copy ends in <b>0</b> where the demuxer's (<c>wvdec.c</c>) ends in −1. The
    /// same table with two different sentinels, in two files of the same codebase — so a single
    /// shared constant here would be wrong for one of them.
    /// </remarks>
    public static ReadOnlySpan<int> Rates =>
    [
         6000,  8000,  9600, 11025, 12000, 16000,  22050, 24000,
        32000, 44100, 48000, 64000, 88200, 96000, 192000,     0
    ];
}

/// <summary>Eight ints, inline — the C's <c>int samplesA[MAX_TERM]</c>.</summary>
/// <remarks>
/// An inline array rather than a heap one, which the translation patterns record as the form for a
/// fixed C array inside a struct: a <c>Decorr[16]</c> then holds its history inline as the C's
/// does, instead of sixteen pairs of separately allocated arrays on a per-frame path.
/// </remarks>
[InlineArray(WavPackConstants.MaxTerm)]
public struct WavPackTermHistory
{
    private int element;
}

/// <summary>Three ints, inline — the C's <c>int median[3]</c>.</summary>
[InlineArray(3)]
public struct WavPackMedians
{
    private int element;
}

/// <summary>
/// One decorrelation pass: its term, its weights, and the sample history both channels need.
/// </summary>
/// <remarks>
/// Fields in the C's declared order, which is the porting rule and not a preference — the order is
/// how the structure is read back when comparing against the C under a debugger.
/// </remarks>
public struct Decorr
{
    public int Delta;
    public int Value;
    public int WeightA;
    public int WeightB;

    /// <summary>Sample history for channel A, <c>MAX_TERM</c> deep.</summary>
    public WavPackTermHistory SamplesA;

    /// <summary>Sample history for channel B.</summary>
    public WavPackTermHistory SamplesB;

    public int SumA;
    public int SumB;
}

/// <summary>
/// Per-channel entropy state: the three medians and the hybrid-mode bitrate accumulators.
/// </summary>
public struct WvChannel
{
    /// <summary>The three medians the entropy coder adapts.</summary>
    public WavPackMedians Median;

    public int SlowLevel;
    public int ErrorLimit;
    public uint BitrateAcc;
    public uint BitrateDelta;
}

/// <summary>Metadata sub-block id flags, <c>enum WP_ID_Flags</c>.</summary>
public static class WavPackIdFlags
{
    public const int Mask = 0x3F;
    public const int Ignore = 0x20;
    public const int Odd = 0x40;
    public const int Long = 0x80;
}

/// <summary>Metadata sub-block ids, <c>enum WP_ID</c>.</summary>
public enum WavPackId
{
    Dummy = 0,
    EncInfo,
    DecTerms,
    DecWeights,
    DecSamples,
    Entropy,
    Hybrid,
    Shaping,
    FloatInfo,
    Int32Info,
    Data,
    Corr,
    ExtraBits,
    ChanInfo,
    DsdData,
    SampleRate = 0x27
}

/// <summary>
/// The median arithmetic, which is three macros in <c>wavpack.h</c> and is unsigned on purpose.
/// </summary>
/// <remarks>
/// <para>
/// <c>GET_MED</c>, <c>DEC_MED</c> and <c>INC_MED</c>. The two update macros do their arithmetic in
/// <b>unsigned</b> — <c>(128U &gt;&gt; n)</c>, <c>* 2U</c>, <c>* 5U</c> — with a signed cast in the
/// middle of the division, and the mixture is not incidental: it is what makes the wrap defined
/// when a median runs away. Translating them as plain signed arithmetic changes the result for
/// large medians, and large medians are exactly what a damaged or adversarial stream produces.
/// </para>
/// <para>
/// Kept as methods with the macros' names rather than inlined at their call sites, so the
/// mapping back to the C stays findable, which the function checklist requires.
/// </para>
/// </remarks>
public static class WavPackMedianMath
{
    /// <summary><c>GET_MED(n)</c>: <c>(median[n] &gt;&gt; 4) + 1</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetMed(ref WvChannel c, int n) => (c.Median[n] >> 4) + 1;

    /// <summary>
    /// <c>DEC_MED(n)</c>: the median moves down by two of its own steps.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void DecMed(ref WvChannel c, int n)
    {
        uint step = 128u >> n;
        c.Median[n] -= (int)((uint)(c.Median[n] + (int)step - 2) / step * 2u);
    }

    /// <summary>
    /// <c>INC_MED(n)</c>: up by five, which is why the coder adapts faster upward than down.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void IncMed(ref WvChannel c, int n)
    {
        uint step = 128u >> n;
        c.Median[n] += (int)((uint)(c.Median[n] + (int)step) / step * 5u);
    }

    /// <summary>
    /// <c>UPDATE_WEIGHT_CLIP</c>: nudge a weight toward the sign agreement, clipped to ±1024.
    /// </summary>
    /// <remarks>
    /// Does nothing at all when either operand is zero — the C's outer
    /// <c>if ((samples) &amp;&amp; (in))</c> — which is not an optimisation: a weight that drifted
    /// on a zero sample would diverge from the encoder's and the error would compound through the
    /// rest of the block.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void UpdateWeightClip(ref int weight, int delta, int samples, int input)
    {
        if (samples == 0 || input == 0)
            return;

        if ((samples ^ input) < 0)
        {
            weight -= delta;
            if (weight < -1024)
                weight = -1024;
        }
        else
        {
            weight += delta;
            if (weight > 1024)
                weight = 1024;
        }
    }
}
