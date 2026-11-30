// WMA Pro, the subframe, frame and packet layers: decode_subframe, decode_frame, save_bits and
// decode_packet.
//
// THE BIT RESERVOIR is the reason this is a packet state machine and not a frame loop. A WMA Pro
// frame does not have to fit in a packet: each packet header says how many bits at its FRONT
// belong to the previous frame, so a frame can start in one packet and finish in the next. The
// decoder keeps a reservoir it appends those bits to and decodes out of, and the public entry
// point returns how many bytes of the packet it consumed so the caller can re-offer the rest -
// which is exactly how FFmpeg's generic decode loop drives it.

using System;
using MediaKernel.Core.Codecs.MpegVideo;
using MediaKernel.Core.Dsp.Tx;

namespace MediaKernel.Core.Codecs.Audio.Wma;

public sealed partial class WmaProDecoder
{
    /// <summary>
    /// <c>decode_subframe</c>: one block, for every channel that shares its offset and length.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The block to decode is not chosen by the bitstream: it is the next block of whichever
    /// channel has produced the fewest samples so far, and then every channel whose next block
    /// has the SAME offset and length joins it. That set is what channel coupling operates over,
    /// which is why it has to be recomputed per subframe rather than fixed per frame.
    /// </para>
    /// <para>
    /// <c>offset += samples_per_frame >> 1</c> is not a quirk: the output buffer is one and a half
    /// frames long and the second half of the previous frame still occupies its front, so this
    /// frame's coefficients start half a frame in.
    /// </para>
    /// </remarks>
    private bool DecodeSubframe()
    {
        int offset = s.SamplesPerFrame;
        int subframeLen = s.SamplesPerFrame;
        int totalSamples = s.SamplesPerFrame * s.NbChannels;
        bool transmitCoeffs = false;

        s.SubframeOffsetBits = gb.GetBitsCount();

        for (int i = 0; i < s.NbChannels; i++)
        {
            s.Channel[i].Grouped = false;
            if (offset > s.Channel[i].DecodedSamples)
            {
                offset = s.Channel[i].DecodedSamples;
                subframeLen = s.Channel[i].SubframeLen[s.Channel[i].CurSubframe];
            }
        }

        s.ChannelsForCurSubframe = 0;
        for (int i = 0; i < s.NbChannels; i++)
        {
            int curSubframe = s.Channel[i].CurSubframe;
            totalSamples -= s.Channel[i].DecodedSamples;

            if (offset == s.Channel[i].DecodedSamples
                && subframeLen == s.Channel[i].SubframeLen[curSubframe])
            {
                totalSamples -= s.Channel[i].SubframeLen[curSubframe];
                s.Channel[i].DecodedSamples += s.Channel[i].SubframeLen[curSubframe];
                s.ChannelIndexesForCurSubframe[s.ChannelsForCurSubframe] = i;
                ++s.ChannelsForCurSubframe;
            }
        }

        if (totalSamples == 0)
            s.ParsedAllSubframes = true;

        s.TableIdx = Log2(s.SamplesPerFrame / subframeLen);
        s.NumBands = s.NumSfb[s.TableIdx];
        s.CurSfbOffsetsBase = s.TableIdx * WmaProLimits.MaxBands;
        int curSubwooferCutoff = s.SubwooferCutoffs[s.TableIdx];

        offset += s.SamplesPerFrame >> 1;

        for (int i = 0; i < s.ChannelsForCurSubframe; i++)
            s.Channel[s.ChannelIndexesForCurSubframe[i]].CoeffsOffset = offset;

        s.SubframeLen = subframeLen;
        s.EscLen = Log2(s.SubframeLen - 1) + 1;

        // An extended header, whose length is itself coded two ways.
        if (gb.GetBits1() != 0)
        {
            int numFillBits = (int)gb.GetBits(2);
            if (numFillBits == 0)
            {
                int len = (int)gb.GetBits(4);
                numFillBits = (len == 0 ? 0 : (int)gb.GetBits(len)) + 1;
            }

            if (numFillBits >= 0)
            {
                if (gb.GetBitsCount() + numFillBits > s.NumSavedBits)
                    return false;

                gb.SkipBits(numFillBits);
            }
        }

        if (gb.GetBits1() != 0)
            throw new NotSupportedException(
                "wmapro: the reserved subframe bit is set. FFmpeg reports it as a missing "
              + "feature - its own comment is \"no idea for what the following bit is used\" - "
              + "so there is no reference decode for this stream.");

        if (!DecodeChannelTransform())
            return false;

        for (int i = 0; i < s.ChannelsForCurSubframe; i++)
        {
            int c = s.ChannelIndexesForCurSubframe[i];
            s.Channel[c].TransmitCoefs = gb.GetBits1() != 0;
            if (s.Channel[c].TransmitCoefs)
                transmitCoeffs = true;
        }

        if (transmitCoeffs)
        {
            int quantStep = 90 * s.BitsPerSample >> 4;

            s.TransmitNumVecCoeffs = gb.GetBits1() != 0;
            if (s.TransmitNumVecCoeffs)
            {
                int numBits = Log2((s.SubframeLen + 3) / 4) + 1;
                for (int i = 0; i < s.ChannelsForCurSubframe; i++)
                {
                    int c = s.ChannelIndexesForCurSubframe[i];
                    int numVecCoeffs = (int)gb.GetBits(numBits) << 2;
                    if (numVecCoeffs > s.SubframeLen)
                        return false;
                    s.Channel[c].NumVecCoeffs = numVecCoeffs;
                }
            }
            else
            {
                for (int i = 0; i < s.ChannelsForCurSubframe; i++)
                    s.Channel[s.ChannelIndexesForCurSubframe[i]].NumVecCoeffs = s.SubframeLen;
            }

            // The quantisation step: a six-bit signed delta, with the two extreme values
            // escaping into a run of five-bit groups. The sign comes from WHICH extreme it was.
            int step = gb.GetSBits(6);
            quantStep += step;
            if (step is -32 or 31)
            {
                int sign = (step == 31 ? 1 : 0) - 1;
                int quant = 0;
                while (gb.GetBitsCount() + 5 < s.NumSavedBits
                       && (step = (int)gb.GetBits(5)) == 31)
                {
                    quant += 31;
                }

                quantStep += ((quant + step) ^ sign) - sign;
            }

            if (s.ChannelsForCurSubframe == 1)
            {
                s.Channel[s.ChannelIndexesForCurSubframe[0]].QuantStep = quantStep;
            }
            else
            {
                int modifierLen = (int)gb.GetBits(3);
                for (int i = 0; i < s.ChannelsForCurSubframe; i++)
                {
                    int c = s.ChannelIndexesForCurSubframe[i];
                    s.Channel[c].QuantStep = quantStep;
                    if (gb.GetBits1() != 0)
                    {
                        if (modifierLen != 0)
                            s.Channel[c].QuantStep += (int)gb.GetBits(modifierLen) + 1;
                        else
                            ++s.Channel[c].QuantStep;
                    }
                }
            }

            if (!DecodeScaleFactors())
                return false;
        }

        for (int i = 0; i < s.ChannelsForCurSubframe; i++)
        {
            int c = s.ChannelIndexesForCurSubframe[i];
            if (s.Channel[c].TransmitCoefs && gb.GetBitsCount() < s.NumSavedBits)
                DecodeCoeffs(c);
            else
                Array.Clear(s.Channel[c].Out, s.Channel[c].CoeffsOffset, subframeLen);
        }

        if (transmitCoeffs)
        {
            TxMdct transform = mdct[Log2(subframeLen) - WmaProLimits.BlockMinBits]!;

            InverseChannelTransform();

            for (int i = 0; i < s.ChannelsForCurSubframe; i++)
            {
                int c = s.ChannelIndexesForCurSubframe[i];
                WmaProChannel ch = s.Channel[c];

                // The LFE is low-passed by zeroing everything above its cutoff. This clears the
                // SCRATCH above the cutoff and then the rescaling loop writes below it, which is
                // the order the C uses.
                if (c == s.LfeChannel)
                    Array.Clear(s.Tmp, curSubwooferCutoff, subframeLen - curSubwooferCutoff);

                for (int b = 0; b < s.NumBands; b++)
                {
                    int start = s.SfbOffsets[s.CurSfbOffsetsBase + b];
                    int end = Math.Min(s.SfbOffsets[s.CurSfbOffsetsBase + b + 1], s.SubframeLen);

                    int exp = ch.QuantStep
                            - ((ch.MaxScaleFactor - ch.ScaleFactors[b]) * ch.ScaleFactorStep);
                    float quant = (float)Math.Pow(10.0, exp / 20.0);

                    for (int k = start; k < end; k++)
                        s.Tmp[k] = ch.Out[ch.CoeffsOffset + k] * quant;
                }

                transform.Transform(ch.Out.AsSpan(ch.CoeffsOffset, subframeLen),
                                    s.Tmp.AsSpan(0, subframeLen));
            }
        }

        WmaProWindow();

        for (int i = 0; i < s.ChannelsForCurSubframe; i++)
        {
            int c = s.ChannelIndexesForCurSubframe[i];
            if (s.Channel[c].CurSubframe >= s.Channel[c].NumSubframes)
                return false;
            ++s.Channel[c].CurSubframe;
        }

        return true;
    }

