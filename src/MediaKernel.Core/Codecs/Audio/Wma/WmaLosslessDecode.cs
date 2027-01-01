// WMA Lossless: init, the header parsers and the filter stack.
//
// Every arithmetic function here runs `unchecked`, deliberately. The C casts to `unsigned` inside
// its accumulations - `pred += (uint32_t)prevvalues[i] * coeffs[i]` - which makes the wrap-around
// defined behaviour and part of the format. C# int arithmetic wraps the same way under
// `unchecked`, and a checked build would throw on a perfectly valid stream.

using System;
using System.Runtime.InteropServices;
using MediaKernel.Core.Codecs.MpegVideo;

namespace MediaKernel.Core.Codecs.Audio.Wma;

/// <summary>The WMA Lossless decoder.</summary>
public sealed partial class WmaLosslessDecoder
{
    private readonly WmaLosslessContext s = new();
    private PutBitContext reservoir = null!;
    private GetBitContext gb;
    private GetBitContext pgb;

    public int SampleRate => s.SampleRate;

    public int Channels => s.NumChannels;

    /// <summary>The WAVEFORMATEXTENSIBLE channel mask from the extradata, or zero.</summary>
    public uint ChannelMask { get; private set; }

    public int SamplesPerFrame => s.SamplesPerFrame;

    /// <summary>16 or 24. The output is s16 for 16 and s32-holding-24 for 24.</summary>
    public int BitsPerSample => s.BitsPerSample;

    /// <summary><c>WMASIGN</c>: the sign of a value as -1, 0 or 1.</summary>
    private static int WmaSign(int x) => (x > 0 ? 1 : 0) - (x < 0 ? 1 : 0);

    /// <summary><c>av_log2</c>.</summary>
    private static int Log2(int value)
    {
        int result = 0;
        while ((value >>= 1) != 0) result++;
        return result;
    }

    /// <summary><c>av_ceil_log2</c>.</summary>
    private static int CeilLog2(int value) => value <= 1 ? 0 : Log2(value - 1) + 1;

    /// <summary><c>FFALIGN</c>.</summary>
    private static int Align(int value, int to) => (value + to - 1) / to * to;

    /// <summary><c>decode_init</c>.</summary>
    public void Initialize(ReadOnlySpan<byte> extradata, int sampleRate, int containerChannels,
                           int blockAlign)
    {
        if (blockAlign <= 0 || blockAlign > (1 << 21))
            throw new InvalidOperationException(
                $"wmalossless: block_align is {blockAlign}, which the C rejects. It is the packet "
              + "size and log2_frame_size is derived from it.");

        if (extradata.Length < 18)
            throw new NotSupportedException(
                $"wmalossless: {extradata.Length} bytes of extradata, under the 18 this decoder "
              + "needs. FFmpeg reports anything shorter as a missing feature.");

        s.BlockAlign = blockAlign;
        s.SampleRate = sampleRate;

        s.BitsPerSample = extradata[0] | (extradata[1] << 8);
        uint channelMask = (uint)(extradata[2] | (extradata[3] << 8)
                                | (extradata[4] << 16) | (extradata[5] << 24));
        ChannelMask = channelMask;
        s.DecodeFlags = extradata[14] | (extradata[15] << 8);

        if (s.BitsPerSample is not (16 or 24))
            throw new InvalidOperationException(
                $"wmalossless: {s.BitsPerSample} bits per sample. The format carries 16 or 24 and "
              + "the two take different code paths - 16 reinterprets the LMS history as "
              + "half-width slots - so there is nothing sensible to do with another depth.");

        s.NumChannels = channelMask != 0
            ? System.Numerics.BitOperations.PopCount(channelMask)
            : containerChannels;

        if (s.NumChannels <= 0 || s.NumChannels > WmaLosslessLimits.MaxChannels)
            throw new NotSupportedException(
                $"wmalossless: {s.NumChannels} channels, outside 1.."
              + WmaLosslessLimits.MaxChannels + ".");

        s.LfeChannel = -1;
        if ((channelMask & 8) != 0)
        {
            for (uint mask = 1; mask < 16; mask <<= 1)
                if ((channelMask & mask) != 0)
                    ++s.LfeChannel;
        }

        s.MaxFrameSize = WmaLosslessLimits.MaxFrameSize * s.NumChannels;
        s.FrameData = new byte[s.MaxFrameSize + 64];

        s.Log2FrameSize = Log2(blockAlign) + 4;
        s.SkipFrame = true;
        s.PacketLoss = true;
        s.LenPrefix = (s.DecodeFlags & 0x40) != 0;

        s.SamplesPerFrame = 1 << Wma.GetFrameLenBits(sampleRate, 3, (uint)s.DecodeFlags);
        if (s.SamplesPerFrame > WmaLosslessLimits.BlockMaxSize)
            throw new InvalidOperationException(
                $"wmalossless: {s.SamplesPerFrame} samples per frame, over the "
              + WmaLosslessLimits.BlockMaxSize + " maximum block size.");

        for (int i = 0; i < s.NumChannels; i++)
            s.Channel[i].PrevBlockLen = s.SamplesPerFrame;

        int log2MaxNumSubframes = (s.DecodeFlags & 0x38) >> 3;
        s.MaxNumSubframes = 1 << log2MaxNumSubframes;
        s.SubframeLenBits = Log2(log2MaxNumSubframes) + 1;
        s.MinSamplesPerSubframe = s.SamplesPerFrame / s.MaxNumSubframes;
        s.DynamicRangeCompression = (s.DecodeFlags & 0x80) != 0;
        s.BV3Rtm = (s.DecodeFlags & 0x100) != 0;

        if (s.MaxNumSubframes > WmaLosslessLimits.MaxSubframes)
            throw new InvalidOperationException(
                $"wmalossless: {s.MaxNumSubframes} subframes, over the "
              + WmaLosslessLimits.MaxSubframes + " the format allows.");

        reservoir = new PutBitContext(s.FrameData, s.MaxFrameSize);
    }

