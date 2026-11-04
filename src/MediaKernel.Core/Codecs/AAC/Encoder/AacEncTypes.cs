// MediaKernel - the AAC encoder's data layout
//
// The structures of libavcodec/aac.h and aacenc.h that the encoder works through, with their
// fields in the C's declared order. The layout comes before the algorithms on purpose: these
// structs ARE the encoder, and a field quietly missing from one of them is the kind of fault
// that surfaces three stages later as a decoder reading a zero where ffmpeg reads a flag.
//
// Two-dimensional C arrays are flattened, with the stride spelled out at the accessor, because
// a jagged array would allocate a row object per window for data that is written every frame.

using System;

namespace MediaKernel.Core.Codecs.AAC.Encoder;

/// <summary><c>enum WindowSequence</c>.</summary>
internal enum AacWindowSequence
{
    OnlyLong = 0,
    LongStart = 1,
    EightShort = 2,
    LongStop = 3,
}

/// <summary><c>TemporalNoiseShaping</c>: the filters TNS applies, per window.</summary>
internal sealed class AacTemporalNoiseShaping
{
    /// <summary><c>TNS_MAX_ORDER</c>.</summary>
    public const int MaxOrder = 20;

    /// <summary>Windows a frame can have.</summary>
    public const int MaxWindows = 8;

    /// <summary>Filters a window can carry.</summary>
    public const int MaxFilters = 4;

    public int Present;

    /// <summary><c>n_filt[8]</c>.</summary>
    public readonly int[] NFilt = new int[MaxWindows];

    /// <summary><c>length[8][4]</c>, flattened: <c>[w * 4 + filt]</c>.</summary>
    public readonly int[] Length = new int[MaxWindows * MaxFilters];

    /// <summary><c>direction[8][4]</c>.</summary>
    public readonly int[] Direction = new int[MaxWindows * MaxFilters];

    /// <summary><c>order[8][4]</c>.</summary>
    public readonly int[] Order = new int[MaxWindows * MaxFilters];

    /// <summary><c>coef_idx[8][4][TNS_MAX_ORDER]</c>, flattened.</summary>
    public readonly int[] CoefIdx = new int[MaxWindows * MaxFilters * MaxOrder];

    /// <summary><c>coef[8][4][TNS_MAX_ORDER]</c>, flattened.</summary>
    public readonly float[] Coef = new float[MaxWindows * MaxFilters * MaxOrder];

    /// <summary>The <c>[w][filt]</c> slice of <see cref="CoefIdx"/>.</summary>
    public Span<int> CoefIdxOf(int window, int filter) =>
        CoefIdx.AsSpan((window * MaxFilters + filter) * MaxOrder, MaxOrder);

    /// <summary>The <c>[w][filt]</c> slice of <see cref="Coef"/>.</summary>
    public Span<float> CoefOf(int window, int filter) =>
        Coef.AsSpan((window * MaxFilters + filter) * MaxOrder, MaxOrder);

    public void Clear()
    {
        Present = 0;
        Array.Clear(NFilt);
        Array.Clear(Length);
        Array.Clear(Direction);
        Array.Clear(Order);
        Array.Clear(CoefIdx);
        Array.Clear(Coef);
    }
}

/// <summary><c>IndividualChannelStream</c>: how a channel's spectrum is divided this frame.</summary>
internal sealed class AacIndividualChannelStream
{
    /// <summary><c>max_sfb</c>: scalefactor bands per group.</summary>
    public byte MaxSfb;

    /// <summary><c>window_sequence[2]</c>: this frame's and the previous frame's.</summary>
    public readonly AacWindowSequence[] WindowSequence = new AacWindowSequence[2];

    /// <summary><c>use_kb_window[2]</c>: Kaiser-Bessel if set, otherwise sine.</summary>
    public readonly byte[] UseKbWindow = new byte[2];

    public int NumWindowGroups;
    public int PrevNumWindowGroups;

    /// <summary><c>group_len[8]</c>.</summary>
    public readonly byte[] GroupLen = new byte[8];

    /// <summary>
    /// <c>swb_offset</c>: the first coefficient of each scalefactor band. The encoder's band
    /// SIZES are in <see cref="AacEncTables"/>; this is the running sum of them, which is what
    /// the C carries.
    /// </summary>
    public readonly int[] SwbOffset = new int[128];

    public int NumSwb;
    public int NumWindows;
    public int TnsMaxBands;

    /// <summary><c>swb_sizes</c>: the band sizes themselves, which the encoder also reads.</summary>
    public readonly byte[] SwbSizes = new byte[128];

    /// <summary><c>window_clipping[8]</c>: set where a window is near clipping.</summary>
    public readonly byte[] WindowClipping = new byte[8];