    /// <summary>
    /// <c>decode_frame</c>: one frame out of the reservoir.
    /// </summary>
    /// <returns>True when the trailer bit says more frames follow in this packet.</returns>
    private bool DecodeFrame(float[][] output, out int gotSamples)
    {
        gotSamples = 0;
        int len = 0;

        if (s.LenPrefix)
            len = (int)gb.GetBits(s.Log2FrameSize);

        if (!DecodeTileHdr())
        {
            s.PacketLoss = true;
            return false;
        }

        // The post-processing transform is read and discarded: FFmpeg skips its 4-bit matrix
        // entries without using them, so a decode that honoured them would not match.
        if (s.NbChannels > 1 && gb.GetBits1() != 0)
        {
            if (gb.GetBits1() != 0)
            {
                for (int i = 0; i < s.NbChannels * s.NbChannels; i++)
                    gb.SkipBits(4);
            }
        }

        if (s.DynamicRangeCompression)
            s.DrcGain = (int)gb.GetBits(8);

        if (gb.GetBits1() != 0)
        {
            if (gb.GetBits1() != 0)
                s.TrimStart = (int)gb.GetBits(Log2(s.SamplesPerFrame * 2));

            if (gb.GetBits1() != 0)
                s.TrimEnd = (int)gb.GetBits(Log2(s.SamplesPerFrame * 2));
        }
        else
        {
            s.TrimStart = s.TrimEnd = 0;
        }

        s.ParsedAllSubframes = false;
        for (int i = 0; i < s.NbChannels; i++)
        {
            s.Channel[i].DecodedSamples = 0;
            s.Channel[i].CurSubframe = 0;
            s.Channel[i].ReuseSf = false;
        }

        while (!s.ParsedAllSubframes)
        {
            if (!DecodeSubframe())
            {
                s.PacketLoss = true;
                return false;
            }
        }

        for (int i = 0; i < s.NbChannels; i++)
            Array.Copy(s.Channel[i].Out, 0, output[i], 0, s.SamplesPerFrame);

        // The second half of the IMDCT output is the next frame's overlap, so it moves to the
        // front of the buffer. Skipping this leaves every frame boundary unwindowed.
        for (int i = 0; i < s.NbChannels; i++)
        {
            Array.Copy(s.Channel[i].Out, s.SamplesPerFrame,
                       s.Channel[i].Out, 0, s.SamplesPerFrame >> 1);
        }

        if (s.SkipFrame)
        {
            s.SkipFrame = false;
            gotSamples = 0;
        }
        else
        {
            gotSamples = s.SamplesPerFrame;
        }

        if (s.LenPrefix)
        {
            if (len != gb.GetBitsCount() - s.FrameOffset + 2)
            {
                // FFmpeg's own comment here is "not sure if this is always an error".
                s.PacketLoss = true;
                return false;
            }

            gb.SkipBits(len - (gb.GetBitsCount() - s.FrameOffset) - 1);
        }
        else
        {
            while (gb.GetBitsCount() < s.NumSavedBits && gb.GetBits1() == 0)
            {
            }
        }

        bool moreFrames = gb.GetBits1() != 0;
        ++s.FrameNum;
        return moreFrames;
    }

