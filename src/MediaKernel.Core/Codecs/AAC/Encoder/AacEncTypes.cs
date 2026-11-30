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

using MediaKernel.Core.Codecs.Audio.Flac;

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

    // ── what the encoder OBJECT needs: aac_encode_init fills these, aac_encode_frame drives
    //    them. Everything above was enough for the stages on their own. ──

    /// <summary><c>cpe</c>: one element per entry in <see cref="ChanMap"/>'s count.</summary>
    public AacChannelElement[] Cpe = [];

    /// <summary>
    /// <c>chan_map</c>: entry 0 is how many elements the frame has, and the entries after it
    /// are those elements' types. Not a channel count - a stereo stream's map is {1, TYPE_CPE}.
    /// </summary>
    public byte[] ChanMap = [];

    /// <summary>
    /// <c>lambda</c>: the rate-control state, carried across frames. It is the one piece of
    /// encoder state a frame both reads and writes, which is why a frame encoded on its own
    /// does not match the same frame encoded in sequence.
    /// </summary>
    public float Lambda;

    /// <summary>
    /// <c>last_frame_pb_count</c>: how many bits the previous frame used, which seeds the
    /// psychoacoustic model's bit reservoir for this one.
    /// </summary>
    public int LastFramePbCount;

    /// <summary><c>psy</c>, with the 3GPP model's own state merged in - see PsyModel.</summary>
    public readonly AacPsy Psy = new();

    /// <summary><c>coder</c>, reduced to which quantiser search to run.</summary>
    public AacCoderKind Coder;

    /// <summary><c>cur_channel</c>: which channel the stages are working on.</summary>
    public int CurChannel;

    /// <summary><c>cur_type</c>: the element type being coded, which mid/side consults.</summary>
    public int CurType;

    /// <summary><c>lambda_sum</c> and <c>lambda_count</c>, for the average quality the C logs
    /// at the end. Kept because a drifting average is the cheapest sign the rate control is
    /// not settling.</summary>
    public double LambdaSum;

    /// <summary>See <see cref="LambdaSum"/>.</summary>
    public int LambdaCount;

    /// <summary>
    /// <c>random_state</c>: the noise-substitution generator, seeded to 0x1f2e3d4c. Carried
    /// across frames and across channels, so it is encoder state and not per-frame scratch.
    /// </summary>
    public int RandomState;

    /// <summary><c>lpc</c>: the LPC context temporal noise shaping reuses every frame.</summary>
    public Lpc? LpcContext;

    /// <summary>
    /// <c>avctx->frame_num</c>. It belongs to libavcodec's generic encode loop rather than to
    /// the codec, and <c>aac_encode_frame</c> reads it: the first frame returns early, having
    /// only filled the overlap.
    /// </summary>
    public long FrameNum;

    /// <summary>
    /// How many input samples are buffered but not yet encoded - <c>afq.remaining_samples</c>
    /// reduced to the one thing <c>aac_encode_frame</c> asks it. The audio frame queue also
    /// carries timestamps, and this port has no AVPacket to put them on: the caller owns
    /// timestamps, so only the flush-termination role is kept.
    /// </summary>
    public int RemainingSamples;

    /// <summary>The audio specific config, as <c>aac_encode_init</c> produced it.</summary>
    public byte[] Extradata = [];

    // ── scratch, allocated once. Per-frame allocation is a defect in this project, and these
    //    are large: the twoloop scratch alone is several kilobytes. ──

    /// <summary>Scratch for the trellis codebook search.</summary>
    public AacCoderTrellis.Scratch? TrellisScratch;

    /// <summary>Scratch for the band cost functions.</summary>
    public AacCoder.BandCostScratch? BandScratch;

    /// <summary>The band cost cache, which the quantiser searches share.</summary>
    public AacCoder.BandCostCache? BandCache;

    /// <summary>Scratch for the two-loop quantiser search.</summary>
    public AacCoderTwoloop.Scratch? TwoloopScratch;

    /// <summary>
    /// <c>windows[AAC_MAX_CHANNELS]</c>: the window decision per channel, made in the first
    /// pass over the elements and read again in the rate-control loop - which is why it is a
    /// frame-lifetime array rather than a local in either loop.
    /// </summary>
    public AacPsy.WindowInfo[] Windows = [];

    /// <summary>
    /// <c>ff_swb_offset_1024[samplerate_index]</c>, fetched once at init because the accessor
    /// allocates. The C stores a pointer to the static table on each ICS; this port copies the
    /// values into the ICS's own array, so the source has to live somewhere that is not a
    /// per-frame call.
    /// </summary>
    public int[] SwbOffsetLong = [];

    /// <summary><c>ff_swb_offset_128[samplerate_index]</c>, likewise.</summary>
    public int[] SwbOffsetShort = [];

    /// <summary>
    /// How many times the rate control has rejected an attempt and restored the spectrum from
    /// <c>pcoeffs</c> to try again.
    /// </summary>
    /// <remarks>
    /// Counted because that restore loop carries a deliberate copy of an FFmpeg bug - it reads
    /// a stale element tag - and a quirk on a path that never runs is not verified, it is only
    /// untested. One increment per rejected frame attempt, which is nowhere near a per-block
    /// path, so it costs nothing worth measuring.
    /// </remarks>
    public int RateControlRestores;

    /// <summary>How many extra rate-control attempts have been made in total.</summary>
    public int RateControlRetries;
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
/// <summary>
/// <c>AAC_CODER_*</c>: which quantiser search the encoder runs.
/// </summary>
/// <remarks>
/// <para>
/// This enum, plus the one dispatch that reads it, is all that remains of
/// <c>ff_aac_coders</c>. That table is <c>AACCoefficientsEncoder[AAC_CODER_NB]</c> - two rows of
/// eleven function pointers - and <b>the two rows differ in exactly one slot</b>,
/// <c>search_for_quantizers</c>. The other ten entries are literally the same function in both
/// rows, and every call site guards them with a null check that can never fail because both
/// rows populate them.
/// </para>
/// <para>
/// So the table collapses to a choice between two functions and ten direct calls, which is a
/// recorded divergence rather than a shortcut: keeping a table of function pointers whose only
/// varying element is one slot would add indirection the C only has because C has no better way
/// to write it.
/// </para>
/// </remarks>
internal enum AacCoderKind
{
    /// <summary><c>AAC_CODER_TWOLOOP</c>, the encoder's default. <b>Zero</b>, as the C's
    /// unnumbered enum makes it, and the value is load-bearing: it indexes
    /// <c>ff_aac_coders</c>.</summary>
    Twoloop = 0,