    /// <summary>
    /// <c>decode_subframe_length</c>: a RATIO of the minimum subframe, not a shift.
    /// </summary>
    /// <remarks>
    /// This differs from WMA Pro's, which codes a shift of the frame length. Here the field is a
    /// multiplier: <c>min_samples_per_subframe * (ratio + 1)</c>. Copying WMA Pro's version into
    /// this decoder would parse the same bits into a different length.
    /// </remarks>
    private int DecodeSubframeLength(int offset)
    {
        if (offset == s.SamplesPerFrame - s.MinSamplesPerSubframe)
            return s.MinSamplesPerSubframe;

        int len = Log2(s.MaxNumSubframes - 1) + 1;
        int frameLenRatio = (int)gb.GetBits(len);
        int subframeLen = s.MinSamplesPerSubframe * (frameLenRatio + 1);

        if (subframeLen < s.MinSamplesPerSubframe || subframeLen > s.SamplesPerFrame)
            return -1;

        return subframeLen;
    }

    /// <summary>
    /// <c>decode_tilehdr</c>: how the frame is split into subframes, per channel.
    /// </summary>
    /// <remarks>
    /// The same shape as WMA Pro's, with one addition: a subframe that no channel contains is an
    /// error here - <c>if (!in_use)</c> - where WMA Pro's version does not check.
    /// </remarks>
    private bool DecodeTileHdr()
    {
        Span<int> numSamples = stackalloc int[WmaLosslessLimits.MaxChannels];
        Span<bool> containsSubframe = stackalloc bool[WmaLosslessLimits.MaxChannels];
        numSamples.Clear();

        int channelsForCurSubframe = s.NumChannels;
        int minChannelLen = 0;

        for (int c = 0; c < s.NumChannels; c++)
            s.Channel[c].NumSubframes = 0;

        bool tileAligned = gb.GetBits1() != 0;
        bool fixedChannelLayout = s.MaxNumSubframes == 1 || tileAligned;

        do
        {
            bool inUse = false;

            for (int c = 0; c < s.NumChannels; c++)
            {
                if (numSamples[c] == minChannelLen)
                {
                    if (fixedChannelLayout || channelsForCurSubframe == 1
                        || minChannelLen == s.SamplesPerFrame - s.MinSamplesPerSubframe)
                        containsSubframe[c] = true;
                    else
                        containsSubframe[c] = gb.GetBits1() != 0;

                    inUse |= containsSubframe[c];
                }
                else
                {
                    containsSubframe[c] = false;
                }
            }

            if (!inUse)
                return false;

            int subframeLen = DecodeSubframeLength(minChannelLen);
            if (subframeLen <= 0)
                return false;

            minChannelLen += subframeLen;

            for (int c = 0; c < s.NumChannels; c++)
            {
                WmaLosslessChannel chan = s.Channel[c];

                if (containsSubframe[c])
                {
                    if (chan.NumSubframes >= WmaLosslessLimits.MaxSubframes)
                        return false;

                    chan.SubframeLen[chan.NumSubframes] = subframeLen;
                    numSamples[c] += subframeLen;
                    ++chan.NumSubframes;

                    if (numSamples[c] > s.SamplesPerFrame)
                        return false;
                }
                else if (numSamples[c] <= minChannelLen)
                {
                    if (numSamples[c] < minChannelLen)
                    {
                        channelsForCurSubframe = 0;
                        minChannelLen = numSamples[c];
                    }

                    ++channelsForCurSubframe;
                }
            }
        }
        while (minChannelLen < s.SamplesPerFrame);

        for (int c = 0; c < s.NumChannels; c++)
        {
            int offset = 0;
            for (int i = 0; i < s.Channel[c].NumSubframes; i++)
            {
                s.Channel[c].SubframeOffsets[i] = offset;
                offset += s.Channel[c].SubframeLen[i];
            }
        }

        return true;
    }

