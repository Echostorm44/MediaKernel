// Translated from ffmpeg-master/libavcodec/opus/enc_psy.h and enc.h: the encoder's
// psychoacoustic data layout, and the two small option/packet records beside it.
//
// The structs come before any of the algorithm, as the porting rules require, with their fields
// in the C's declared order. Nothing here computes anything.

using System;

namespace MediaKernel.Core.Codecs.Opus;

/// <summary>Dimensions and limits the Opus <b>encoder</b> is built around.</summary>
/// <remarks>
/// <c>FF_BUFQUEUE_SIZE</c> is in <c>enc.h</c> with the comment "Determines the maximum delay the
/// psychoacoustic system will use for lookahead", and it is 145 rather than a round number
/// because <c>OPUS_MAX_LOOKAHEAD</c> is derived from it as <c>(145 - 1) * 2.5 ms</c> - that is
/// 360 ms, the longest the analysis is allowed to look ahead.
/// </remarks>
public static class OpusEncConstants
{
    /// <summary><c>FF_BUFQUEUE_SIZE</c>.</summary>
    public const int BufQueueSize = 145;

    /// <summary><c>OPUS_MAX_LOOKAHEAD</c>, in milliseconds.</summary>
    public const float MaxLookaheadMs = (BufQueueSize - 1) * 2.5f;

    /// <summary><c>OPUS_MAX_CHANNELS</c>.</summary>
    public const int MaxChannels = 2;

    /// <summary><c>OPUS_MAX_FRAMES_PER_PACKET</c>: 120 ms at 2.5 ms a frame.</summary>
    public const int MaxFramesPerPacket = 48;

    /// <summary><c>CELT_MAX_BANDS</c>.</summary>
    public const int MaxBands = 21;

    /// <summary><c>CELT_BLOCK_NB</c>: the four CELT block sizes.</summary>
    public const int BlockSizeCount = 4;

    /// <summary><c>OPUS_BLOCK_SIZE(x)</c>: <c>2 * 15 * (1 &lt;&lt; (x + 2))</c>.</summary>
    /// <remarks>
    /// 120, 240, 480 and 960 for the four block sizes. The 2 * 15 is why the inverse,
    /// <c>OPUS_SAMPLES_TO_BLOCK_SIZE</c>, divides by 30 before taking a log.
    /// </remarks>
    public static int BlockSize(CeltBlockSize x) => 2 * 15 * (1 << ((int)x + 2));

    /// <summary><c>OPUS_SAMPLES_TO_BLOCK_SIZE(x)</c>: <c>ff_log2(x / (2 * 15)) - 2</c>.</summary>
    public static int SamplesToBlockSize(int samples) =>
        (31 - System.Numerics.BitOperations.LeadingZeroCount((uint)(samples / (2 * 15)))) - 2;

    /// <summary>The largest block, which is what the psy step's coefficient buffer is cut to.</summary>
    public const int MaxBlockSamples = 960;
}

/// <summary><c>enum CeltBlockSize</c>.</summary>
public enum CeltBlockSize
{
    Block120 = 0,
    Block240 = 1,
    Block480 = 2,
    Block960 = 3,
}

/// <summary><c>OpusEncOptions</c>.</summary>
public sealed class OpusEncOptions
{
    /// <summary><c>max_delay_ms</c>: how far the analysis may look ahead.</summary>
    public float MaxDelayMs { get; set; }

    /// <summary><c>apply_phase_inv</c>.</summary>
    public bool ApplyPhaseInv { get; set; }

    /// <summary>
    /// Whether sound is submitted 120 samples at a time rather than in FFmpeg's blocks of up to 960.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A deliberate departure, for files.</b> The whole model counts in steps of 2.5 ms and takes
    /// every submitted frame for one: with 960 samples in each, a packet uses up eight steps where
    /// one came in, so that seven eighths of the sound pile up until the end. FFmpeg's queue has 145
    /// places and drops what does not fit ("Buffer queue overflow, dropping"): its files are silent
    /// after some twenty seconds. The overlap is also taken from the first 120 samples of the frame
    /// before, which are its last only when it has 120.
    /// </para>
    /// <para>
    /// Off by default, because the byte-for-byte comparison with FFmpeg needs FFmpeg's way.
    /// </para>
    /// </remarks>
    public bool SubmitSteps { get; set; }
}

