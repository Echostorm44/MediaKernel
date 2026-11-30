// WMA Pro, the decoding half: wmaprodec.c's functions, in the order the C declares them.
//
// The context and the limits are in WmaProDecoder.cs. The split is this project's, not the C's -
// wmaprodec.c is one file - and it follows the same split the wmav1/v2 port already uses
// (Wma.cs / WmaContext.cs / WmaDecoder.cs).

using System;
using MediaKernel.Core.Codecs.MpegVideo;
using MediaKernel.Core.Dsp;
using MediaKernel.Core.Dsp.Tx;

namespace MediaKernel.Core.Codecs.Audio.Wma;

public sealed partial class WmaProDecoder
{
    /// <summary>
    /// <c>decode_subframe_length</c>: how long the next subframe is.
    /// </summary>
    /// <remarks>
    /// Nothing is read when only one length is possible, which is the case once the remaining
    /// samples equal the minimum subframe - a reader that always consumed the field would be one
    /// bit out from there to the end of the frame.
    /// </remarks>
    private int DecodeSubframeLength(int offset)
    {
        int frameLenShift = 0;

        if (offset == s.SamplesPerFrame - s.MinSamplesPerSubframe)
            return s.MinSamplesPerSubframe;

        if (gb.GetBitsLeft() < 1)
            return -1;

        if (s.MaxSubframeLenBit)
        {
            if (gb.GetBits1() != 0)
                frameLenShift = 1 + (int)gb.GetBits(s.SubframeLenBits - 1);
        }
        else
        {
            frameLenShift = (int)gb.GetBits(s.SubframeLenBits);
        }

        int subframeLen = s.SamplesPerFrame >> frameLenShift;

        if (subframeLen < s.MinSamplesPerSubframe || subframeLen > s.SamplesPerFrame)
            return -1;

        return subframeLen;
    }

