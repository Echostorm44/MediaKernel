// Translated from ffmpeg-master/libavcodec/opus/enc.c - the Opus encoder itself: the input
// framing, the pre-emphasis filter, the forward transform, the energy quantisers and the packet
// assembler.
//
// One C# file per C file, one method per C function, named by PascalCasing the C's name, as the
// porting rules require. What the C reaches out of AVCodecContext for - the channel count, the
// sample and bit rates, the frame size - are fields on the context here; that divergence is
// recorded in the port checklist.

using System;

namespace MediaKernel.Core.Codecs.Opus;

/// <summary>
/// <c>OpusEncContext</c>: everything one encoder instance owns.
/// </summary>
/// <remarks>
/// Fields in the C's declared order, with the four that have no equivalent replaced rather than
/// dropped silently: <c>avctx</c> becomes the handful of scalars the encoder actually reads from
/// it, <c>dsp</c> becomes the three vector helpers at the bottom of <see cref="OpusEnc"/>,
/// <c>bufqueue</c> is the psy context's own input queue - the C passes the same queue to both -
/// and <c>afq</c>, libavcodec's timestamp bookkeeping, becomes a sample counter.
/// </remarks>
internal sealed class OpusEncContext
{
    /// <summary><c>options</c>.</summary>
    public OpusEncOptions Options = new();

    /// <summary><c>psyctx</c>.</summary>
    public readonly OpusPsyContext PsyCtx = new();

    /// <summary><c>avctx->sample_rate</c>. Opus codes at 48 kHz and nothing else.</summary>
    public int SampleRate = 48000;

    /// <summary><c>avctx->bit_rate</c>.</summary>
    public long BitRate;

    /// <summary>
    /// <c>avctx->frame_size</c>: how many samples one submitted frame carries. Decided by
    /// <see cref="OpusEnc.OpusEncodeInit"/> from the configured delay, not by the caller.
    /// </summary>
    public int FrameSize;

    /// <summary><c>avctx->initial_padding</c>.</summary>
    public int InitialPadding;

    /// <summary><c>avctx->extradata</c>: the 19-byte OpusHead.</summary>
    public byte[] ExtraData = [];

    /// <summary><c>tx</c> and <c>tx_fn</c>, which are one object here.</summary>
    public readonly Dsp.Tx.TxMdct?[] Tx = new Dsp.Tx.TxMdct?[OpusEncConstants.BlockSizeCount];

    /// <summary><c>pvq</c>.</summary>
    public CeltPvq Pvq = new();

    /// <summary>
    /// <c>enc_id</c> and <c>enc_id_bits</c>. The C declares both and reads neither; they are
    /// kept so the struct still maps field for field onto the one being translated.
    /// </summary>
    public readonly byte[] EncId = new byte[64];

    /// <summary><c>enc_id_bits</c>.</summary>
    public int EncIdBits;

    /// <summary><c>packet</c>.</summary>
    public OpusEncPacketInfo Packet;

    /// <summary><c>channels</c>.</summary>
    public int Channels = 1;

    /// <summary><c>frame</c>: one CELT frame per frame in the packet.</summary>
    public CeltFrame[] Frame = [];

    /// <summary><c>rc</c>: one range coder per frame in the packet.</summary>
    public OpusRangeEncoder[] Rc = [];

    /// <summary><c>last_quantized_energy</c>: the energy the DECODER will have.</summary>
    public readonly float[][] LastQuantizedEnergy =
    [
        new float[OpusEncConstants.MaxBands],
        new float[OpusEncConstants.MaxBands],
    ];

    /// <summary><c>scratch</c>: 2048 floats, aligned to 32 in the C.</summary>
    public readonly float[] Scratch = new float[2048];

    // ---- What the C gets from libavcodec rather than from itself ----

    /// <summary>
    /// <c>s->afq.remaining_samples</c>: submitted but not yet encoded. The C keeps an
    /// <c>AudioFrameQueue</c>, whose other job - carrying each frame's timestamp and duration
    /// through to the packet - belongs to the container layer rather than to the codec.
    /// </summary>
    public long RemainingSamples;

    /// <summary><c>avctx->frame_num</c>: how many frames have been submitted.</summary>
    public long FrameNum;

    /// <summary>
    /// The range coder the psy model's band-cost measurements are written to and thrown away,
    /// and the checkpoint they roll back to. The C declares both inside
    /// <c>ff_opus_psy_celt_frame_process</c>; they are here so the per-frame path allocates
    /// nothing.
    /// </summary>
    public readonly OpusRangeEncoder PsyDump = new();

    /// <summary>The checkpoint <see cref="PsyDump"/> is rolled back to, reused per band.</summary>
    public readonly OpusRangeEncoder.Checkpoint PsyCheckpoint = new();

    /// <summary>The checkpoint <c>celt_quant_coarse</c> spawns, reused per frame.</summary>
    public readonly OpusRangeEncoder.Checkpoint CoarseCheckpoint = new();
}

/// <summary>
/// The Opus encoder - <c>enc.c</c>.
/// </summary>
internal static class OpusEnc
{
    /// <summary><c>CELT_OVERLAP</c>.</summary>
    private const int CeltOverlap = 120;

    /// <summary><c>CELT_MAX_BANDS</c>.</summary>
    private const int MaxBands = OpusEncConstants.MaxBands;

    /// <summary><c>CELT_MAX_FINE_BITS</c>.</summary>
    private const int MaxFineBits = 8;

    /// <summary><c>CELT_MAX_FRAME_SIZE</c>.</summary>
    private const int MaxFrameSize = 960;

    /// <summary><c>CELT_POSTFILTER_MINPERIOD</c>.</summary>
    private const int PostfilterMinPeriod = 15;

    /// <summary><c>CELT_ENERGY_SILENCE</c>.</summary>
    private const float EnergySilence = -28.0f;