/// <summary><c>OpusPacketInfo</c>: what one packet will carry.</summary>
/// <remarks>
/// RENAMED, and the rename is the whole of the divergence. The C calls this
/// <c>OpusPacketInfo</c>, but this namespace already has a type of that name for the DECODER's
/// parsed packet - TOC byte, frame count, frame sizes, payload offset - which predates the
/// encoder work and is a different thing entirely. Two unrelated structs cannot share a name
/// here as they can across C translation units, so the encoder's takes the prefix.
/// </remarks>
public struct OpusEncPacketInfo
{
    /// <summary><c>mode</c>.</summary>
    public OpusMode Mode;

    /// <summary><c>bandwidth</c>.</summary>
    public OpusBandwidth Bandwidth;

    /// <summary><c>framesize</c>.</summary>
    public int FrameSize;

    /// <summary><c>frames</c>.</summary>
    public int Frames;
}

/// <summary>
/// <c>OpusBandExcitation</c>: one band's running excitation state.
/// </summary>
/// <remarks>
/// Three floats and no methods. <c>excitation_init</c> is the value the other two are reset to,
/// so it is state rather than a constant - which is why it lives here and not in a table.
/// </remarks>
public struct OpusBandExcitation
{
    public float Excitation;
    public float ExcitationDist;
    public float ExcitationInit;
}

/// <summary>One queued input frame: the samples the encoder was handed, and how many.</summary>
/// <remarks>
/// The C queues <c>AVFrame</c> and reads three things out of it - the per-channel sample
/// pointers, <c>nb_samples</c> and the sample format. The format is always planar float here,
/// so what is left is the samples and their count, and the count is not decoration: the last
/// frame of a stream is short (<c>AV_CODEC_CAP_SMALL_LAST_FRAME</c>), and both the psy model's
/// gather and <c>celt_frame_setup_input</c> copy <c>nb_samples</c> rather than a full frame.
/// </remarks>
public sealed class OpusInputFrame
{
    /// <summary><c>extended_data</c>: one buffer per channel.</summary>
    public required float[][] Data { get; init; }

    /// <summary><c>nb_samples</c>.</summary>
    public required int SampleCount { get; init; }
}

/// <summary>
/// <c>OpusPsyStep</c>: everything the analysis measures about one 2.5 ms step.
/// </summary>
/// <remarks>
/// <para>
/// Fields in the C's declared order. The arrays are <c>[channel][band]</c> throughout, and
/// <c>coeffs</c> is one largest-block spectrum per channel - 960 floats, because the analysis
/// always transforms at the longest size whatever the frame will be coded at.
/// </para>
/// <para>
/// <b><c>bands</c> is an array of POINTERS in the C</b>, one per channel per band, pointing into
/// <c>coeffs</c>. Here it is the band's offset instead: a span cannot be stored in a field, and
/// an offset into the channel's own spectrum says the same thing without an unsafe fixup every
/// time the step is reused. The divergence is recorded in the port checklist.
/// </para>
/// <para>
/// A step is big - two 960-float spectra plus five per-band arrays - and the C allocates
/// <c>FF_BUFQUEUE_SIZE + 1</c> of them once and reuses them, which is why this is a class and
/// the buffers are never reallocated.
/// </para>
/// </remarks>
public sealed class OpusPsyStep
{
    /// <summary><c>index</c>: which step this is.</summary>
    public int Index;

    /// <summary><c>silence</c>.</summary>
    public bool Silence;

    /// <summary><c>energy</c>, with masking already applied.</summary>
    public readonly float[][] Energy = NewPerChannelBands();

    /// <summary><c>tone</c>: tonality.</summary>
    public readonly float[][] Tone = NewPerChannelBands();

    /// <summary><c>stereo</c>: IS/MS compatibility, one value per band.</summary>
    public readonly float[] Stereo = new float[OpusEncConstants.MaxBands];

    /// <summary><c>change_amp</c>: the jump from the previous step.</summary>
    public readonly float[][] ChangeAmp = NewPerChannelBands();