    /// <summary><c>decode_ac_filter</c>. Every coefficient is biased by one.</summary>
    private void DecodeAcFilter()
    {
        s.AcFilterOrder = (int)gb.GetBits(4) + 1;
        s.AcFilterScaling = (int)gb.GetBits(4);

        for (int i = 0; i < s.AcFilterOrder; i++)
            s.AcFilterCoeffs[i] = (short)(gb.GetBits(s.AcFilterScaling) + 1);
    }

    /// <summary>
    /// <c>decode_mclms</c>: the multichannel LMS parameters, and its coefficients when sent.
    /// </summary>
    /// <remarks>
    /// The width of each coefficient is itself coded, in a field whose width is
    /// <c>ceil(log2(scaling + 1))</c> - computed by comparing <c>1 &lt;&lt; cbits</c> against the
    /// value rather than with a ceiling-log helper, which is what the C does and what this
    /// reproduces so the two agree at the powers of two.
    /// </remarks>
    private void DecodeMclms()
    {
        s.MclmsOrder = ((int)gb.GetBits(4) + 1) * 2;
        s.MclmsScaling = (int)gb.GetBits(4);

        if (gb.GetBits1() != 0)
        {
            int cbits = Log2(s.MclmsScaling + 1);
            if (1 << cbits < s.MclmsScaling + 1)
                cbits++;

            int sendCoefBits = (int)gb.GetBits(cbits) + 2;

            for (int i = 0; i < s.MclmsOrder * s.NumChannels * s.NumChannels; i++)
                s.MclmsCoeffs[i] = (short)gb.GetBits(sendCoefBits);

            for (int i = 0; i < s.NumChannels; i++)
                for (int c = 0; c < i; c++)
                    s.MclmsCoeffsCur[(i * s.NumChannels) + c] = (short)gb.GetBits(sendCoefBits);
        }
    }