    /// <summary>
    /// <c>FLT_EPSILON</c> - the smallest value that makes a difference when added to one,
    /// which is NOT <see cref="float.Epsilon"/>.
    /// </summary>
    /// <remarks>
    /// C# names the smallest positive DENORMAL <c>float.Epsilon</c>, 1.4e-45, where C's
    /// <c>FLT_EPSILON</c> is the machine epsilon, 1.19e-7 - thirty-eight orders of magnitude
    /// apart. It is added to a band's root energy before that energy is INVERTED, so with the
    /// denormal a silent band inverted to infinity and normalising the band produced NaN. Every
    /// row of silent input disagreed with FFmpeg from the first packet.
    /// </remarks>
    private const float FltEpsilon = 1.1920928955078125e-07f;

    /// <summary><c>OPUS_BLOCK_SIZE(x)</c>, taking the index as a plain int.</summary>
    /// <remarks>
    /// <c>celt_frame_mdct</c> evaluates it at <c>f->size + 1</c>, one past the largest block
    /// size, to get the window length - so this cannot take the enum.
    /// </remarks>
    private static int OpusBlockSize(int index) => 2 * 15 * (1 << (index + 2));

    /// <summary><c>opus_rc_tell</c>, which the C derives from the fractional count.</summary>
    private static int Tell(OpusRangeEncoder rc) => (int)((rc.TellFrac() + 7) >> 3);

    // ────────────────────────────────────────────────────────────────────────
    // Extradata and the TOC byte
    // ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>opus_write_extradata</c>: the 19-byte OpusHead the container carries.
    /// </summary>
    /// <remarks>
    /// Nineteen bytes, written once at init. The two zeroed 16-bit fields are the output gain
    /// and, after the channel mapping byte, nothing - the C writes a default (zero) mapping,
    /// which means "one or two channels, in order".
    /// </remarks>
    internal static void OpusWriteExtradata(OpusEncContext s)
    {
        byte[] bs = s.ExtraData;

        "OpusHead"u8.CopyTo(bs);
        bs[8] = 0x1;
        bs[9] = (byte)s.Channels;
        bs[10] = (byte)(s.InitialPadding & 0xFF);
        bs[11] = (byte)((s.InitialPadding >> 8) & 0xFF);
        bs[12] = (byte)(s.SampleRate & 0xFF);
        bs[13] = (byte)((s.SampleRate >> 8) & 0xFF);
        bs[14] = (byte)((s.SampleRate >> 16) & 0xFF);
        bs[15] = (byte)((s.SampleRate >> 24) & 0xFF);
        bs[16] = 0x0;
        bs[17] = 0x0;
        bs[18] = 0x0; /* Default layout */
    }

    /// <summary>
    /// <c>toc_cfg</c>: the configuration number for a frame size, mode and bandwidth.
    /// </summary>
    /// <remarks>
    /// <c>[6][OPUS_MODE_NB][OPUS_BANDWITH_NB]</c> flattened; a zero means the combination is not
    /// a legal Opus packet. The first two rows have no SILK or hybrid entries at all, because
    /// neither mode codes a 2.5 or 5 ms frame.
    /// </remarks>
    private static ReadOnlySpan<byte> TocCfg =>
    [
        /*  Silk                    Hybrid                  Celt                    Layer     */
        /*  NB  MB  WB SWB  FB      NB  MB  WB SWB  FB      NB  MB  WB SWB  FB      Bandwidth */
           0,  0,  0,  0,  0,      0,  0,  0,  0,  0,     17,  0, 21, 25, 29,   /* 2.5 ms */
           0,  0,  0,  0,  0,      0,  0,  0,  0,  0,     18,  0, 22, 26, 30,   /*   5 ms */
           1,  5,  9,  0,  0,      0,  0,  0, 13, 15,     19,  0, 23, 27, 31,   /*  10 ms */
           2,  6, 10,  0,  0,      0,  0,  0, 14, 16,     20,  0, 24, 28, 32,   /*  20 ms */
           3,  7, 11,  0,  0,      0,  0,  0,  0,  0,      0,  0,  0,  0,  0,   /*  40 ms */
           4,  8, 12,  0,  0,      0,  0,  0,  0,  0,      0,  0,  0,  0,  0,   /*  60 ms */
    ];

    /// <summary>
    /// <c>opus_gen_toc</c>: the one or two bytes a packet starts with. Returns true when the
    /// packet cannot be coded at all, as the C returns 1.
    /// </summary>
    /// <remarks>
    /// The frame-count code in the low two bits is not the frame count: 0 means one frame, 1
    /// means two of equal size, 2 means two of different sizes and 3 means "read the next byte",
    /// which then carries the real count. <paramref name="fsizeNeeded"/> comes back set when the
    /// sizes have to be written out, and for the extended form it is the OR over every
    /// neighbouring pair rather than a single comparison.
    /// </remarks>
    internal static bool OpusGenToc(OpusEncContext s, Span<byte> toc, out int size,
                                    out bool fsizeNeeded)
    {
        int tmp = 0x0;
        bool extendedToc = false;
        int cfg = TocCfg[(s.Packet.FrameSize * 3 * 5) + ((int)s.Packet.Mode * 5)
                         + (int)s.Packet.Bandwidth];

        fsizeNeeded = false;
        size = 0;
        if (cfg == 0)
            return true;

        if (s.Packet.Frames == 2)
        {                                                                  /* 2 packets */
            if (s.Frame[0].FrameBits == s.Frame[1].FrameBits)
            {                                                              /* same size */
                tmp = 0x1;
            }
            else
            {                                                        /* different size */
                tmp = 0x2;
                fsizeNeeded = true;                 /* put frame sizes in the packet */
            }
        }
        else if (s.Packet.Frames > 2)
        {
            tmp = 0x3;
            extendedToc = true;
        }

        tmp |= (s.Channels > 1 ? 1 : 0) << 2;                        /* Stereo or mono */
        tmp |= (cfg - 1) << 3;                                  /* codec configuration */

        int at = 0;
        toc[at++] = (byte)tmp;

        if (extendedToc)
        {
            for (int i = 0; i < s.Packet.Frames - 1; i++)
                fsizeNeeded |= s.Frame[i].FrameBits != s.Frame[i + 1].FrameBits;

            tmp = (fsizeNeeded ? 1 : 0) << 7;                             /* vbr flag */
            tmp |= 0 << 6;                                            /* padding flag */
            tmp |= s.Packet.Frames;
            toc[at++] = (byte)tmp;
        }

        size = 1 + (extendedToc ? 1 : 0);
        return false;
    }