    /// <summary><c>remaining_bits</c>.</summary>
    private int RemainingBits(ref GetBitContext reader) => s.BufBitSize - reader.GetBitsCount();

    /// <summary>
    /// <c>save_bits</c>: append a whole or partial frame to the bit reservoir.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Without <paramref name="append"/> the reservoir is RESET and the copy starts at the
    /// current byte boundary, keeping the bits already consumed inside that byte so a fast byte
    /// copy is possible; <c>frame_offset</c> records how many of them to skip again when reading
    /// back. With it, the bits up to the next byte boundary are written one group at a time
    /// first, because the source is no longer aligned.
    /// </para>
    /// <para>
    /// That is the whole trick behind a frame spanning packets, and the offset bookkeeping is
    /// the part that cannot be simplified: the reservoir is read with
    /// <c>skip_bits(gb, frame_offset)</c> every time it is re-opened.
    /// </para>
    /// </remarks>
    private void SaveBits(ref GetBitContext source, int len, bool append)
    {
        int buflen;

        if (!append)
        {
            s.FrameOffset = source.GetBitsCount() & 7;
            s.NumSavedBits = s.FrameOffset;
            reservoir.Reset(s.FrameData, WmaProLimits.MaxFrameSize);
            buflen = (s.NumSavedBits + len + 7) >> 3;
        }
        else
        {
            buflen = (reservoir.BitsCount + len + 7) >> 3;
        }

        if (len <= 0 || buflen > WmaProLimits.MaxFrameSize)
        {
            s.PacketLoss = true;
            return;
        }

        s.NumSavedBits += len;

        if (!append)
        {
            CopyBits(source.Buffer!, source.GetBitsCount() >> 3, s.NumSavedBits);
        }
        else
        {
            int align = 8 - (source.GetBitsCount() & 7);
            align = Math.Min(align, len);
            reservoir.PutBits(align, source.GetBits(align));
            len -= align;
            CopyBits(source.Buffer!, source.GetBitsCount() >> 3, len);
        }

        source.SkipBits(len);

        // flush_put_bits on a COPY: the trailing partial byte has to be in frame_data before it
        // is read back, while the writer keeps its position for the next append.
        reservoir.FlushToBufferKeepingPosition();

        gb.InitGetBits8(s.FrameData, (s.NumSavedBits + 7) >> 3);
        gb.SizeInBits = s.NumSavedBits;
        gb.SkipBits(s.FrameOffset);
    }