    /// <summary>
    /// <c>decode_cdlms</c>: the cascaded LMS filters, up to nine per channel.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The order is coded in units of EIGHT taps - <c>(get_bits(7) + 1) * 8</c> - so the smallest
    /// filter is eight long and the largest 1024, of which anything over
    /// <see cref="WmaLosslessLimits.MaxOrder"/> is rejected.
    /// </para>
    /// <para>
    /// Coefficients are shifted twice rather than sign-extended:
    /// <c>(get_bits(bitsend) &lt;&lt; (32 - bitsend)) &gt;&gt; (32 - scaling - 2)</c>, which
    /// sign-extends and rescales in one go. Doing it as a sign-extend followed by a shift gives a
    /// different answer when <c>scaling + 2 &gt; bitsend</c>.
    /// </para>
    /// </remarks>
    private bool DecodeCdlms()
    {
        bool cdlmsSendCoef = gb.GetBits1() != 0;

        for (int c = 0; c < s.NumChannels; c++)
        {
            s.CdlmsTtl[c] = (int)gb.GetBits(3) + 1;

            for (int i = 0; i < s.CdlmsTtl[c]; i++)
            {
                s.Cdlms[c][i].Order = ((int)gb.GetBits(7) + 1) * 8;

                if (s.Cdlms[c][i].Order > WmaLosslessLimits.MaxOrder)
                {
                    s.Cdlms[0][0].Order = 0;
                    return false;
                }

                // The C warns once for a 16-bit stream whose order is not a multiple of 16 and
                // carries on, because its inner product rounds the order up to 16 and reads the
                // zero padding. Nothing to do but match it.
            }

            for (int i = 0; i < s.CdlmsTtl[c]; i++)
                s.Cdlms[c][i].Scaling = (int)gb.GetBits(4);

            if (cdlmsSendCoef)
            {
                for (int i = 0; i < s.CdlmsTtl[c]; i++)
                {
                    int cbits = Log2(s.Cdlms[c][i].Order);
                    if (1 << cbits < s.Cdlms[c][i].Order)
                        cbits++;
                    s.Cdlms[c][i].CoefSend = (int)gb.GetBits(cbits) + 1;

                    cbits = Log2(s.Cdlms[c][i].Scaling + 1);
                    if (1 << cbits < s.Cdlms[c][i].Scaling + 1)
                        cbits++;
                    s.Cdlms[c][i].BitSend = (int)gb.GetBits(cbits) + 2;

                    int shiftL = 32 - s.Cdlms[c][i].BitSend;
                    int shiftR = 32 - s.Cdlms[c][i].Scaling - 2;

                    unchecked
                    {
                        for (int j = 0; j < s.Cdlms[c][i].CoefSend; j++)
                            s.Cdlms[c][i].Coefs[j] =
                                (short)(((int)gb.GetBits(s.Cdlms[c][i].BitSend) << shiftL)
                                        >> shiftR);
                    }
                }
            }

            // Zero the padding past the order: the inner product reads into it.
            for (int i = 0; i < s.CdlmsTtl[c]; i++)
                Array.Clear(s.Cdlms[c][i].Coefs, s.Cdlms[c][i].Order,
                            WmaLosslessLimits.CoeffPadShorts);
        }

        return true;
    }

    /// <summary>
    /// <c>decode_channel_residues</c>: the Golomb-coded residue for one channel.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The Rice parameter is not transmitted: it is derived from a RUNNING MEAN of the residues
    /// decoded so far, <c>ave_sum</c>, which is updated after every sample. That is why a
    /// non-seekable tile cannot be decoded on its own, and why the mean is reset from an explicit
    /// value at the start of a seekable one.
    /// </para>
    /// <para>
    /// A quotient of 32 or more escapes into an explicitly sized field, and the final value is
    /// zigzag-folded - the sign is in the LOW bit.
    /// </para>
    /// </remarks>
    private bool DecodeChannelResidues(int ch, int tileSize)
    {
        int i = 0;
        uint aveMean;

        s.Transient[ch] = gb.GetBits1() != 0;
        if (s.Transient[ch])
        {
            s.TransientPos[ch] = (int)gb.GetBits(Log2(tileSize));
            if (s.TransientPos[ch] != 0)
                s.Transient[ch] = false;

            s.Channel[ch].TransientCounter =
                Math.Max(s.Channel[ch].TransientCounter, s.SamplesPerFrame / 2);
        }
        else if (s.Channel[ch].TransientCounter != 0)
        {
            s.Transient[ch] = true;
        }

        if (s.SeekableTile)
        {
            aveMean = gb.GetBits(s.BitsPerSample);
            s.AveSum[ch] = aveMean << (s.MovaveScaling + 1);

            s.ChannelResidues[ch][0] = s.DoInterChDecorr
                ? gb.GetSBits(s.BitsPerSample + 1)
                : gb.GetSBits(s.BitsPerSample);
            i++;
        }

        unchecked
        {
            for (; i < tileSize; i++)
            {
                uint quo = 0;
                while (gb.GetBits1() != 0)
                {
                    quo++;
                    // get_bits_left against num_saved_bits, not against the buffer; see the
                    // note in SaveBits.
                    if (SavedBitsLeft() <= 0)
                        return false;
                }

                if (quo >= 32)
                    quo += gb.GetBits((int)gb.GetBits(5) + 1);

                aveMean = (s.AveSum[ch] + (1u << s.MovaveScaling)) >> (s.MovaveScaling + 1);

                uint residue;
                if (aveMean <= 1)
                {
                    residue = quo;
                }
                else
                {
                    int remBits = CeilLog2((int)aveMean);
                    uint rem = gb.GetBits(remBits);
                    residue = (quo << remBits) + rem;
                }

                s.AveSum[ch] = residue + s.AveSum[ch] - (s.AveSum[ch] >> s.MovaveScaling);

                residue = (residue >> 1) ^ (uint)-(int)(residue & 1);
                s.ChannelResidues[ch][i] = (int)residue;
            }
        }

        return true;
    }