    /// <summary>
    /// <c>clip_avoidance_factor</c>: how far the spectrum is pulled down when a window is
    /// close to full scale. One means no attenuation, which is what every window that is not
    /// near clipping gets.
    /// </summary>
    public float ClipAvoidanceFactor;
}

/// <summary>
/// <c>AACPCEInfo</c>: the program config element's channel layout, for a layout the format has
/// no standard configuration number for.
/// </summary>
internal sealed class AacProgramConfig
{
    /// <summary><c>num_ele[4]</c>: elements at the front, the side, the back, and LFE.</summary>
    public readonly int[] NumEle = new int[4];

    /// <summary><c>pairing[3][8]</c>: set where an element is a channel PAIR, by position.</summary>
    public readonly int[] Pairing = new int[3 * 8];

    /// <summary><c>index[4][8]</c>: each element's instance tag.</summary>
    public readonly int[] Index = new int[4 * 8];

    /// <summary><c>config_map[16]</c>: the element type of each coded element.</summary>
    public readonly byte[] ConfigMap = new byte[16];

    /// <summary><c>reorder_map[16]</c>: lavc channel order to AAC channel order.</summary>
    public readonly byte[] ReorderMap = new byte[16];
}

/// <summary>
/// <c>AACEncContext</c>: everything the encoder carries from one frame to the next.
/// </summary>
/// <remarks>
/// The fields are in the C's declared order, and only the ones a translated stage reads are
/// here - each is added by the commit that translates its reader, so the context never carries
/// a field nothing has been checked against. That is the same discipline
/// <see cref="AacSingleChannelElement"/> follows, and for the same reason: a field that exists
/// but is never written is indistinguishable from one that is written wrongly.
///
/// The two transforms, the scaled-coefficient scratch and the band cost cache live here
/// because they live on the C's context. Until this type reached the stages that need them
/// they were passed in by the caller, which is why some signatures still take them directly.
/// </remarks>
internal sealed class AacEncContext
{
    /// <summary><c>options</c>, plus the handful of AVCodecContext fields the stages read.</summary>
    public AacEncoderSettings Settings;

    /// <summary><c>pb</c>: the bit writer the whole frame is assembled through.</summary>
    public PutBitContext? Pb;

    /// <summary><c>mdct1024</c>: the long-block forward transform, 2048 samples to 1024.</summary>
    public Dsp.Tx.TxMdct? Mdct1024;

    /// <summary><c>mdct128</c>: the short-block transform, run eight times a frame.</summary>
    public Dsp.Tx.TxMdct? Mdct128;

    /// <summary><c>pce</c>: the program config, written only for a non-standard layout.</summary>
    public readonly AacProgramConfig Pce = new();

    /// <summary>
    /// <c>planar_samples[16]</c>: each channel's input, 3072 samples of it - the 1024 the
    /// previous frame overlapped with, the 1024 it transformed, and the 1024 just handed in.
    /// </summary>
    public float[][] PlanarSamples = [];

    /// <summary><c>profile</c>, copied from the caller.</summary>
    public int Profile;

    /// <summary><c>needs_pce</c>: the layout has no standard configuration number.</summary>
    public bool NeedsPce;

    /// <summary><c>samplerate_index</c>: the MPEG-4 sample rate index.</summary>
    public int SamplerateIndex;

    /// <summary><c>channels</c>.</summary>
    public int Channels;

    /// <summary><c>reorder_map</c>: lavc channel order to AAC channel order.</summary>
    public byte[] ReorderMap = [];
}

/// <summary><c>Pulse</c>: up to four spectral corrections coded outside the codebooks.</summary>
internal struct AacPulse
{
    /// <summary><c>num_pulse</c>: zero when the element carries none, which is the usual case.</summary>
    public int NumPulse;

    /// <summary><c>start</c>: the scalefactor band the positions are measured from.</summary>
    public int Start;

    /// <summary><c>pos[4]</c>: each pulse's offset from the one before it.</summary>
    public PulseQuad Pos;

    /// <summary><c>amp[4]</c>: the magnitude added at each position.</summary>
    public PulseQuad Amp;

    /// <summary>Four ints, inline, in place of the C's <c>int[4]</c>.</summary>
    [System.Runtime.CompilerServices.InlineArray(4)]
    internal struct PulseQuad
    {
        private int element;
    }
}

/// <summary><c>SingleChannelElement</c>: one channel, as the encoder builds it.</summary>
/// <remarks>
/// Only the fields the translated stages use are here. Each one is added when the function that
/// reads it is translated, so the struct never carries a field nothing has been checked against.
/// </remarks>
internal sealed class AacSingleChannelElement
{
    public readonly AacIndividualChannelStream Ics = new();

    /// <summary><c>coeffs[1024]</c>: the spectrum, which TNS and the quantiser both rewrite.</summary>
    public readonly float[] Coeffs = new float[1024];