    // ────────────────────────────────────────────────────────────────────────
    // Input framing and the pre-emphasis filter
    // ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>celt_frame_setup_input</c>: fill one CELT frame's overlap and samples from the queue.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The frame popped first becomes the OVERLAP - the window's left half - and the subframes
    /// after it become the samples. The last subframe is PEEKED rather than popped, because the
    /// next frame needs it as its own overlap; that is what the C's comment means by "isn't
    /// popped off and freed yet".
    /// </para>
    /// <para>
    /// <b>The overlap copy is longer than the overlap buffer, and that is load-bearing.</b> The
    /// C copies <c>nb_samples</c> floats - 960 at the default delay - into
    /// <c>b->overlap</c>, which is 128 floats, so 832 of them land in <c>b->samples</c>, the
    /// field declared immediately after it. So the window's left half is the first 120 samples
    /// of the previous frame rather than its last 120, and the spill is then overwritten by the
    /// subframe loop below - unless <c>subframes</c> is zero, which only a silent frame at a
    /// smaller block size produces, and a silent frame never reaches the transform. Reproduced
    /// here by writing the head and the tail explicitly, which is the same memory without the
    /// out-of-bounds write.
    /// </para>
    /// <para>
    /// <b>The zero fill is indexed from the start of the buffer, not from the subframe.</b> The
    /// C writes <c>memset(&amp;b->samples[cur->nb_samples], 0, left)</c> inside the subframe
    /// loop, so a short frame clears bytes at the head of the buffer rather than after the
    /// samples it just copied. It only matters for the final, short frame of a stream, and it is
    /// FFmpeg's, so it is copied.
    /// </para>
    /// </remarks>
    internal static void CeltFrameSetupInput(OpusEncContext s, CeltFrame f)
    {
        int subframesize = s.FrameSize;
        int subframes = OpusBlockSize(s.Packet.FrameSize) / subframesize;

        OpusInputFrame cur = s.PsyCtx.TakeInput();

        for (int ch = 0; ch < f.Channels; ch++)
        {
            CeltBlock b = f.Block[ch];
            int head = Math.Min(cur.SampleCount, b.Overlap.Length);
            cur.Data[ch].AsSpan(0, head).CopyTo(b.Overlap);
            if (cur.SampleCount > head)
                cur.Data[ch].AsSpan(head, cur.SampleCount - head).CopyTo(b.Samples);
        }

        for (int sf = 0; sf < subframes; sf++)
        {
            cur = sf != subframes - 1
                ? s.PsyCtx.TakeInput()
                : s.PsyCtx.PeekInput(0) ?? throw new InvalidOperationException(
                    "The last subframe is not in the queue, so the next frame would have no "
                    + "overlap and the window would start from silence.");

            for (int ch = 0; ch < f.Channels; ch++)
            {
                CeltBlock b = f.Block[ch];
                int left = subframesize - cur.SampleCount;
                int len = Math.Min(subframesize, cur.SampleCount);
                cur.Data[ch].AsSpan(0, len).CopyTo(b.Samples.AsSpan(sf * subframesize));
                if (left > 0)
                    b.Samples.AsSpan(cur.SampleCount, left).Clear();
            }
        }
    }

    /// <summary>
    /// <c>celt_apply_preemph_filter</c>: the first-order difference the decoder undoes.
    /// </summary>
    /// <remarks>
    /// <b>The last subframe does not update the running coefficient.</b> The overlap filtered at
    /// the top of the next frame is the same audio as this frame's last subframe, so advancing
    /// the coefficient past it would filter those samples twice. The C says as much in one line
    /// and the condition is the whole of the mechanism.
    /// </remarks>
    internal static void CeltApplyPreemphFilter(OpusEncContext s, CeltFrame f)
    {
        int subframesize = s.FrameSize;
        int subframes = OpusBlockSize(s.Packet.FrameSize) / subframesize;
        float c = CeltTables.DeemphWeights[0];

        /* Filter overlap */
        for (int ch = 0; ch < f.Channels; ch++)
        {
            CeltBlock b = f.Block[ch];
            float m = b.EmphCoeff;
            for (int i = 0; i < CeltOverlap; i++)
            {
                float sample = b.Overlap[i];
                b.Overlap[i] = sample - m;
                m = sample * c;
            }
            b.EmphCoeff = m;
        }

        /* Filter the samples but do not update the last subframe's coeff - overlap ^^^ */
        for (int sf = 0; sf < subframes; sf++)
        {
            for (int ch = 0; ch < f.Channels; ch++)
            {
                CeltBlock b = f.Block[ch];
                float m = b.EmphCoeff;
                for (int i = 0; i < subframesize; i++)
                {
                    float sample = b.Samples[(sf * subframesize) + i];
                    b.Samples[(sf * subframesize) + i] = sample - m;
                    m = sample * c;
                }
                if (sf != subframes - 1)
                    b.EmphCoeff = m;
            }
        }
    }