    /// <summary><c>total_change</c>.</summary>
    public float TotalChange;

    /// <summary>
    /// <c>bands</c>: where each band starts in that channel's <see cref="Coeffs"/>.
    /// </summary>
    /// <remarks>
    /// The C holds a pointer per channel per band; this holds the offset. See the type's
    /// remarks for why.
    /// </remarks>
    public readonly int[][] BandOffset = NewPerChannelBandOffsets();

    /// <summary><c>coeffs</c>: one longest-block spectrum per channel.</summary>
    public readonly float[][] Coeffs = NewPerChannelCoeffs();

    private static float[][] NewPerChannelBands()
    {
        var a = new float[OpusEncConstants.MaxChannels][];
        for (int i = 0; i < a.Length; i++) a[i] = new float[OpusEncConstants.MaxBands];
        return a;
    }

    private static int[][] NewPerChannelBandOffsets()
    {
        var a = new int[OpusEncConstants.MaxChannels][];
        for (int i = 0; i < a.Length; i++) a[i] = new int[OpusEncConstants.MaxBands];
        return a;
    }

    private static float[][] NewPerChannelCoeffs()
    {
        var a = new float[OpusEncConstants.MaxChannels][];
        for (int i = 0; i < a.Length; i++) a[i] = new float[OpusEncConstants.MaxBlockSamples];
        return a;
    }

    /// <summary>Clears the measurements, keeping the buffers.</summary>
    /// <remarks>
    /// The C memsets a step before filling it, and a step is reused across the whole stream, so
    /// a field left behind from a previous step is a measurement attributed to the wrong frame.
    /// </remarks>
    public void Reset()
    {
        Index = 0;
        Silence = false;
        TotalChange = 0.0f;
        Array.Clear(Stereo);

        for (int ch = 0; ch < OpusEncConstants.MaxChannels; ch++)
        {
            Array.Clear(Energy[ch]);
            Array.Clear(Tone[ch]);
            Array.Clear(ChangeAmp[ch]);
            Array.Clear(BandOffset[ch]);
            Array.Clear(Coeffs[ch]);
        }
    }
}

/// <summary>
/// The psy model's context - <c>OpusPsyContext</c> in <c>enc_psy.h</c>.
/// </summary>
/// <remarks>
/// <para>
/// Fields in the C's declared order, which this project ports before any algorithm that reads
/// them. Four of the C's members have no equivalent yet and are noted where they would sit
/// rather than silently omitted: the codec context, the float DSP, the buffer queue and the
/// MDCT transforms all belong to machinery that lands with <c>enc.c</c>.
/// </para>
/// <para>
/// The handful of scalars the C keeps in <c>avctx</c> - channel count, bit rate, sample rate -
/// are fields here instead. The C reaches through a pointer to a context this tree does not
/// have; carrying the three values it actually reads is the smaller divergence.
/// </para>
/// </remarks>
// Internal, not public: it holds a TxMdct, which is internal, and the psy model is encoder
// machinery rather than part of the library surface.
internal sealed class OpusPsyContext
{
    /// <summary>Channel count. The C reads <c>avctx-&gt;ch_layout.nb_channels</c>.</summary>
    public int Channels = 1;

    /// <summary>Target bit rate. The C reads <c>avctx-&gt;bit_rate</c>.</summary>
    public long BitRate;

    /// <summary>Sample rate. The C reads <c>avctx-&gt;sample_rate</c>.</summary>
    public int SampleRate = 48000;

    /// <summary>The encoder's options - the C's <c>options</c> pointer.</summary>
    public OpusEncOptions Options = new();

    /// <summary><c>ex</c>: per-channel, per-band excitation state.</summary>
    public readonly OpusBandExcitation[][] Excitation = NewExcitation();

    /// <summary><c>bfilter_lo</c>.</summary>
    public readonly OpusBesselFilter[][] BesselLow = NewFilters();

    /// <summary><c>bfilter_hi</c>.</summary>
    public readonly OpusBesselFilter[][] BesselHigh = NewFilters();

    /// <summary><c>steps</c>: the analysed frames, one per buffered input frame.</summary>
    public readonly OpusPsyStep?[] Steps =
        new OpusPsyStep?[OpusEncConstants.BufQueueSize + 1];