    /// <summary><c>AAC_CODER_FAST</c>.</summary>
    Fast = 1,
}

internal readonly struct AacEncoderSettings
{
    /// <summary>
    /// Exists only so that <see cref="BitRateTolerance"/> can carry FFmpeg's default rather
    /// than C#'s zero, which a struct is not allowed to do without a declared constructor.
    /// </summary>
    /// <remarks>
    /// <b><c>default(AacEncoderSettings)</c> still bypasses this</b>, as it bypasses the
    /// <c>required</c> members, and would select strict bit-rate control. Every construction
    /// here goes through an object initialiser, which does run it.
    /// </remarks>
    public AacEncoderSettings()
    {
    }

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

    /// <summary>
    /// <c>options.mid_side != 0</c>: mid/side is permitted at all.
    /// </summary>
    /// <remarks>
    /// The C's <c>mid_side</c> is an int with THREE states - -1 to decide per band, 0 off, 1 to
    /// force it on every band of a common window - and every place that reads it as a condition
    /// gets a true for both -1 and 1, since -1 is truthy in C. That is why this stays the plain
    /// "permitted" flag and <see cref="MidSideSearch"/> carries the -1 apart from it: one int
    /// read two ways becomes two booleans read one way each. The invariant is that
    /// <see cref="MidSideSearch"/> implies this.
    /// </remarks>
    public bool MidSide { get; init; }

    /// <summary>
    /// <c>options.mid_side == -1</c>: search for the mid/side decision band by band rather
    /// than forcing it on.
    /// </summary>
    /// <remarks>
    /// This is the encoder's default. With it off and <see cref="MidSide"/> on, the C sets the
    /// whole mask - <c>memset(cpe->ms_mask, 1, ...)</c> - for any common-window pair, which is
    /// a different encode, not a faster route to the same one.
    /// </remarks>
    public bool MidSideSearch { get; init; }

    /// <summary><c>options.tns</c>: temporal noise shaping.</summary>
    public bool Tns { get; init; }

    /// <summary><c>options.pce</c>: force a program config element even for a standard layout.</summary>
    public bool ForcePce { get; init; }

    /// <summary><c>options.coder</c>: which quantiser search to run.</summary>
    public AacCoderKind Coder { get; init; }

    /// <summary>
    /// <c>bit_rate_tolerance</c>. <b>Zero does not mean "default", it selects a different rate
    /// control</b> - the strict one, which re-encodes the whole frame with a smaller lambda
    /// until it fits.
    /// </summary>
    /// <remarks>
    /// FFmpeg's own default is AVOption <c>bt</c>'s, <c>AV_CODEC_DEFAULT_BITRATE * 20</c> =
    /// 4,000,000, which a context built by libavcodec always carries; the strict branch is
    /// therefore not something a normal encode reaches. It is worth knowing that with the
    /// two-loop coder the strict loop is not guaranteed to terminate - a shadow context left at
    /// zero by a memset ran for five minutes without finishing a frame - so this defaults to
    /// FFmpeg's value rather than to C#'s zero.
    /// </remarks>
    public int BitRateTolerance { get; init; } = 200_000 * 20;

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