    // ────────────────────────────────────────────────────────────────────────
    // The transform
    // ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>celt_frame_mdct</c>: window, transform, and normalise each band to unit energy.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two windowing paths. A TRANSIENT frame is cut into <c>blocks</c> short transforms, each
    /// windowed against the previous block's tail, and their coefficients are INTERLEAVED into
    /// one buffer - that is what the output stride is for. A non-transient frame is one
    /// transform at the frame's own size, with a flat top: the window rises over the overlap,
    /// sits at one across the middle, and falls over the last 120 samples.
    /// </para>
    /// <para>
    /// The band energies come out of here, not out of the psy model: each band is divided by its
    /// own root energy, so what reaches the PVQ is a unit vector per band, and the energy is
    /// coded separately as a logarithm. <c>FLT_EPSILON</c> is added before the division because
    /// a silent band would otherwise divide by zero.
    /// </para>
    /// </remarks>
    internal static void CeltFrameMdct(OpusEncContext s, CeltFrame f)
    {
        Span<float> win = s.Scratch.AsSpan(0, 1920);
        Span<float> temp = s.Scratch.AsSpan(1920);
        ReadOnlySpan<float> windowPadded = CeltTables.WindowPadded;
        ReadOnlySpan<float> window = windowPadded[8..];

        if (f.Transient != 0)
        {
            for (int ch = 0; ch < f.Channels; ch++)
            {
                CeltBlock b = f.Block[ch];
                Span<float> src1 = b.Overlap;
                for (int t = 0; t < f.Blocks; t++)
                {
                    Span<float> src2 = b.Samples.AsSpan(CeltOverlap * t);
                    VectorFmul(win, src1, window, 128);
                    VectorFmulReverse(win[CeltOverlap..], src2, windowPadded, 128);
                    src1 = src2;
                    (s.Tx[0] ?? throw NoTransform()).Transform(
                        b.Coeffs.AsSpan(t), win[..240], f.Blocks);
                }
            }
        }
        else
        {
            int blkLen = OpusBlockSize(f.Size), wlen = OpusBlockSize(f.Size + 1);
            int rwin = blkLen - CeltOverlap, lapDst = (wlen - blkLen - CeltOverlap) >> 1;
            s.Scratch.AsSpan(0, wlen).Clear();
            for (int ch = 0; ch < f.Channels; ch++)
            {
                CeltBlock b = f.Block[ch];

                /* Overlap */
                VectorFmul(temp, b.Overlap, window, 128);
                temp[..CeltOverlap].CopyTo(s.Scratch.AsSpan(lapDst));

                /* Samples, flat top window */
                b.Samples.AsSpan(0, rwin).CopyTo(s.Scratch.AsSpan(lapDst + CeltOverlap));

                /* Samples, windowed */
                VectorFmulReverse(temp, b.Samples.AsSpan(rwin), windowPadded, 128);
                temp[..CeltOverlap].CopyTo(s.Scratch.AsSpan(lapDst + blkLen));

                (s.Tx[f.Size] ?? throw NoTransform()).Transform(
                    b.Coeffs.AsSpan(0, blkLen), s.Scratch.AsSpan(0, wlen));
            }
        }

        ReadOnlySpan<byte> freqBands = CeltTables.FreqBands;
        ReadOnlySpan<byte> freqRange = CeltTables.FreqRange;
        ReadOnlySpan<float> meanEnergy = CeltTables.MeanEnergy;

        for (int ch = 0; ch < f.Channels; ch++)
        {
            CeltBlock block = f.Block[ch];
            for (int i = 0; i < MaxBands; i++)
            {
                float ener = 0.0f;
                int bandOffset = freqBands[i] << f.Size;
                int bandSize = freqRange[i] << f.Size;
                Span<float> coeffs = block.Coeffs.AsSpan(bandOffset);

                for (int j = 0; j < bandSize; j++)
                    ener += coeffs[j] * coeffs[j];

                block.LinEnergy[i] = MathF.Sqrt(ener) + FltEpsilon;
                ener = 1.0f / block.LinEnergy[i];

                for (int j = 0; j < bandSize; j++)
                    coeffs[j] *= ener;

                block.Energy[i] = MathF.Log2(block.LinEnergy[i]) - meanEnergy[i];

                /* CELT_ENERGY_SILENCE is what the decoder uses and its not -infinity */
                block.Energy[i] = Math.Max(block.Energy[i], EnergySilence);
            }
        }
    }

    private static InvalidOperationException NoTransform() =>
        new("The forward transforms have not been created; OpusEncodeInit creates them.");

    // ────────────────────────────────────────────────────────────────────────
    // Time-frequency resolution and the pitch filter
    // ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>celt_enc_tf</c>: write the per-band time-frequency changes, then RESOLVE them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The first band costs two or four bits and every band after it four or five - the first is
    /// an absolute flag and the rest are differences from it, so they are cheaper. A band is
    /// only coded while there is budget left for it, which is why the loop tests the budget
    /// rather than assuming it.
    /// </para>
    /// <para>
    /// The second loop REPLACES each flag with the table's value for it. After this function
    /// <c>tf_change</c> is no longer a flag but a resolution shift, which is what the band
    /// coder reads - and the psy model's search set the flags, so this is where the two meet.
    /// </para>
    /// </remarks>
    internal static void CeltEncTf(CeltFrame f, OpusRangeEncoder rc)
    {
        int tfSelect = 0, diff = 0, tfChanged = 0;
        int bits = f.Transient != 0 ? 2 : 4;

        int tfSelectNeeded = f.Size != 0 && Tell(rc) + bits + 1 <= f.FrameBits ? 1 : 0;

        for (int i = f.StartBand; i < f.EndBand; i++)
        {
            if (Tell(rc) + bits + tfSelectNeeded <= f.FrameBits)
            {
                int tbit = (diff ^ 1) == f.TfChange[i] ? 1 : 0;
                rc.EncodeLog(tbit, (uint)bits);
                diff ^= tbit;
                tfChanged |= diff;
            }
            bits = f.Transient != 0 ? 4 : 5;
        }

        ReadOnlySpan<sbyte> tf = CeltTables.TfSelect;
        int tfBase = (f.Size * 8) + (f.Transient != 0 ? 4 : 0);

        if (tfSelectNeeded != 0 && tf[tfBase + tfChanged] != tf[tfBase + 2 + tfChanged])
        {
            rc.EncodeLog(f.TfSelect, 1);
            tfSelect = f.TfSelect;
        }

        for (int i = f.StartBand; i < f.EndBand; i++)
            f.TfChange[i] = tf[tfBase + (tfSelect * 2) + f.TfChange[i]];
    }