    /// <summary><c>decode_lpc</c>. Parsed only; see the note on the inverse filter.</summary>
    private void DecodeLpc()
    {
        s.LpcOrder = (int)gb.GetBits(5) + 1;
        s.LpcScaling = (int)gb.GetBits(4);
        s.LpcIntbits = (int)gb.GetBits(3) + 1;

        int cbits = s.LpcScaling + s.LpcIntbits;
        for (int ch = 0; ch < s.NumChannels; ch++)
            for (int i = 0; i < s.LpcOrder; i++)
                s.LpcCoefs[(ch * 40) + i] = gb.GetSBits(cbits);
    }

    /// <summary><c>clear_codec_buffers</c>.</summary>
    private void ClearCodecBuffers()
    {
        Array.Clear(s.AcFilterCoeffs);
        Array.Clear(s.AcFilterPrevValues);
        Array.Clear(s.LpcCoefs);

        Array.Clear(s.MclmsCoeffs);
        Array.Clear(s.MclmsCoeffsCur);
        Array.Clear(s.MclmsPrevValues);
        Array.Clear(s.MclmsUpdates);

        for (int ich = 0; ich < s.NumChannels; ich++)
        {
            for (int ilms = 0; ilms < s.CdlmsTtl[ich]; ilms++)
            {
                Array.Clear(s.Cdlms[ich][ilms].Coefs);
                Array.Clear(s.Cdlms[ich][ilms].LmsPrevValues);
                Array.Clear(s.Cdlms[ich][ilms].LmsUpdates);
            }

            s.AveSum[ich] = 0;
        }
    }

    /// <summary>
    /// <c>reset_codec</c>: the ring-buffer positions and the transient state.
    /// </summary>
    /// <remarks>
    /// <c>recent</c> starts AT the order, not at zero: the LMS history is a ring walked
    /// downwards, so starting at the order means the first write lands at order - 1 and the
    /// window is full from the first sample.
    /// </remarks>
    private void ResetCodec()
    {
        s.MclmsRecent = s.MclmsOrder * s.NumChannels;

        for (int ich = 0; ich < s.NumChannels; ich++)
        {
            for (int ilms = 0; ilms < s.CdlmsTtl[ich]; ilms++)
                s.Cdlms[ich][ilms].Recent = s.Cdlms[ich][ilms].Order;

            // The first sample of a seekable subframe begins a transient area a whole frame long.
            s.Channel[ich].TransientCounter = s.SamplesPerFrame;
            s.Transient[ich] = true;
            s.TransientPos[ich] = 0;
        }
    }