    /// <summary>
    /// <c>pcoeffs[1024]</c>: the spectrum BEFORE TNS. The AR filter reads its own history from
    /// here rather than from the values it is writing, which is what makes it invertible.
    /// </summary>
    public readonly float[] PCoeffs = new float[1024];

    /// <summary>
    /// <c>ret_buf[2048]</c>: the windowed samples the transform reads. Named for its other
    /// use - the decoder's output buffer - which the encoder does not have.
    /// </summary>
    public readonly float[] RetBuf = new float[2048];

    /// <summary><c>sf_idx[128]</c>: the scalefactor of each band.</summary>
    public readonly int[] SfIdx = new int[128];

    /// <summary><c>zeroes[128]</c>: set where a band is coded as nothing.</summary>
    public readonly byte[] Zeroes = new byte[128];

    /// <summary><c>band_type[128]</c>: the codebook each band is coded with.</summary>
    public readonly byte[] BandType = new byte[128];

    /// <summary><c>can_pns[128]</c>: set where noise substitution is allowed.</summary>
    public readonly byte[] CanPns = new byte[128];

    /// <summary>
    /// <c>band_alt[128]</c>: the codebook each band had BEFORE the noise search. The search
    /// costs a band against the codebook the quantiser picked, which it is in the middle of
    /// overwriting, so the original has to be kept.
    /// </summary>
    public readonly byte[] BandAlt = new byte[128];

    /// <summary><c>is_ener[128]</c>: the intensity stereo scale of each band.</summary>
    public readonly float[] IsEner = new float[128];

    /// <summary><c>pns_ener[128]</c>: the level a noise-substituted band is reconstructed at.</summary>
    public readonly float[] PnsEner = new float[128];

    public readonly AacTemporalNoiseShaping Tns = new();

    /// <summary><c>pulse</c>: the pulse data written after the scalefactors.</summary>
    public AacPulse Pulse;
}

/// <summary><c>ChannelElement</c>: a pair of channels coded together.</summary>
internal sealed class AacChannelElement
{
    /// <summary><c>common_window</c>: set when both channels share a window sequence.</summary>
    public int CommonWindow;

    /// <summary><c>ms_mode</c>: how the mid/side flags are coded - none, per band, or all.</summary>
    public int MsMode;

    /// <summary><c>ms_mask[128]</c>: set where the band is coded mid/side.</summary>
    public readonly byte[] MsMask = new byte[128];

    /// <summary><c>is_mask[128]</c>: set where the band is coded as intensity stereo.</summary>
    public readonly byte[] IsMask = new byte[128];

    /// <summary><c>is_mode</c>: set when any band is.</summary>
    public int IsMode;

    /// <summary><c>ch[2]</c>.</summary>
    public readonly AacSingleChannelElement[] Ch = [new(), new()];
}

/// <summary>
/// The fields of <c>AVCodecContext</c> the coefficient searches read. A small struct rather
/// than a context object, because these five values are all of libavcodec's encoder
/// configuration that the translated stages touch, and they never change within a frame.
/// </summary>
internal readonly struct AacEncoderSettings
{
    public required int SampleRate { get; init; }

    /// <summary><c>bit_rate</c>, which is 64-bit in the C and is used in double arithmetic.</summary>
    public required long BitRate { get; init; }

    /// <summary><c>ch_layout.nb_channels</c>.</summary>
    public required int Channels { get; init; }

    /// <summary><c>cutoff</c>: an explicit bandwidth limit, or zero to derive one.</summary>
    public required int Cutoff { get; init; }

    /// <summary><c>flags &amp; AV_CODEC_FLAG_QSCALE</c>: constant quality rather than rate.</summary>
    public required bool QScale { get; init; }

    /// <summary>
    /// <c>global_quality</c>, which stands in for the lambda's divisor when the caller has
    /// asked for a quality rather than a rate. Zero means it was never set, and the C's
    /// default of 120 applies.
    /// </summary>
    public int GlobalQuality { get; init; }

    /// <summary><c>options.mid_side</c>.</summary>
    public bool MidSide { get; init; }

    /// <summary><c>options.pns</c>: perceptual noise substitution.</summary>
    public bool Pns { get; init; }

    /// <summary><c>options.intensity_stereo</c>.</summary>
    public bool IntensityStereo { get; init; }

    /// <summary>
    /// <c>cur_type == TYPE_CPE</c>: the element being coded is a channel pair, not a single
    /// channel. Mid/side only pays for itself on a pair, so the two are tested together.
    /// </summary>
    public bool IsChannelPair { get; init; }
}

/// <summary>
/// <c>FFPsyBand</c>: what the psychoacoustic model says about one band of one window.
/// </summary>
internal struct AacPsyBand
{
    public int Bits;
    public float Energy;
    public float Threshold;

    /// <summary><c>spread</c>: the energy spread over the band.</summary>
    public float Spread;
}