    /// <summary>
    /// <c>celt_enc_quant_pfilter</c>: code the pitch filter's parameters, then rebuild the
    /// coefficients from what was actually coded.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every parameter is read back from its coded form rather than used as it arrived - the
    /// octave is clamped to six, the period to what its octave can express, the gain to one of
    /// eight steps of 3/32 - because the decoder will only ever see the coded value. The gains
    /// written into the blocks at the end come from <c>gain</c> AFTER it was quantised.
    /// </para>
    /// <para>
    /// <b>The period is written out before it is clamped.</b> The C computes <c>txval</c>, then
    /// writes <c>period</c>, the original, into the raw bits. The two agree for every period the
    /// encoder produces, since the psy model never sets the pitch filter on at all, but the
    /// order is FFmpeg's and is preserved.
    /// </para>
    /// <para>
    /// The coefficients are written to BOTH blocks unconditionally, mono or not; the C indexes
    /// <c>f->block[i]</c> for <c>i</c> in 0..1 without consulting the channel count.
    /// </para>
    /// </remarks>
    internal static void CeltEncQuantPfilter(OpusRangeEncoder rc, CeltFrame f)
    {
        float gain = f.PfGain;
        int txval, octave = f.PfOctave, period = f.PfPeriod, tapset = f.PfTapset;

        rc.EncodeLog(f.Pfilter, 1);
        if (f.Pfilter == 0)
            return;

        /* Octave */
        txval = Math.Min(octave, 6);
        rc.EncodeUint((uint)txval, 6);
        octave = txval;
        /* Period */
        txval = Math.Clamp(period - (16 << octave) + 1, 0, (1 << (4 + octave)) - 1);
        rc.PutRaw((uint)period, (uint)(4 + octave));
        period = txval + (16 << octave) - 1;
        /* Gain */
        txval = Math.Min((int)(gain / 0.09375f) - 1, 7);
        rc.PutRaw((uint)txval, 3);
        gain = 0.09375f * (txval + 1);
        /* Tapset */
        if (Tell(rc) + 2 <= f.FrameBits)
            rc.EncodeCdf(tapset, CeltTables.ModelTapset);
        else
            tapset = 0;

        /* Finally create the coeffs */
        ReadOnlySpan<float> taps = CeltTables.PostfilterTaps;
        for (int i = 0; i < 2; i++)
        {
            CeltBlock block = f.Block[i];

            block.PfPeriodNew = Math.Max(period, PostfilterMinPeriod);
            block.PfGainsNew[0] = gain * taps[(tapset * 3) + 0];
            block.PfGainsNew[1] = gain * taps[(tapset * 3) + 1];
            block.PfGainsNew[2] = gain * taps[(tapset * 3) + 2];
        }
    }

    // ────────────────────────────────────────────────────────────────────────
    // Energy quantisation
    // ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>exp_quant_coarse</c>: code the band energies to within a bit, in one of two
    /// prediction modes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// INTER is differential coding against the previous frame, weighted by <c>alpha</c>, with
    /// <c>beta</c> carrying part of this frame's error forward across bands. INTRA drops the
    /// time prediction entirely - <c>alpha</c> is zero - which costs more bits but does not
    /// depend on a frame the decoder may not have.
    /// </para>
    /// <para>
    /// There are FOUR coding paths and the budget picks between them: a full Laplace symbol
    /// while fifteen bits remain, a three-value model while two do, a single bit while one does,
    /// and below that nothing is written and the value is assumed to be -1. The last of those is
    /// not an error path - a band past the budget is simply predicted.
    /// </para>
    /// <para>
    /// <c>error_energy</c> is what is left over, and <c>celt_quant_fine</c> spends the leftover
    /// bits narrowing it.
    /// </para>
    /// </remarks>
    internal static void ExpQuantCoarse(OpusRangeEncoder rc, CeltFrame f,
                                        float[][] lastEnergy, int intra)
    {
        float alpha, beta;
        Span<float> prev = [0, 0];
        int modelBase = (f.Size * 84) + (intra != 0 ? 42 : 0);
        ReadOnlySpan<byte> pmod = CeltTables.CoarseEnergyDist[modelBase..];

        /* Inter is really just differential coding */
        if (Tell(rc) + 3 <= f.FrameBits)
            rc.EncodeLog(intra, 3);
        else
            intra = 0;

        if (intra != 0)
        {
            alpha = 0.0f;
            beta = 1.0f - (4915.0f / 32768.0f);
        }
        else
        {
            alpha = CeltTables.AlphaCoef[f.Size];
            beta = CeltTables.BetaCoef[f.Size];
        }

        for (int i = f.StartBand; i < f.EndBand; i++)
        {
            for (int ch = 0; ch < f.Channels; ch++)
            {
                CeltBlock block = f.Block[ch];
                int left = f.FrameBits - Tell(rc);
                float last = Math.Max(-9.0f, lastEnergy[ch][i]);
                float diff = block.Energy[i] - prev[ch] - (last * alpha);
                int qEn = (int)MathF.Round(diff, MidpointRounding.ToEven);
                if (left >= 15)
                {
                    rc.EncodeLaplace(ref qEn, (uint)(pmod[i << 1] << 7),
                                     pmod[(i << 1) + 1] << 6);
                }
                else if (left >= 2)
                {
                    qEn = Math.Clamp(qEn, -1, 1);
                    rc.EncodeCdf((2 * qEn) + (3 * (qEn < 0 ? 1 : 0)),
                                 CeltTables.ModelTapset);
                }
                else if (left >= 1)
                {
                    qEn = Math.Clamp(qEn, -1, 0);
                    rc.EncodeLog(qEn & 1, 1);
                }
                else
                {
                    qEn = -1;
                }

                block.ErrorEnergy[i] = qEn - diff;
                prev[ch] += beta * qEn;
            }
        }
    }

    /// <summary>
    /// <c>celt_quant_coarse</c>: try both prediction modes and keep the cheaper one.
    /// </summary>
    /// <remarks>
    /// Intra is coded first and measured, the coder is rolled back, inter is coded and measured,
    /// and intra is coded a THIRD time if it won - the C's comment on that branch is "Unlikely".
    /// Rolling back means restoring the whole coder including its output buffer, which is why
    /// the checkpoint is a copy of the context rather than a bit position.
    /// </remarks>
    internal static void CeltQuantCoarse(OpusEncContext s, CeltFrame f, OpusRangeEncoder rc,
                                         float[][] lastEnergy)
    {
        uint inter, intra;
        OpusRangeEncoder.Checkpoint checkpoint = s.CoarseCheckpoint;
        rc.Save(checkpoint);

        ExpQuantCoarse(rc, f, lastEnergy, 1);
        intra = rc.BitsSince(checkpoint);

        rc.Restore(checkpoint);

        ExpQuantCoarse(rc, f, lastEnergy, 0);
        inter = rc.BitsSince(checkpoint);

        if (inter > intra)
        { /* Unlikely */
            rc.Restore(checkpoint);
            ExpQuantCoarse(rc, f, lastEnergy, 1);
        }
    }