    /// <summary><c>mclms_update</c>: sign-sign LMS on the multichannel coefficients.</summary>
    private void MclmsUpdate(int icoef, Span<int> pred)
    {
        int order = s.MclmsOrder;
        int numChannels = s.NumChannels;
        int range = 1 << (s.BitsPerSample - 1);

        unchecked
        {
            for (int ich = 0; ich < numChannels; ich++)
            {
                int predError = s.ChannelResidues[ich][icoef] - pred[ich];

                if (predError > 0)
                {
                    for (int i = 0; i < order * numChannels; i++)
                        s.MclmsCoeffs[i + (ich * order * numChannels)] +=
                            (short)s.MclmsUpdates[s.MclmsRecent + i];

                    for (int j = 0; j < ich; j++)
                        s.MclmsCoeffsCur[(ich * numChannels) + j] +=
                            (short)WmaSign(s.ChannelResidues[j][icoef]);
                }
                else if (predError < 0)
                {
                    for (int i = 0; i < order * numChannels; i++)
                        s.MclmsCoeffs[i + (ich * order * numChannels)] -=
                            (short)s.MclmsUpdates[s.MclmsRecent + i];

                    for (int j = 0; j < ich; j++)
                        s.MclmsCoeffsCur[(ich * numChannels) + j] -=
                            (short)WmaSign(s.ChannelResidues[j][icoef]);
                }
            }

            for (int ich = numChannels - 1; ich >= 0; ich--)
            {
                s.MclmsRecent--;
                s.MclmsPrevValues[s.MclmsRecent] =
                    Math.Clamp(s.ChannelResidues[ich][icoef], -range, range - 1);
                s.MclmsUpdates[s.MclmsRecent] = WmaSign(s.ChannelResidues[ich][icoef]);
            }

            if (s.MclmsRecent == 0)
            {
                Array.Copy(s.MclmsPrevValues, 0, s.MclmsPrevValues, order * numChannels,
                           order * numChannels);
                Array.Copy(s.MclmsUpdates, 0, s.MclmsUpdates, order * numChannels,
                           order * numChannels);
                s.MclmsRecent = numChannels * order;
            }
        }
    }

    /// <summary><c>mclms_predict</c>.</summary>
    private void MclmsPredict(int icoef, Span<int> pred)
    {
        int order = s.MclmsOrder;
        int numChannels = s.NumChannels;

        unchecked
        {
            for (int ich = 0; ich < numChannels; ich++)
            {
                pred[ich] = 0;
                if (!s.IsChannelCoded[ich])
                    continue;

                for (int i = 0; i < order * numChannels; i++)
                    pred[ich] += s.MclmsPrevValues[i + s.MclmsRecent]
                               * s.MclmsCoeffs[i + (order * numChannels * ich)];

                for (int i = 0; i < ich; i++)
                    pred[ich] += s.ChannelResidues[i][icoef]
                               * s.MclmsCoeffsCur[i + (numChannels * ich)];

                pred[ich] += (1 << s.MclmsScaling) >> 1;
                pred[ich] >>= s.MclmsScaling;
                s.ChannelResidues[ich][icoef] += pred[ich];
            }
        }
    }

    /// <summary><c>revert_mclms</c>.</summary>
    private void RevertMclms(int tileSize)
    {
        Span<int> pred = stackalloc int[WmaLosslessLimits.MaxChannels];
        pred.Clear();

        for (int icoef = 0; icoef < tileSize; icoef++)
        {
            MclmsPredict(icoef, pred);
            MclmsUpdate(icoef, pred);
        }
    }

    /// <summary>
    /// <c>use_high_update_speed</c> and <c>use_normal_update_speed</c>.
    /// </summary>
    /// <remarks>
    /// <b>bV3RTM decides which slice of the update ring is rescaled</b> - from
    /// <c>recent</c> or from zero. That flag comes from the extradata, not from the frame, so
    /// getting it wrong is wrong for the whole file rather than for one subframe.
    /// </remarks>
    private void UseUpdateSpeed(int ich, int speed)
    {
        for (int ilms = s.CdlmsTtl[ich] - 1; ilms >= 0; ilms--)
        {
            int recent = s.Cdlms[ich][ilms].Recent;
            if (s.UpdateSpeed[ich] == speed)
                continue;

            short[] updates = s.Cdlms[ich][ilms].LmsUpdates;
            int at = s.BV3Rtm ? recent : 0;

            unchecked
            {
                if (speed == 16)
                {
                    for (int icoef = 0; icoef < s.Cdlms[ich][ilms].Order; icoef++)
                        updates[icoef + at] = (short)(updates[icoef + at] * 2);
                }
                else
                {
                    for (int icoef = 0; icoef < s.Cdlms[ich][ilms].Order; icoef++)
                        updates[icoef + at] = (short)(updates[icoef + at] / 2);
                }
            }
        }

        s.UpdateSpeed[ich] = speed;
    }