    /// <summary><c>max_steps</c>.</summary>
    public int MaxSteps;

    /// <summary><c>bsize_analysis</c>.</summary>
    public int BsizeAnalysis;

    /// <summary><c>window</c>: one analysis window per block size.</summary>
    public readonly float[]?[] Window = new float[OpusEncConstants.BlockSizeCount][];

    /// <summary><c>mdct</c> and <c>mdct_fn</c>, which are one object here.</summary>
    public readonly Dsp.Tx.TxMdct?[] Mdct = new Dsp.Tx.TxMdct?[OpusEncConstants.BlockSizeCount];

    /// <summary>
    /// <c>bufqueue</c>: the input frames awaiting analysis, as [frame][channel][sample].
    /// </summary>
    /// <remarks>
    /// The C holds an <c>FFBufQueue</c> of <c>AVFrame</c>, and reads it only through
    /// <c>ff_bufqueue_peek</c>. A list of plain sample buffers carries everything the psy
    /// model actually reads from it, which is the samples and their count.
    /// </remarks>
    public readonly System.Collections.Generic.List<OpusInputFrame> InputQueue = [];

    /// <summary><c>ff_bufqueue_peek</c>: the frame at a position in the queue.</summary>
    /// <remarks>
    /// Out of range returns null, as the C's returns NULL - and every caller here would
    /// dereference it, so the callers throw rather than reading zeroes. A step built from a
    /// frame that is not there is silence, which the model would then describe as silence
    /// rather than as a mistake.
    /// </remarks>
    public OpusInputFrame? PeekInput(int position) =>
        position >= 0 && position < InputQueue.Count ? InputQueue[position] : null;

    /// <summary><c>ff_bufqueue_get</c>: removes the frame at the front and returns it.</summary>
    /// <remarks>
    /// The C frees the frame it hands back once the caller has copied out of it; here the
    /// caller simply drops the reference. Taking from an empty queue throws rather than
    /// returning null, because every caller copies samples out of what it is given.
    /// </remarks>
    public OpusInputFrame TakeInput()
    {
        if (InputQueue.Count == 0)
            throw new InvalidOperationException(
                "The input queue is empty, so a frame would be set up from samples that were "
                + "never submitted.");

        OpusInputFrame f = InputQueue[0];
        InputQueue.RemoveAt(0);
        return f;
    }

    /// <summary><c>scratch</c>: the C declares 2048 floats, aligned to 32.</summary>
    public readonly float[] Scratch = new float[2048];

    // ---- Stats ----

    /// <summary><c>avg_is_band</c>.</summary>
    public float AvgIsBand;

    /// <summary><c>dual_stereo_used</c>.</summary>
    public long DualStereoUsed;

    /// <summary><c>total_packets_out</c>.</summary>
    public long TotalPacketsOut;

    // ---- State ----

    /// <summary><c>p</c>: the packet being assembled.</summary>
    public OpusEncPacketInfo Packet;

    /// <summary><c>buffered_steps</c>.</summary>
    public int BufferedSteps;

    /// <summary><c>steps_to_process</c>.</summary>
    public int StepsToProcess;

    /// <summary><c>eof</c>.</summary>
    public int Eof;

    /// <summary><c>lambda</c>: the distortion weight the searches minimise against.</summary>
    public float Lambda = 1.0f;

    /// <summary><c>inflection_points</c>.</summary>
    public int[] InflectionPoints = [];

    /// <summary><c>inflection_points_count</c>.</summary>
    public int InflectionPointsCount;

    private static OpusBandExcitation[][] NewExcitation()
    {
        var a = new OpusBandExcitation[OpusEncConstants.MaxChannels][];
        for (int ch = 0; ch < a.Length; ch++)
            a[ch] = new OpusBandExcitation[OpusEncConstants.MaxBands];
        return a;
    }

    private static OpusBesselFilter[][] NewFilters()
    {
        var a = new OpusBesselFilter[OpusEncConstants.MaxChannels][];
        for (int ch = 0; ch < a.Length; ch++)
            a[ch] = new OpusBesselFilter[OpusEncConstants.MaxBands];
        return a;
    }
}