    /// <summary>
    /// <c>celt_quant_fine</c>: spend the bits the allocator reserved narrowing each band's
    /// energy error.
    /// </summary>
    /// <remarks>
    /// The floor is written in double because the C calls <c>floor</c> rather than
    /// <c>floorf</c>, but <b>it makes no difference and the control proved it</b>: widening a
    /// float is exact, and the floor of an exactly-represented value is the same in either
    /// precision, so <c>MathF.Floor</c> passed every row. It is kept in double to read as the
    /// C does. These are RAW bits, written outside the range coder, so they cost exactly
    /// <c>fine_bits</c> each.
    /// </remarks>
    internal static void CeltQuantFine(CeltFrame f, OpusRangeEncoder rc)
    {
        for (int i = f.StartBand; i < f.EndBand; i++)
        {
            if (f.FineBits[i] == 0)
                continue;
            for (int ch = 0; ch < f.Channels; ch++)
            {
                CeltBlock block = f.Block[ch];
                int lim = 1 << f.FineBits[i];
                float diff = 0.5f - block.ErrorEnergy[i];
                int quant = Math.Clamp((int)Math.Floor((double)(diff * lim)), 0, lim - 1);
                rc.PutRaw((uint)quant, (uint)f.FineBits[i]);
                float offset = 0.5f - ((quant + 0.5f) * (1 << (14 - f.FineBits[i])) / 16384.0f);
                block.ErrorEnergy[i] -= offset;
            }
        }
    }

    /// <summary>
    /// <c>celt_quant_final</c>: hand out whatever bits are still unspent, one per band per
    /// channel, in two priority passes.
    /// </summary>
    /// <remarks>
    /// One bit says which side of its current estimate the true energy is on. The loop stops as
    /// soon as fewer bits remain than there are channels, so an odd bit is not spent on one
    /// channel of a stereo pair - both get one or neither does.
    /// </remarks>
    internal static void CeltQuantFinal(OpusEncContext s, OpusRangeEncoder rc, CeltFrame f)
    {
        for (int priority = 0; priority < 2; priority++)
        {
            for (int i = f.StartBand;
                 i < f.EndBand && f.FrameBits - Tell(rc) >= f.Channels;
                 i++)
            {
                if (f.FinePriority[i] != priority || f.FineBits[i] >= MaxFineBits)
                    continue;
                for (int ch = 0; ch < f.Channels; ch++)
                {
                    CeltBlock block = f.Block[ch];
                    float err = block.ErrorEnergy[i];
                    float offset = 0.5f * (1 << (14 - f.FineBits[i] - 1)) / 16384.0f;
                    int sign = MathF.Abs(err + offset) < MathF.Abs(err - offset) ? 1 : 0;
                    rc.PutRaw((uint)sign, 1);
                    block.ErrorEnergy[i] -= offset * (1 - (2 * sign));
                }
            }
        }
    }

    // ────────────────────────────────────────────────────────────────────────
    // One CELT frame
    // ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>celt_encode_frame</c>: everything one frame of the packet needs, in order.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The range coder is initialised TWICE and the transform may run twice.</b> The first
    /// pass exists only so the psy model's searches have a coder to price against; once they
    /// have decided, the coder is reset and the frame is written for real. And the model returns
    /// true when it changed the transient flag, which changes the block count and so invalidates
    /// the coefficients - hence the loop around the transform.
    /// </para>
    /// <para>
    /// A SILENT frame writes a single fifteen-bit flag and zeroes the remembered energy, so the
    /// next frame's differential prediction starts from nothing. It does not even write that
    /// much if the budget is under sixteen bits.
    /// </para>
    /// <para>
    /// The last loop is what makes the prediction work: what is remembered is the energy the
    /// DECODER will reconstruct - what was coded plus the error that was coded after it - not
    /// the energy that was measured.
    /// </para>
    /// </remarks>
    internal static void CeltEncodeFrame(OpusEncContext s, OpusRangeEncoder rc, CeltFrame f,
                                         int index)
    {
        rc.Reset();

        OpusEncPsy.PsyCeltFrameInit(s.PsyCtx, f, index);

        CeltFrameSetupInput(s, f);

        if (f.Silence != 0)
        {
            if (f.FrameBits >= 16)
                rc.EncodeLog(1, 15); /* Silence (if using explicit signalling) */
            for (int ch = 0; ch < s.Channels; ch++)
                Array.Clear(s.LastQuantizedEnergy[ch]);
            return;
        }

        /* Filters */
        CeltApplyPreemphFilter(s, f);
        if (f.Pfilter != 0)
        {
            rc.EncodeLog(0, 15);
            CeltEncQuantPfilter(rc, f);
        }

        /* Transform */
        CeltFrameMdct(s, f);

        /* Need to handle transient/non-transient switches at any point during analysis */
        while (OpusEncPsy.PsyCeltFrameProcess(s.PsyCtx, f, index, s.Pvq, s.PsyDump,
                                              s.PsyCheckpoint))
            CeltFrameMdct(s, f);

        rc.Reset();

        /* Silence */
        rc.EncodeLog(0, 15);

        /* Pitch filter */
        if (f.StartBand == 0 && Tell(rc) + 16 <= f.FrameBits)
            CeltEncQuantPfilter(rc, f);

        /* Transient flag */
        if (f.Size != 0 && Tell(rc) + 3 <= f.FrameBits)
            rc.EncodeLog(f.Transient, 3);

        /* Main encoding */
        CeltQuantCoarse(s, f, rc, s.LastQuantizedEnergy);
        CeltEncTf(f, rc);
        CeltDecoder.BitAllocEncode(f, rc);
        CeltQuantFine(f, rc);
        CeltDecoder.QuantBandsEncode(f, rc, s.Pvq);

        /* Anticollapse bit */
        if (f.AnticollaspeNeeded != 0)
            rc.PutRaw((uint)f.Anticollapse, 1);

        /* Final per-band energy adjustments from leftover bits */
        CeltQuantFinal(s, rc, f);

        for (int ch = 0; ch < f.Channels; ch++)
        {
            CeltBlock block = f.Block[ch];
            for (int i = 0; i < MaxBands; i++)
                s.LastQuantizedEnergy[ch][i] = block.Energy[i] + block.ErrorEnergy[i];
        }
    }