    /// <summary>
    /// <c>lms_update16</c> / <c>lms_update32</c>: push one reconstructed sample into the ring.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The history is walked DOWNWARDS and wraps by copying itself up, so the taps the inner
    /// product reads are always contiguous from <c>recent</c>. That copy is why the arrays are
    /// twice the order.
    /// </para>
    /// <para>
    /// Two update entries are then damped - <c>recent + (order &gt;&gt; 4)</c> by two bits and
    /// <c>recent + (order &gt;&gt; 3)</c> by one - and everything from <c>recent + order</c> to
    /// the end of the array is zeroed. Those three lines are the adaptation rule; they look like
    /// housekeeping and are not.
    /// </para>
    /// </remarks>
    private void LmsUpdate(int ich, int ilms, int input, bool sixteenBit)
    {
        WmaLosslessCdlms lms = s.Cdlms[ich][ilms];
        int recent = lms.Recent;
        int range = 1 << (s.BitsPerSample - 1);
        int order = lms.Order;

        if (recent != 0)
        {
            recent--;
        }
        else
        {
            if (sixteenBit)
            {
                // The 16-bit view of the int32 history: the C casts the same storage to
                // int16_t*, so the ring has twice as many half-width slots.
                Span<short> prev =
                    MemoryMarshal.Cast<int, short>(lms.LmsPrevValues.AsSpan());
                prev.Slice(0, order).CopyTo(prev.Slice(order, order));
            }
            else
            {
                Array.Copy(lms.LmsPrevValues, 0, lms.LmsPrevValues, order, order);
            }

            Array.Copy(lms.LmsUpdates, 0, lms.LmsUpdates, order, order);
            recent = order - 1;
        }

        int clipped = Math.Clamp(input, -range, range - 1);
        if (sixteenBit)
        {
            Span<short> prev = MemoryMarshal.Cast<int, short>(lms.LmsPrevValues.AsSpan());
            prev[recent] = (short)clipped;
        }
        else
        {
            lms.LmsPrevValues[recent] = clipped;
        }

        unchecked
        {
            lms.LmsUpdates[recent] = (short)(WmaSign(input) * s.UpdateSpeed[ich]);
            lms.LmsUpdates[recent + (order >> 4)] >>= 2;
            lms.LmsUpdates[recent + (order >> 3)] >>= 1;
        }

        lms.Recent = recent;

        int clearFrom = recent + order;
        if (clearFrom < lms.LmsUpdates.Length)
            Array.Clear(lms.LmsUpdates, clearFrom, lms.LmsUpdates.Length - clearFrom);
    }

    /// <summary>
    /// <c>scalarproduct_and_madd_int16</c> / <c>_int32</c> (lossless_audiodsp.c): the inner
    /// product and the coefficient update, in one pass.
    /// </summary>
    /// <remarks>
    /// The accumulation and the update share a loop because they share the index: each tap
    /// contributes <c>coefs[i] * history[i]</c> to the prediction and is then moved by
    /// <c>mul * updates[i]</c>. <b>The coefficient read into the sum is the one BEFORE the
    /// update</b>, which the C gets from <c>res += *v1 * *v2++; *v1++ += mul * *v3++;</c> in
    /// that order.
    /// </remarks>
    private static int ScalarProductAndMadd(short[] coefs, Span<short> history,
                                            Span<short> updates, int order, int mul)
    {
        unchecked
        {
            int res = 0;
            for (int i = 0; i < order; i++)
            {
                res += coefs[i] * history[i];
                coefs[i] = (short)(coefs[i] + (mul * updates[i]));
            }

            return res;
        }
    }

    private static int ScalarProductAndMadd32(short[] coefs, Span<int> history,
                                              Span<short> updates, int order, int mul)
    {
        unchecked
        {
            int res = 0;
            for (int i = 0; i < order; i++)
            {
                res += coefs[i] * history[i];
                coefs[i] = (short)(coefs[i] + (mul * updates[i]));
            }

            return res;
        }
    }