    /// <summary>
    /// <c>ff_copy_bits</c>: <paramref name="length"/> bits from a byte-aligned source into the
    /// reservoir.
    /// </summary>
    private void CopyBits(byte[] source, int byteOffset, int length)
    {
        int whole = length >> 3;
        for (int i = 0; i < whole; i++)
        {
            byte b = (byteOffset + i) < source.Length ? source[byteOffset + i] : (byte)0;
            reservoir.PutBits(8, b);
        }

        int rest = length & 7;
        if (rest != 0)
        {
            byte b = (byteOffset + whole) < source.Length ? source[byteOffset + whole] : (byte)0;
            reservoir.PutBits(rest, (uint)(b >> (8 - rest)));
        }
    }

    /// <summary>
    /// <c>decode_packet</c>: the packet state machine. Returns bytes consumed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Called repeatedly with the same packet advanced by the previous return value, which is how
    /// FFmpeg's generic audio decode loop drives a decoder that returns a byte count. A packet
    /// can hold several frames, and a frame can span two packets, so neither "one packet, one
    /// frame" nor "one frame, one packet" holds.
    /// </para>
    /// <para>
    /// An EMPTY packet means end of stream and emits the overlap still in hand - half a frame of
    /// real audio that is otherwise simply lost.
    /// </para>
    /// </remarks>
    public int DecodePacket(ReadOnlySpan<byte> packet, float[][] output, out int gotSamples)
    {
        gotSamples = 0;

        if (packet.IsEmpty)
        {
            s.PacketDone = false;
            if (s.EofDone)
                return 0;

            for (int i = 0; i < s.NbChannels; i++)
            {
                Array.Clear(output[i], 0, s.SamplesPerFrame);
                Array.Copy(s.Channel[i].Out, 0, output[i], 0, s.SamplesPerFrame >> 1);
            }

            s.EofDone = true;
            s.PacketDone = true;
            gotSamples = s.SamplesPerFrame;
            return 0;
        }

        // The reader needs an array; the caller's span is copied once per packet rather than
        // per frame, and the buffer is reused.
        if (packetBuffer.Length < packet.Length)
            packetBuffer = new byte[Math.Max(packet.Length, packetBuffer.Length * 2)];
        packet.CopyTo(packetBuffer);

        int bufSize = packet.Length;

        if (s.PacketDone || s.PacketLoss)
        {
            s.PacketDone = false;

            if (bufSize < s.BlockAlign)
            {
                s.PacketLoss = true;
                return -1;
            }

            s.NextPacketStart = bufSize - s.BlockAlign;
            bufSize = s.BlockAlign;
            s.BufBitSize = bufSize << 3;

            pgb.InitGetBits8(packetBuffer, bufSize);

            int packetSequenceNumber = (int)pgb.GetBits(4);
            pgb.SkipBits(2);

            int numBitsPrevFrame = (int)pgb.GetBits(s.Log2FrameSize);

            // A four-bit sequence number that must advance by one. It is the only packet-loss
            // detector the format has.
            if (!s.PacketLoss && ((s.PacketSequenceNumber + 1) & 0xF) != packetSequenceNumber)
                s.PacketLoss = true;

            s.PacketSequenceNumber = packetSequenceNumber;

            if (numBitsPrevFrame > 0)
            {
                int remainingPacketBits = s.BufBitSize - pgb.GetBitsCount();
                if (numBitsPrevFrame >= remainingPacketBits)
                {
                    numBitsPrevFrame = remainingPacketBits;
                    s.PacketDone = true;
                }

                SaveBits(ref pgb, numBitsPrevFrame, append: true);

                if (!s.PacketLoss)
                    DecodeFrame(output, out gotSamples);
            }

            if (s.PacketLoss)
            {
                // Reset the saved bits so a len_prefix == 0 stream does not start decoding an
                // incomplete frame.
                s.NumSavedBits = 0;
                s.PacketLoss = false;
            }
        }
        else
        {
            if (packet.Length < s.NextPacketStart)
            {
                s.PacketLoss = true;
                return -1;
            }

            s.BufBitSize = (packet.Length - s.NextPacketStart) << 3;
            pgb.InitGetBits8(packetBuffer, packet.Length - s.NextPacketStart);
            pgb.SkipBits(s.PacketOffset);

            int frameSize;
            if (s.LenPrefix && RemainingBits(ref pgb) > s.Log2FrameSize
                && (frameSize = (int)pgb.ShowBits(s.Log2FrameSize)) != 0
                && frameSize <= RemainingBits(ref pgb))
            {
                SaveBits(ref pgb, frameSize, append: false);
                if (!s.PacketLoss)
                    s.PacketDone = !DecodeFrame(output, out gotSamples);
            }
            else if (!s.LenPrefix && s.NumSavedBits > gb.GetBitsCount())
            {
                s.PacketDone = !DecodeFrame(output, out gotSamples);
            }
            else
            {
                s.PacketDone = true;
            }
        }

        if (RemainingBits(ref pgb) < 0)
            s.PacketLoss = true;

        if (s.PacketDone && !s.PacketLoss && RemainingBits(ref pgb) > 0)
            SaveBits(ref pgb, RemainingBits(ref pgb), append: false);

        s.PacketOffset = pgb.GetBitsCount() & 7;

        if (s.PacketLoss)
            return -1;

        return pgb.GetBitsCount() >> 3;
    }

    private byte[] packetBuffer = new byte[8192];

    /// <summary>How many samples to drop from the front of the frame just decoded.</summary>
    public int TakeTrimStart()
    {
        int trim = s.TrimStart;
        s.TrimStart = 0;
        return trim;
    }

    /// <summary>How many samples to drop from the end of the frame just decoded.</summary>
    public int TakeTrimEnd()
    {
        int trim = s.TrimEnd;
        s.TrimEnd = 0;
        return trim;
    }

    /// <summary>True once the end-of-stream tail has been emitted.</summary>
    public bool EofDone => s.EofDone;

    /// <summary><c>flush</c>: everything a seek invalidates.</summary>
    public void Flush()
    {
        for (int i = 0; i < s.NbChannels; i++)
            Array.Clear(s.Channel[i].Out);

        s.PacketLoss = true;
        s.PacketDone = false;
        s.NumSavedBits = 0;
        s.PacketOffset = 0;
        s.EofDone = false;
        s.SkipFrame = true;
    }
}