    // ────────────────────────────────────────────────────────────────────────
    // The packet
    // ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>write_opuslacing</c>: one frame length, in Opus's one-or-two-byte form.
    /// </summary>
    /// <remarks>
    /// A length under 252 is one byte. Above that the first byte is 252 plus the remainder's low
    /// two bits and the second is the rest divided by four, which is why the first byte is
    /// computed by subtracting the value rounded UP to a multiple of four.
    /// </remarks>
    internal static int WriteOpuslacing(Span<byte> dst, int v)
    {
        dst[0] = (byte)Math.Min(v - FFAlign(v - 255, 4), v);
        dst[1] = (byte)((v - dst[0]) >> 2);
        return 1 + (v >= 252 ? 1 : 0);
    }

    /// <summary><c>FFALIGN</c>.</summary>
    private static int FFAlign(int x, int a) => (x + a - 1) & ~(a - 1);

    /// <summary>
    /// <c>opus_packet_assembler</c>: the TOC byte, the frame lengths if they are needed, then
    /// each frame's range-coded bytes end to end.
    /// </summary>
    /// <remarks>
    /// <b>The TOC's return value is discarded here, as it is in the C.</b> A packet whose mode,
    /// bandwidth and frame size do not map to a configuration number cannot be written at all,
    /// and <c>opus_gen_toc</c> says so by returning 1 - but this caller does not look, so the
    /// packet would start with a zero byte. Preserved rather than hardened, because changing it
    /// would be a different encoder.
    /// </remarks>
    internal static int OpusPacketAssembler(OpusEncContext s, byte[] packet)
    {
        /* Write toc */
        _ = OpusGenToc(s, packet, out int offset, out bool fsizeNeeded);

        /* Frame sizes if needed */
        if (fsizeNeeded)
        {
            for (int i = 0; i < s.Packet.Frames - 1; i++)
                offset += WriteOpuslacing(packet.AsSpan(offset), s.Frame[i].FrameBits >> 3);
        }

        /* Packets */
        for (int i = 0; i < s.Packet.Frames; i++)
        {
            s.Rc[i].Finish(packet.AsSpan(offset), s.Frame[i].FrameBits >> 3);
            offset += s.Frame[i].FrameBits >> 3;
        }

        return offset;
    }

    /// <summary>
    /// <c>spawn_empty_frame</c>: a frame of silence, used as the first frame's overlap and as
    /// padding behind the last real one.
    /// </summary>
    internal static OpusInputFrame SpawnEmptyFrame(OpusEncContext s)
    {
        var data = new float[OpusEncConstants.MaxChannels][];
        for (int i = 0; i < data.Length; i++)
            data[i] = new float[s.FrameSize];

        return new OpusInputFrame { Data = data, SampleCount = s.FrameSize };
    }

    /// <summary>
    /// <c>opus_encode_frame</c>: take one input frame, and emit a packet when the model has
    /// grouped enough of them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Returns the packet's length in bytes, or zero when the encoder has swallowed the frame
    /// and wants more - which is the C's <c>*got_packet_ptr</c> left at zero rather than an
    /// error. A null <paramref name="frame"/> is the flush.
    /// </para>
    /// <para>
    /// <b>The padding count can go negative and that is not a bug.</b> The C says so in a
    /// comment: it is the difference between what the chosen frame size needs and what is
    /// queued, and only a positive difference is padded. It is also the one place the queue's
    /// own length is read, which is why the C's <c>bufqueue.available</c> appears here as the
    /// queue count.
    /// </para>
    /// <para>
    /// NOT PORTED, because they belong to the container rather than to the codec: the frame
    /// queue's timestamp and duration bookkeeping (<c>ff_af_queue_add</c>/<c>_remove</c>, kept
    /// here only as the sample counter the flush condition reads) and the
    /// <c>AV_PKT_DATA_SKIP_SAMPLES</c> side data that tells a demuxer how much of the last
    /// packet is padding.
    /// </para>
    /// </remarks>
    internal static int OpusEncodeFrame(OpusEncContext s, OpusInputFrame? frame, byte[] packet)
    {
        if (frame != null)
        { /* Add new frame to queue */
            s.RemainingSamples += frame.SampleCount;
            s.FrameNum++;
            s.PsyCtx.InputQueue.Add(frame);
        }
        else
        {
            OpusEncPsy.PsySignalEof(s.PsyCtx);
            if (s.RemainingSamples == 0 || s.FrameNum == 0)
                return 0; /* We've been flushed and there's nothing left to encode */
        }

        /* Run the psychoacoustic system */
        if (OpusEncPsy.PsyProcess(s.PsyCtx, ref s.Packet))
            return 0;

        int frameSize = OpusBlockSize(s.Packet.FrameSize);

        if (frame == null)
        {
            /* This can go negative, that's not a problem, we only pad if positive */
            int padEmpty = (s.Packet.Frames * (frameSize / s.FrameSize))
                           - s.PsyCtx.InputQueue.Count + 1;
            /* Pad with empty 2.5 ms frames to whatever framesize was decided,
             * this should only happen at the very last flush frame. */
            for (int i = 0; i < padEmpty; i++)
                s.PsyCtx.InputQueue.Add(SpawnEmptyFrame(s));
        }

        for (int i = 0; i < s.Packet.Frames; i++)
            CeltEncodeFrame(s, s.Rc[i], s.Frame[i], i);

        /* Assemble packet */
        int size = OpusPacketAssembler(s, packet);

        /* Update the psychoacoustic system */
        OpusEncPsy.PsyPostencodeUpdate(s.PsyCtx, s.Frame);

        /* Remove samples from queue */
        s.RemainingSamples = Math.Max(0, s.RemainingSamples - (s.Packet.Frames * frameSize));

        return size;
    }

    /// <summary>
    /// The largest packet <see cref="OpusEncodeFrame"/> can write, which is the C's
    /// <c>alloc_size</c> at its widest: every frame's bytes, plus the worst-case TOC and two
    /// length bytes per frame.
    /// </summary>
    internal static int MaxPacketSize =>
        (OpusEncConstants.MaxFramesPerPacket * (OpusRangeEncoder.MaxFrameSize + 1))
        + 2 + (OpusEncConstants.MaxFramesPerPacket * 2);