    /// <summary>
    /// <c>revert_cdlms16</c> / <c>revert_cdlms32</c>: undo the cascade, last filter first.
    /// </summary>
    /// <remarks>
    /// The inner product runs over <c>FFALIGN(order, ROUND)</c> taps - 16 for the 16-bit path and
    /// 8 for the 32-bit one - so it reads PAST the order into the zero padding. That is why
    /// <see cref="DecodeCdlms"/> clears the padding and why the arrays carry it.
    /// </remarks>
    private void RevertCdlms(int ch, int coefBegin, int coefEnd, bool sixteenBit)
    {
        int numLms = s.CdlmsTtl[ch];
        int round = sixteenBit ? WmaLosslessLimits.CoeffPadBytes : 8;

        for (int ilms = numLms - 1; ilms >= 0; ilms--)
        {
            WmaLosslessCdlms lms = s.Cdlms[ch][ilms];
            int taps = Align(lms.Order, round);

            for (int icoef = coefBegin; icoef < coefEnd; icoef++)
            {
                unchecked
                {
                    int pred = (1 << lms.Scaling) >> 1;
                    int residue = s.ChannelResidues[ch][icoef];

                    if (sixteenBit)
                    {
                        Span<short> prev =
                            MemoryMarshal.Cast<int, short>(lms.LmsPrevValues.AsSpan());
                        pred += ScalarProductAndMadd(
                            lms.Coefs, prev.Slice(lms.Recent, taps),
                            lms.LmsUpdates.AsSpan(lms.Recent, taps), taps, WmaSign(residue));
                    }
                    else
                    {
                        pred += ScalarProductAndMadd32(
                            lms.Coefs, lms.LmsPrevValues.AsSpan(lms.Recent, taps),
                            lms.LmsUpdates.AsSpan(lms.Recent, taps), taps, WmaSign(residue));
                    }

                    int input = residue + (pred >> lms.Scaling);
                    LmsUpdate(ch, ilms, input, sixteenBit);
                    s.ChannelResidues[ch][icoef] = input;
                }
            }
        }
    }

    /// <summary>
    /// <c>revert_inter_ch_decorr</c>: the mid/side step, stereo only.
    /// </summary>
    /// <remarks>
    /// The order of the two lines matters: channel 0 is corrected using the OLD channel 1, and
    /// channel 1 then uses the NEW channel 0.
    /// </remarks>
    private void RevertInterChDecorr(int tileSize)
    {
        if (s.NumChannels != 2)
            return;

        if (!s.IsChannelCoded[0] && !s.IsChannelCoded[1])
            return;

        int[] left = s.ChannelResidues[0];
        int[] right = s.ChannelResidues[1];

        unchecked
        {
            for (int icoef = 0; icoef < tileSize; icoef++)
            {
                left[icoef] -= right[icoef] >> 1;
                right[icoef] += left[icoef];
            }
        }
    }

    /// <summary>
    /// <c>revert_acfilter</c>: the fixed FIR over already-reconstructed samples.
    /// </summary>
    /// <remarks>
    /// The first <c>order</c> samples straddle the boundary with the previous subframe, so they
    /// read from <c>prevvalues</c> for the taps that fall before the start and from this
    /// subframe for the rest. The history is then refilled from the END of this subframe -
    /// and when the subframe is shorter than the order, the C SHIFTS what it has rather than
    /// reading out of range.
    /// </remarks>
    private void RevertAcFilter(int tileSize)
    {
        short[] filterCoeffs = s.AcFilterCoeffs;
        int scaling = s.AcFilterScaling;
        int order = s.AcFilterOrder;

        unchecked
        {
            for (int ich = 0; ich < s.NumChannels; ich++)
            {
                int prevBase = ich * 16;
                int[] residues = s.ChannelResidues[ich];

                for (int i = 0; i < order; i++)
                {
                    int pred = 0;
                    for (int j = 0; j < order; j++)
                    {
                        if (i <= j)
                            pred += s.AcFilterPrevValues[prevBase + j - i] * filterCoeffs[j];
                        else
                            pred += residues[i - j - 1] * filterCoeffs[j];
                    }

                    pred >>= scaling;
                    residues[i] += pred;
                }

                for (int i = order; i < tileSize; i++)
                {
                    int pred = 0;
                    for (int j = 0; j < order; j++)
                        pred += residues[i - j - 1] * filterCoeffs[j];

                    pred >>= scaling;
                    residues[i] += pred;
                }

                for (int j = order - 1; j >= 0; j--)
                {
                    if (tileSize <= j)
                        s.AcFilterPrevValues[prevBase + j] =
                            s.AcFilterPrevValues[prevBase + j - tileSize];
                    else
                        s.AcFilterPrevValues[prevBase + j] = residues[tileSize - j - 1];
                }
            }
        }
    }
}