    /// <summary>
    /// <c>decode_tilehdr</c>: how the frame is split into subframes, per channel.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every channel gets the same number of SAMPLES per frame but may divide them differently.
    /// The split is reconstructed by repeatedly taking the channels with the fewest samples so
    /// far, reading one bit per channel to say whether it contains the next subframe, then
    /// reading that subframe's length and adding it to those channels.
    /// </para>
    /// <para>
    /// The per-channel bit is skipped - and the subframe assumed present - in three cases the C
    /// spells out: a fixed layout, only one candidate channel left, or a position where the
    /// remaining samples can only be one subframe. Reading it anyway desynchronises everything
    /// after it.
    /// </para>
    /// </remarks>
    private bool DecodeTileHdr()
    {
        Span<int> numSamples = stackalloc int[WmaProLimits.MaxChannels];
        Span<bool> containsSubframe = stackalloc bool[WmaProLimits.MaxChannels];
        numSamples.Clear();

        int channelsForCurSubframe = s.NbChannels;
        bool fixedChannelLayout = false;
        int minChannelLen = 0;

        for (int c = 0; c < s.NbChannels; c++)
            s.Channel[c].NumSubframes = 0;

        if (s.MaxNumSubframes == 1 || gb.GetBits1() != 0)
            fixedChannelLayout = true;

        do
        {
            for (int c = 0; c < s.NbChannels; c++)
            {
                if (numSamples[c] == minChannelLen)
                {
                    if (fixedChannelLayout || channelsForCurSubframe == 1
                        || minChannelLen == s.SamplesPerFrame - s.MinSamplesPerSubframe)
                        containsSubframe[c] = true;
                    else
                        containsSubframe[c] = gb.GetBits1() != 0;
                }
                else
                {
                    containsSubframe[c] = false;
                }
            }

            int subframeLen = DecodeSubframeLength(minChannelLen);
            if (subframeLen <= 0)
                return false;

            minChannelLen += subframeLen;

            for (int c = 0; c < s.NbChannels; c++)
            {
                WmaProChannel chan = s.Channel[c];

                if (containsSubframe[c])
                {
                    if (chan.NumSubframes >= WmaProLimits.MaxSubframes)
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

        for (int c = 0; c < s.NbChannels; c++)
        {
            int offset = 0;
            for (int i = 0; i < s.Channel[c].NumSubframes; i++)
            {
                s.Channel[c].SubframeOffset[i] = offset;
                offset += s.Channel[c].SubframeLen[i];
            }
        }

        return true;
    }

    /// <summary>
    /// <c>decode_decorrelation_matrix</c>: build the matrix from coded Givens rotations.
    /// </summary>
    /// <remarks>
    /// The diagonal is set to plus or minus one from one bit each, and then a sequence of
    /// rotations is applied, each a six-bit index into a quarter sine table. <b>Indexes of 32 and
    /// over wrap with a sign change</b> - <c>sin64[64 - n]</c> and <c>-sin64[n - 32]</c> - which
    /// is the second quadrant expressed with a 33-entry table.
    /// </remarks>
    private void DecodeDecorrelationMatrix(WmaProChannelGroup chgroup)
    {
        Span<int> rotationOffset =
            stackalloc int[WmaProLimits.MaxChannels * WmaProLimits.MaxChannels];

        Array.Clear(chgroup.DecorrelationMatrix, 0, s.NbChannels * s.NbChannels);

        int offset = 0;
        int rotations = chgroup.NumChannels * (chgroup.NumChannels - 1) >> 1;

        for (int i = 0; i < rotations; i++)
            rotationOffset[i] = (int)gb.GetBits(6);

        for (int i = 0; i < chgroup.NumChannels; i++)
            chgroup.DecorrelationMatrix[(chgroup.NumChannels * i) + i] =
                gb.GetBits1() != 0 ? 1.0f : -1.0f;

        for (int i = 1; i < chgroup.NumChannels; i++)
        {
            for (int x = 0; x < i; x++)
            {
                for (int y = 0; y < i + 1; y++)
                {
                    float v1 = chgroup.DecorrelationMatrix[(x * chgroup.NumChannels) + y];
                    float v2 = chgroup.DecorrelationMatrix[(i * chgroup.NumChannels) + y];
                    int n = rotationOffset[offset + x];

                    float sinv, cosv;
                    if (n < 32)
                    {
                        sinv = Sin64[n];
                        cosv = Sin64[32 - n];
                    }
                    else
                    {
                        sinv = Sin64[64 - n];
                        cosv = -Sin64[n - 32];
                    }

                    chgroup.DecorrelationMatrix[y + (x * chgroup.NumChannels)] =
                        (v1 * sinv) - (v2 * cosv);
                    chgroup.DecorrelationMatrix[y + (i * chgroup.NumChannels)] =
                        (v1 * cosv) + (v2 * sinv);
                }
            }

            offset += i;
        }
    }

    /// <summary>
    /// <c>decode_channel_transform</c>: which channels are coupled, and how.
    /// </summary>
    /// <remarks>
    /// <para>
    /// With three or more channels left to assign, a bit per channel says which join the group;
    /// with two or fewer, every remaining channel joins. A two-channel group uses a fixed
    /// matrix - <b>1, -1, 1, 1 for a stereo stream and cos(pi/4) for a group inside a
    /// multichannel one</b>, where that constant is written 0.70703125 rather than 0.70710678:
    /// it is the format's value, not an approximation of the true cosine, and using the accurate
    /// one is wrong.
    /// </para>
    /// <para>
    /// A larger group either codes its own rotations or takes a default matrix indexed by channel
    /// count. FFmpeg warns and leaves the matrix UNSET above six coupled channels rather than
    /// failing, which this reproduces, because the warning is what a stream exercising it would
    /// produce and silently inventing a matrix would be worse.
    /// </para>
    /// </remarks>
    private bool DecodeChannelTransform()
    {
        s.NumChGroups = 0;

        if (s.NbChannels <= 1)
            return true;

        int remainingChannels = s.ChannelsForCurSubframe;

        if (gb.GetBits1() != 0)
            throw new NotSupportedException(
                "wmapro: the channel transform bit is set, which FFmpeg reports as a missing "
              + "feature, so there is no reference decode for this stream.");

        for (s.NumChGroups = 0;
             remainingChannels != 0 && s.NumChGroups < s.ChannelsForCurSubframe;
             s.NumChGroups++)
        {
            WmaProChannelGroup chgroup = s.ChGroup[s.NumChGroups];
            int added = 0;
            chgroup.NumChannels = 0;
            chgroup.Transform = false;

            if (remainingChannels > 2)
            {
                for (int i = 0; i < s.ChannelsForCurSubframe; i++)
                {
                    int channelIdx = s.ChannelIndexesForCurSubframe[i];
                    if (!s.Channel[channelIdx].Grouped && gb.GetBits1() != 0)
                    {
                        ++chgroup.NumChannels;
                        s.Channel[channelIdx].Grouped = true;
                        chgroup.ChannelIndex[added++] = channelIdx;
                    }
                }
            }
            else
            {
                chgroup.NumChannels = remainingChannels;
                for (int i = 0; i < s.ChannelsForCurSubframe; i++)
                {
                    int channelIdx = s.ChannelIndexesForCurSubframe[i];
                    if (!s.Channel[channelIdx].Grouped)
                        chgroup.ChannelIndex[added++] = channelIdx;
                    s.Channel[channelIdx].Grouped = true;
                }
            }

            if (chgroup.NumChannels == 2)
            {
                if (gb.GetBits1() != 0)
                {
                    if (gb.GetBits1() != 0)
                        throw new NotSupportedException(
                            "wmapro: an unknown channel transform type is signalled, which "
                          + "FFmpeg reports as a missing feature.");
                }
                else
                {
                    chgroup.Transform = true;
                    if (s.NbChannels == 2)
                    {
                        chgroup.DecorrelationMatrix[0] = 1.0f;
                        chgroup.DecorrelationMatrix[1] = -1.0f;
                        chgroup.DecorrelationMatrix[2] = 1.0f;
                        chgroup.DecorrelationMatrix[3] = 1.0f;
                    }
                    else
                    {
                        // The format's cos(pi/4), which is NOT the accurate value.
                        chgroup.DecorrelationMatrix[0] = 0.70703125f;
                        chgroup.DecorrelationMatrix[1] = -0.70703125f;
                        chgroup.DecorrelationMatrix[2] = 0.70703125f;
                        chgroup.DecorrelationMatrix[3] = 0.70703125f;
                    }
                }
            }
            else if (chgroup.NumChannels > 2)
            {
                if (gb.GetBits1() != 0)
                {
                    chgroup.Transform = true;
                    if (gb.GetBits1() != 0)
                    {
                        DecodeDecorrelationMatrix(chgroup);
                    }
                    else if (chgroup.NumChannels <= 6)
                    {
                        int at = WmaProTables.DefaultDecorrelationOffsets[chgroup.NumChannels];
                        int count = chgroup.NumChannels * chgroup.NumChannels;
                        WmaProTables.DefaultDecorrelation.Slice(at, count)
                            .CopyTo(chgroup.DecorrelationMatrix);
                    }

                    // Above six coupled channels the C warns and leaves the matrix alone.
                }
            }

            if (chgroup.Transform)
            {
                if (gb.GetBits1() == 0)
                {
                    for (int i = 0; i < s.NumBands; i++)
                        chgroup.TransformBand[i] = gb.GetBits1() != 0;
                }
                else
                {
                    for (int i = 0; i < s.NumBands; i++)
                        chgroup.TransformBand[i] = true;
                }
            }

            remainingChannels -= chgroup.NumChannels;
        }

        return true;
    }

    /// <summary>
    /// <c>decode_coeffs</c>: the spectral coefficients for one channel.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two codings, one after the other. The first is VECTOR coded: a single Huffman symbol
    /// carries four coefficients, falling back to two and then to one when the wider code says it
    /// cannot represent them, with a magnitude escape on the one-wide code. The values are read
    /// out of a table of floats so no integer conversion happens and the sign is applied by
    /// XORing the top bit.
    /// </para>
    /// <para>
    /// <b>The switch to run-level coding is driven by a run of zeros</b>, not by a flag:
    /// <c>subframe_len / 256</c> consecutive zero coefficients turns it on, and once on the
    /// vector loop stops unless the stream transmitted an explicit vector coefficient count.
    /// </para>
    /// </remarks>
    private void DecodeCoeffs(int c)
    {
        WmaProChannel ci = s.Channel[c];

        int vlcTable = (int)gb.GetBits1();
        VLCElem[] vlc = vlcTable != 0 ? Coef1Vlc : Coef0Vlc;
        ReadOnlySpan<ushort> run = vlcTable != 0 ? WmaProTables.Coef1Run : WmaProTables.Coef0Run;
        ReadOnlySpan<float> level =
            vlcTable != 0 ? WmaProTables.Coef1Level : WmaProTables.Coef0Level;

        bool rlMode = false;
        int curCoeff = 0;
        int numZeros = 0;
        Span<uint> vals = stackalloc uint[4];

        while ((s.TransmitNumVecCoeffs || !rlMode) && curCoeff + 3 < ci.NumVecCoeffs)
        {
            int idx = gb.GetVlc2(Vec4Vlc, WmaProLimits.VlcBits, Vec4MaxDepth);

            if (idx < 0)
            {
                for (int i = 0; i < 4; i += 2)
                {
                    idx = gb.GetVlc2(Vec2Vlc, WmaProLimits.VlcBits, Vec2MaxDepth);
                    if (idx < 0)
                    {
                        uint v0 = (uint)gb.GetVlc2(Vec1Vlc, WmaProLimits.VlcBits, Vec1MaxDepth);
                        if (v0 == WmaProTables.HuffVec1Size - 1)
                            v0 += (uint)Wma.GetLargeVal(ref gb);
                        uint v1 = (uint)gb.GetVlc2(Vec1Vlc, WmaProLimits.VlcBits, Vec1MaxDepth);
                        if (v1 == WmaProTables.HuffVec1Size - 1)
                            v1 += (uint)Wma.GetLargeVal(ref gb);

                        // av_float2int: the VALUE becomes a float, so the escape path converts
                        // where the table path does not.
                        vals[i] = BitConverter.SingleToUInt32Bits(v0);
                        vals[i + 1] = BitConverter.SingleToUInt32Bits(v1);
                    }
                    else
                    {
                        vals[i] = FvalTab[idx >> 4];
                        vals[i + 1] = FvalTab[idx & 0xF];
                    }
                }
            }
            else
            {
                vals[0] = FvalTab[idx >> 12];
                vals[1] = FvalTab[(idx >> 8) & 0xF];
                vals[2] = FvalTab[(idx >> 4) & 0xF];
                vals[3] = FvalTab[idx & 0xF];
            }

            for (int i = 0; i < 4; i++)
            {
                if (vals[i] != 0)
                {
                    uint sign = gb.GetBits1() - 1u;
                    ci.Out[ci.CoeffsOffset + curCoeff] =
                        BitConverter.UInt32BitsToSingle(vals[i] ^ (sign << 31));
                    numZeros = 0;
                }
                else
                {
                    ci.Out[ci.CoeffsOffset + curCoeff] = 0;
                    if (++numZeros > s.SubframeLen >> 8)
                        rlMode = true;
                }

                ++curCoeff;
            }
        }

        if (curCoeff < s.SubframeLen)
        {
            Array.Clear(ci.Out, ci.CoeffsOffset + curCoeff, s.SubframeLen - curCoeff);

            // ff_wma_run_level_decode(..., 1, ci->coeffs, cur_coeff, subframe_len,
            // subframe_len, esc_len, 0). The span is based at this channel's coefficients and
            // the offset is the first one the vector path did not fill. Its internal GetVlc2
            // depth is WmaLimits.VlcMax, which the C shares between wmadec and wmaprodec in the
            // same way - (22 + 9 - 1) / 9 = 3, and WMA Pro's deepest coefficient table is 22.
            Wma.RunLevelDecode(ref gb, vlc, level, run, 1,
                               ci.Out.AsSpan(ci.CoeffsOffset), curCoeff,
                               s.SubframeLen, s.SubframeLen, s.EscLen, 0);
        }
    }

    /// <summary>
    /// <c>decode_scale_factors</c>: the per-band scale factors, DPCM or run-level coded.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A subframe either transmits new scale factors or reuses the previous ones RESAMPLED onto
    /// its own band layout. The two buffers in <see cref="WmaProChannel.SavedScaleFactors"/> are
    /// what makes repeated resampling possible: the last transmitted set is kept so the next
    /// resample starts from it rather than from an already-resampled copy, which would drift.
    /// </para>
    /// <para>
    /// When factors are reused AND new ones are sent, what is coded is the DIFFERENCE from the
    /// resampled values, run-level coded with an escape at index 0 and a terminator at index 1.
    /// </para>
    /// </remarks>
    private bool DecodeScaleFactors()
    {
        for (int i = 0; i < s.ChannelsForCurSubframe; i++)
        {
            int c = s.ChannelIndexesForCurSubframe[i];
            WmaProChannel ch = s.Channel[c];

            ch.ScaleFactors = ch.SavedScaleFactors[ch.ScaleFactorIdx == 0 ? 1 : 0];

            if (ch.ReuseSf)
            {
                int sfOffsetsBase = (s.TableIdx * WmaProLimits.BlockSizes * WmaProLimits.MaxBands)
                                  + (ch.TableIdx * WmaProLimits.MaxBands);
                int[] previous = ch.SavedScaleFactors[ch.ScaleFactorIdx];

                for (int b = 0; b < s.NumBands; b++)
                    ch.ScaleFactors[b] = previous[s.SfOffsets[sfOffsetsBase + b]];
            }

            if (ch.CurSubframe == 0 || gb.GetBits1() != 0)
            {
                if (!ch.ReuseSf)
                {
                    ch.ScaleFactorStep = (int)gb.GetBits(2) + 1;
                    int val = 45 / ch.ScaleFactorStep;
                    for (int b = 0; b < s.NumBands; b++)
                    {
                        val += gb.GetVlc2(SfVlc, WmaProLimits.ScaleVlcBits, ScaleMaxDepth);
                        ch.ScaleFactors[b] = val;
                    }
                }
                else
                {
                    for (int b = 0; b < s.NumBands; b++)
                    {
                        int idx = gb.GetVlc2(SfRlVlc, WmaProLimits.VlcBits, ScaleRlMaxDepth);
                        int val, sign, skip;

                        if (idx == 0)
                        {
                            uint code = gb.GetBits(14);
                            val = (int)(code >> 6);
                            sign = (int)(code & 1) - 1;
                            skip = (int)(code & 0x3f) >> 1;
                        }
                        else if (idx == 1)
                        {
                            break;
                        }
                        else
                        {
                            skip = WmaProTables.ScaleRlRun[idx];
                            val = WmaProTables.ScaleRlLevel[idx];
                            sign = (int)gb.GetBits1() - 1;
                        }

                        b += skip;
                        if (b >= s.NumBands)
                            return false;

                        ch.ScaleFactors[b] += (val ^ sign) - sign;
                    }
                }

                ch.ScaleFactorIdx = ch.ScaleFactorIdx == 0 ? 1 : 0;
                ch.TableIdx = s.TableIdx;
                ch.ReuseSf = true;
            }

            ch.MaxScaleFactor = ch.ScaleFactors[0];
            for (int b = 1; b < s.NumBands; b++)
                ch.MaxScaleFactor = Math.Max(ch.MaxScaleFactor, ch.ScaleFactors[b]);
        }

        return true;
    }

    /// <summary>
    /// <c>inverse_channel_transform</c>: undo the channel coupling, band by band.
    /// </summary>
    /// <remarks>
    /// A band with the transform on is multiplied by the group's matrix. A band with it OFF in a
    /// two-channel stream is scaled by <c>181/128</c> instead - roughly sqrt(2), and again the
    /// format's value rather than the accurate one. Larger streams do nothing for an off band.
    /// </remarks>
    private void InverseChannelTransform()
    {
        Span<float> data = stackalloc float[WmaProLimits.MaxChannels];

        for (int i = 0; i < s.NumChGroups; i++)
        {
            WmaProChannelGroup chgroup = s.ChGroup[i];
            if (!chgroup.Transform)
                continue;

            int numChannels = chgroup.NumChannels;

            for (int b = 0; b < s.NumBands; b++)
            {
                int start = s.SfbOffsets[s.CurSfbOffsetsBase + b];
                int end = Math.Min(s.SfbOffsets[s.CurSfbOffsetsBase + b + 1], s.SubframeLen);

                if (chgroup.TransformBand[b])
                {
                    for (int y = start; y < end; y++)
                    {
                        for (int ch = 0; ch < numChannels; ch++)
                        {
                            WmaProChannel channel = s.Channel[chgroup.ChannelIndex[ch]];
                            data[ch] = channel.Out[channel.CoeffsOffset + y];
                        }

                        int mat = 0;
                        for (int ch = 0; ch < numChannels; ch++)
                        {
                            float sum = 0;
                            for (int k = 0; k < numChannels; k++)
                                sum += data[k] * chgroup.DecorrelationMatrix[mat++];

                            WmaProChannel channel = s.Channel[chgroup.ChannelIndex[ch]];
                            channel.Out[channel.CoeffsOffset + y] = sum;
                        }
                    }
                }
                else if (s.NbChannels == 2)
                {
                    const float Scale = 181.0f / 128;
                    for (int ch = 0; ch < 2; ch++)
                    {
                        WmaProChannel channel = s.Channel[chgroup.ChannelIndex[ch]];
                        for (int y = start; y < end; y++)
                            channel.Out[channel.CoeffsOffset + y] *= Scale;
                    }
                }
            }
        }
    }

    /// <summary>
    /// <c>wmapro_window</c>: window the new block and overlap-add it with the previous one.
    /// </summary>
    /// <remarks>
    /// The overlap length is the SHORTER of this block and the previous one, and when this block
    /// is shorter the window is centred inside the previous block's tail - that is what the
    /// <c>start += (winlen - subframe_len) &gt;&gt; 1</c> does. A fixed overlap would be wrong at
    /// every block size change, which is most of them.
    /// </remarks>
    private void WmaProWindow()
    {
        for (int i = 0; i < s.ChannelsForCurSubframe; i++)
        {
            int c = s.ChannelIndexesForCurSubframe[i];
            WmaProChannel ch = s.Channel[c];

            int winlen = ch.PrevBlockLen;
            int start = ch.CoeffsOffset - (winlen >> 1);

            if (s.SubframeLen < winlen)
            {
                start += (winlen - s.SubframeLen) >> 1;
                winlen = s.SubframeLen;
            }

            float[] window = windows[Log2(winlen) - WmaProLimits.BlockMinBits];

            winlen >>= 1;

            VectorFmulWindow(ch.Out, start, ch.Out, start, ch.Out, start + winlen, window, winlen);

            ch.PrevBlockLen = s.SubframeLen;
        }
    }

    /// <summary>
    /// <c>vector_fmul_window</c>: the windowed overlap-add, in place.
    /// </summary>
    /// <remarks>
    /// Reads <c>2 * len</c> window entries, which is why the window table for a block is as long
    /// as the block and not half of it. Every buffer here is the same array at three offsets, so
    /// the loop reads both halves before writing either - the C relies on the same thing.
    /// </remarks>
    private static void VectorFmulWindow(float[] dst, int dstAt, float[] src0, int src0At,
                                         float[] src1, int src1At, float[] win, int len)
    {
        for (int i = 0, j = len - 1; i < len; i++, j--)
        {
            float s0 = src0[src0At + i];
            float s1 = src1[src1At + j];
            float wi = win[i];
            float wj = win[len + j];

            dst[dstAt + i] = (s0 * wj) - (s1 * wi);
            dst[dstAt + len + j] = (s0 * wi) + (s1 * wj);
        }
    }
}