    // ────────────────────────────────────────────────────────────────────────
    // Init and teardown
    // ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>opus_encode_init</c>: decide the frame size and the bit rate, build the transforms and
    /// the per-frame state, and prime the queue with one frame of silence.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The frame size is the encoder's to choose, not the caller's.</b> It comes from the
    /// configured delay, rounded DOWN to a CELT block size and capped at 960 samples, and every
    /// frame submitted afterwards must carry exactly that many samples.
    /// </para>
    /// <para>
    /// <b>The transform scale is 68 shifted by the block index</b>, and the C's own comment
    /// admits it does not know why: "I have no idea why a base scaling factor of 68 works, could
    /// be the twiddles". It is copied exactly, including the direction of the shift - the
    /// SHORTEST block gets the LARGEST scale.
    /// </para>
    /// <para>
    /// An out-of-range bit rate is CLAMPED rather than refused, with a message, which is
    /// FFmpeg's behaviour; a zero bit rate means "choose one", and the choice counts coupled
    /// streams at 96 kbps and uncoupled channels at 48.
    /// </para>
    /// </remarks>
    internal static void OpusEncodeInit(OpusEncContext s)
    {
        int maxDelaySamples = (int)(s.Options.MaxDelayMs * s.SampleRate) / 1000;
        s.FrameSize = OpusBlockSize(Math.Min(
            OpusEncConstants.SamplesToBlockSize(maxDelaySamples),
            (int)CeltBlockSize.Block960));
        if (s.Options.SubmitSteps)
            s.FrameSize = CeltOverlap;
        /* Initial padding will change if SILK is ever supported */
        s.InitialPadding = 120;

        // ff_af_queue_init seeds remaining_samples with the padding rather than with zero, so
        // the queue holds 120 samples the caller never submitted - and the flush path tests
        // exactly that count. Without it the encoder declines to emit its last packet.
        s.RemainingSamples = s.InitialPadding;

        if (s.BitRate == 0)
        {
            int coupled = CeltTables.DefaultCoupledStreams[s.Channels - 1];
            s.BitRate = (coupled * 96000L) + ((s.Channels - (coupled * 2)) * 48000L);
        }
        else if (s.BitRate < 6000 || s.BitRate > 255000L * s.Channels)
        {
            s.BitRate = Math.Clamp(s.BitRate, 6000, 255000L * s.Channels);
        }

        /* Extradata */
        s.ExtraData = new byte[19];
        OpusWriteExtradata(s);

        for (int i = 0; i < OpusEncConstants.BlockSizeCount; i++)
        {
            float scale = 68 << (OpusEncConstants.BlockSizeCount - 1 - i);
            s.Tx[i] = Dsp.Tx.TxMdct.Create(15 << (i + 3), inverse: false, full: false, scale);
        }

        /* Zero out previous energy (matters for inter first frame) */
        for (int ch = 0; ch < s.Channels; ch++)
            Array.Clear(s.LastQuantizedEnergy[ch]);

        /* Allocate an empty frame to use as overlap for the first frame of audio */
        s.PsyCtx.InputQueue.Add(SpawnEmptyFrame(s));

        s.PsyCtx.Channels = s.Channels;
        s.PsyCtx.SampleRate = s.SampleRate;
        s.PsyCtx.BitRate = s.BitRate;
        s.PsyCtx.Options = s.Options;
        OpusEncPsy.PsyInit(s.PsyCtx);

        /* Frame structs and range coder buffers */
        int maxFrames = (int)MathF.Ceiling(Math.Min(s.Options.MaxDelayMs, 120.0f) / 2.5f);
        s.Frame = new CeltFrame[maxFrames];
        s.Rc = new OpusRangeEncoder[maxFrames];

        for (int i = 0; i < maxFrames; i++)
        {
            s.Frame[i] = new CeltFrame
            {
                Seed = 0,
                ApplyPhaseInv = s.Options.ApplyPhaseInv,
            };
            s.Rc[i] = new OpusRangeEncoder();
        }
    }

    /// <summary>
    /// <c>opus_encode_end</c>: NOT PORTED, and nothing is left for it to do.
    /// </summary>
    /// <remarks>
    /// The C function frees the transforms, the PVQ context, the float DSP, the frame and coder
    /// arrays and the queued frames, and closes the frame queue - all of which the garbage
    /// collector handles. It is recorded as diverged in the port checklist rather than written
    /// as an empty method, so nothing calls a function that does nothing.
    /// </remarks>

    // ────────────────────────────────────────────────────────────────────────
    // The float DSP calls, which the C reaches through AVFloatDSPContext
    // ────────────────────────────────────────────────────────────────────────

    /// <summary><c>vector_fmul_c</c>: <c>dst[i] = src0[i] * src1[i]</c>.</summary>
    private static void VectorFmul(Span<float> dst, ReadOnlySpan<float> src0,
                                   ReadOnlySpan<float> src1, int len)
    {
        for (int i = 0; i < len; i++)
            dst[i] = src0[i] * src1[i];
    }

    /// <summary>
    /// <c>vector_fmul_reverse_c</c>: <c>dst[i] = src0[i] * src1[len-1-i]</c>.
    /// </summary>
    /// <remarks>
    /// <b>The source may be shorter than the length, and the C reads past it.</b> The transient
    /// path windows the last short block against <c>samples + 840</c> for 128 samples out of a
    /// 960-sample buffer, so the C reads eight floats beyond it - into the next fields of its
    /// own struct. The eight are multiplied by the window's zero head, so they contribute
    /// nothing; this reads them as zeroes instead, which is the same arithmetic without the
    /// out-of-bounds read.
    /// </remarks>
    private static void VectorFmulReverse(Span<float> dst, ReadOnlySpan<float> src0,
                                          ReadOnlySpan<float> src1, int len)
    {
        for (int i = 0; i < len; i++)
        {
            float s0 = i < src0.Length ? src0[i] : 0.0f;
            dst[i] = s0 * src1[len - 1 - i];
        }
    }
}
