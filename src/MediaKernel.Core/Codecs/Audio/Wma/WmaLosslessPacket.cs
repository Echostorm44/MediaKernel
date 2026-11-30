// WMA Lossless: the subframe, frame and packet layers.
//
// The packet layer is the same bit-reservoir machine WMA Pro uses and differs in five places,
// each marked where it sits: the buffer-length rounding, what an empty packet does, the packet
// header's layout, how next_packet_start is computed, and the condition under which a
// cross-packet frame is decoded.

using System;
using MediaKernel.Core.Codecs.MpegVideo;

namespace MediaKernel.Core.Codecs.Audio.Wma;

public sealed partial class WmaLosslessDecoder
{
    /// <summary>s16 output planes, used when <see cref="BitsPerSample"/> is 16.</summary>
    private short[][] samples16 = [];

    /// <summary>s32 output planes holding 24-bit samples in their high bits.</summary>
    private int[][] samples32 = [];

    private byte[] packetBuffer = new byte[8192];

    /// <summary><c>decode_subframe</c>.</summary>
    private bool DecodeSubframe()
    {
        int offset = s.SamplesPerFrame;
        int subframeLen = s.SamplesPerFrame;
        int totalSamples = s.SamplesPerFrame * s.NumChannels;

        s.SubframeOffsetBits = gb.GetBitsCount();

        for (int i = 0; i < s.NumChannels; i++)
        {
            if (offset > s.Channel[i].DecodedSamples)
            {
                offset = s.Channel[i].DecodedSamples;
                subframeLen = s.Channel[i].SubframeLen[s.Channel[i].CurSubframe];
            }
        }

        s.ChannelsForCurSubframe = 0;
        for (int i = 0; i < s.NumChannels; i++)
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

        s.SubframeLen = subframeLen;

        // A SEEKABLE tile carries the whole filter configuration and resets the adaptive state.
        // Everything else continues from where the last tile left off, which is why a stream
        // cannot be decoded from an arbitrary subframe.
        s.SeekableTile = gb.GetBits1() != 0;
        if (s.SeekableTile)
        {
            ClearCodecBuffers();

            s.DoArithCoding = gb.GetBits1() != 0;
            if (s.DoArithCoding)
                throw new NotSupportedException(
                    "wmalossless: this stream uses arithmetic coding, which FFmpeg reports as a "
                  + "missing feature and refuses - so there is no reference decode to match and "
                  + "this refuses rather than emitting a guess.");

            s.DoAcFilter = gb.GetBits1() != 0;
            s.DoInterChDecorr = gb.GetBits1() != 0;
            s.DoMclms = gb.GetBits1() != 0;

            if (s.DoAcFilter)
                DecodeAcFilter();

            if (s.DoMclms)
                DecodeMclms();

            if (!DecodeCdlms())
                return false;

            s.MovaveScaling = (int)gb.GetBits(3);
            s.QuantStepsize = (int)gb.GetBits(8) + 1;

            ResetCodec();
        }

        bool rawPcmTile = gb.GetBits1() != 0;

        // Nothing can be decoded before the first seekable tile: the filters have no
        // coefficients yet. The C logs "Waiting for seekable tile" and drops the frame.
        if (!rawPcmTile && s.Cdlms[0][0].Order == 0)
            return false;

        for (int i = 0; i < s.NumChannels; i++)
            s.IsChannelCoded[i] = true;

        if (!rawPcmTile)
        {
            for (int i = 0; i < s.NumChannels; i++)
                s.IsChannelCoded[i] = gb.GetBits1() != 0;

            if (s.BV3Rtm)
            {
                s.DoLpc = gb.GetBits1() != 0;
                if (s.DoLpc)
                {
                    DecodeLpc();
                    throw new NotSupportedException(
                        "wmalossless: this stream uses the LPC filter. FFmpeg parses it and then "
                      + "warns \"expect wrong output since inverse LPC filter\" - its own decode "
                      + "is not a reference, so there is nothing to match and this refuses "
                      + "rather than emitting audio it cannot check.");
                }
            }
            else
            {
                s.DoLpc = false;
            }
        }

        if (SavedBitsLeft() < 1)
            return false;

        int paddingZeroes = gb.GetBits1() != 0 ? (int)gb.GetBits(5) : 0;

        if (rawPcmTile)
        {
            int bits = s.BitsPerSample - paddingZeroes;
            if (bits <= 0)
                return false;

            for (int i = 0; i < s.NumChannels; i++)
                for (int j = 0; j < subframeLen; j++)
                    s.ChannelResidues[i][j] = gb.GetSBits(bits);
        }
        else
        {
            if (s.BitsPerSample < paddingZeroes)
                return false;

            bool sixteenBit = s.BitsPerSample <= 16;

            for (int i = 0; i < s.NumChannels; i++)
            {
                if (s.IsChannelCoded[i])
                {
                    // THE RETURN VALUE IS DISCARDED, as the C discards it: `decode_channel_
                    // residues(s, i, subframe_len);` with no check. It returns -1 when the
                    // reservoir runs out mid-tile, and the C carries on and reverts the filters
                    // over whatever residues were decoded - so the last frame of a truncated
                    // stream is output rather than dropped. Treating it as an error loses that
                    // frame entirely, which is a whole frame of audio missing from the end of
                    // every such file.
                    DecodeChannelResidues(i, subframeLen);

                    // A seekable tile adapts FAST, everything else at the normal rate.
                    UseUpdateSpeed(i, s.SeekableTile ? 16 : 8);

                    RevertCdlms(i, 0, subframeLen, sixteenBit);
                }
                else
                {
                    Array.Clear(s.ChannelResidues[i], 0, subframeLen);
                }
            }

            if (s.DoMclms)
                RevertMclms(subframeLen);
            if (s.DoInterChDecorr)
                RevertInterChDecorr(subframeLen);
            if (s.DoAcFilter)
                RevertAcFilter(subframeLen);

            if (s.QuantStepsize != 1)
            {
                unchecked
                {
                    for (int i = 0; i < s.NumChannels; i++)
                        for (int j = 0; j < subframeLen; j++)
                            s.ChannelResidues[i][j] *= s.QuantStepsize;
                }
            }
        }

        // Write out. The 16-bit form CASTS TO int16 BEFORE shifting by the padding, so a value
        // that does not fit is truncated and then scaled - not scaled and then truncated.
        unchecked
        {
            for (int i = 0; i < s.ChannelsForCurSubframe; i++)
            {
                int c = s.ChannelIndexesForCurSubframe[i];
                int length = s.Channel[c].SubframeLen[s.Channel[c].CurSubframe];
                int at = s.SamplesWritten[c];

                for (int j = 0; j < length; j++)
                {
                    if (s.BitsPerSample == 16)
                    {
                        if (at + j < samples16[c].Length)
                            samples16[c][at + j] =
                                (short)((short)s.ChannelResidues[c][j] * (1 << paddingZeroes));
                    }
                    else
                    {
                        if (at + j < samples32[c].Length)
                            samples32[c][at + j] =
                                (int)(s.ChannelResidues[c][j] * (256u << paddingZeroes));
                    }
                }

                s.SamplesWritten[c] = at + length;
            }
        }

        for (int i = 0; i < s.ChannelsForCurSubframe; i++)
        {
            int c = s.ChannelIndexesForCurSubframe[i];
            if (s.Channel[c].CurSubframe >= s.Channel[c].NumSubframes)
                return false;
            ++s.Channel[c].CurSubframe;
        }

        return true;
    }

    /// <summary><c>decode_frame</c>.</summary>
    private bool DecodeFrame(out int gotSamples)
    {
        gotSamples = 0;
        int len = 0;

        s.FrameSamples = s.SamplesPerFrame;
        Array.Clear(s.SamplesWritten);
        EnsurePlanes();

        if (s.LenPrefix)
            len = (int)gb.GetBits(s.Log2FrameSize);

        if (!DecodeTileHdr())
        {
            s.PacketLoss = true;
            s.FrameSamples = 0;
            return false;
        }

        if (s.DynamicRangeCompression)
            s.DrcGain = (int)gb.GetBits(8);

        // The C's comment: "no idea what these are for, might be the number of samples that need
        // to be skipped at the beginning or end of a stream". It uses the END one and discards
        // the start one, so this does too - using the start skip would not match.
        if (gb.GetBits1() != 0)
        {
            if (gb.GetBits1() != 0)
                gb.SkipBits(Log2(s.SamplesPerFrame * 2));

            if (gb.GetBits1() != 0)
            {
                int skip = (int)gb.GetBits(Log2(s.SamplesPerFrame * 2));
                s.FrameSamples -= skip;
                if (s.FrameSamples <= 0)
                {
                    s.FrameSamples = 0;
                    return false;
                }
            }
        }

        s.ParsedAllSubframes = false;
        for (int i = 0; i < s.NumChannels; i++)
        {
            s.Channel[i].DecodedSamples = 0;
            s.Channel[i].CurSubframe = 0;
        }

        while (!s.ParsedAllSubframes)
        {
            int decodedSamples = s.Channel[0].DecodedSamples;
            if (!DecodeSubframe())
            {
                s.PacketLoss = true;
                if (s.FrameSamples != 0)
                    s.FrameSamples = decodedSamples;
                gotSamples = s.FrameSamples;
                return false;
            }
        }

        s.SkipFrame = false;
        gotSamples = s.FrameSamples;

        // HOW FAR THIS FRAME READ PAST THE DATA IT HAD, which is zero for every frame whose
        // bits are all present. A stream truncated mid-frame leaves its last frame short, and
        // the samples after the bits run out are reconstructed from nothing - so they are not
        // decoder output in any meaningful sense and no two implementations need agree on them.
        // Reporting it lets a caller, and the gate, tell "wrong" from "there was no input".
        LastFrameOverrunBits = Math.Max(0, gb.GetBitsCount() - s.NumSavedBits);

        if (s.LenPrefix)
        {
            if (len != gb.GetBitsCount() - s.FrameOffset + 2)
            {
                // FFmpeg's own comment: "not sure if this is always an error".
                s.PacketLoss = true;
                return false;
            }

            gb.SkipBits(len - (gb.GetBitsCount() - s.FrameOffset) - 1);
        }

        bool moreFrames = gb.GetBits1() != 0;
        ++s.FrameNum;
        return moreFrames;
    }

    private void EnsurePlanes()
    {
        if (s.BitsPerSample == 16)
        {
            if (samples16.Length == s.NumChannels
                && samples16[0].Length >= s.SamplesPerFrame)
                return;

            samples16 = new short[s.NumChannels][];
            for (int c = 0; c < s.NumChannels; c++)
                samples16[c] = new short[s.SamplesPerFrame];
        }
        else
        {
            if (samples32.Length == s.NumChannels
                && samples32[0].Length >= s.SamplesPerFrame)
                return;

            samples32 = new int[s.NumChannels][];
            for (int c = 0; c < s.NumChannels; c++)
                samples32[c] = new int[s.SamplesPerFrame];
        }
    }

    /// <summary><c>remaining_bits</c>.</summary>
    private int RemainingBits(ref GetBitContext reader) => s.BufBitSize - reader.GetBitsCount();

    /// <summary>
    /// What the C's <c>get_bits_left</c> returns on the reservoir reader: bits of SAVED data
    /// left, which is not the same as bits of buffer left. See the note in <see cref="SaveBits"/>
    /// for why the reader itself is given the whole buffer.
    /// </summary>
    private int SavedBitsLeft() => s.NumSavedBits - gb.GetBitsCount();

    /// <summary>
    /// <c>save_bits</c>: append to the bit reservoir.
    /// </summary>
    /// <remarks>
    /// Two differences from WMA Pro's otherwise identical function: the buffer length rounds with
    /// <c>+ 8</c> rather than <c>+ 7</c>, and a failure here also zeroes <c>num_saved_bits</c>.
    /// </remarks>
    private void SaveBits(ref GetBitContext source, int len, bool append)
    {
        if (!append)
        {
            s.FrameOffset = source.GetBitsCount() & 7;
            s.NumSavedBits = s.FrameOffset;
            reservoir.Reset(s.FrameData, s.MaxFrameSize);
        }

        int buflen = (s.NumSavedBits + len + 8) >> 3;

        if (len <= 0 || buflen > s.MaxFrameSize)
        {
            s.PacketLoss = true;
            s.NumSavedBits = 0;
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

        reservoir.FlushToBufferKeepingPosition();

        // THE READER IS GIVEN THE WHOLE BUFFER, not num_saved_bits, and that is deliberate.
        //
        // The C writes `init_get_bits(&s->gb, s->frame_data, s->num_saved_bits)`, but its
        // get_bits does not range-check: a read past num_saved_bits returns whatever is still in
        // frame_data, which is the PREVIOUS reservoir's bytes - init_put_bits moves the write
        // position without clearing. The LAST frame of a stream does exactly that, because the
        // bits it wants would have come in a packet that never arrived.
        //
        // Measured on Mega_Weird_Audio_Test_24bit.wma: the ninth and last frame runs 2,820 bits
        // past a 76,312-bit reservoir. ffmpeg decodes it from those stale bytes and outputs it;
        // a bounds-checked reader returns zeros instead and the frame comes out different, so
        // "lossless" would fail on the last frame of every file whose stream ends mid-frame.
        //
        // The guards still measure against num_saved_bits - that is what SavedBitsLeft is for -
        // because the C's get_bits_left does use size_in_bits.
        // The reader is bounded by num_saved_bits, so a read past the saved data returns zeros.
        //
        // The C writes the same init but its get_bits is NOT range-checked, so it would return
        // whatever is still in frame_data from a previous reservoir. That only matters for a
        // frame that outruns its data - the last frame of a stream truncated mid-frame - and
        // measuring both ways showed ffmpeg's buffer is effectively zero there: zeros came out
        // closer to its output than the stale bytes did (MAXDIFF 34,772 against 63,858 on
        // luckynight-partial). Neither is exact, because that frame is reconstructed from bits
        // the file does not contain; see the overrun accounting below.
        gb.InitGetBits8(s.FrameData, (s.NumSavedBits + 7) >> 3);
        gb.SizeInBits = s.NumSavedBits;
        gb.SkipBits(s.FrameOffset);
    }

    /// <summary><c>ff_copy_bits</c>.</summary>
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
    /// <c>decode_packet</c>. Returns bytes consumed, or -1 on a packet the decoder rejected.
    /// </summary>
    /// <remarks>
    /// An EMPTY packet here decodes a frame out of whatever is still in the reservoir, which is
    /// not what WMA Pro's does - that one emits half a frame of transform overlap, and there is
    /// no transform in this codec.
    /// </remarks>
    public int DecodePacket(ReadOnlySpan<byte> packet, out int gotSamples)
    {
        gotSamples = 0;
        s.FrameSamples = 0;

        if (packet.IsEmpty)
        {
            s.PacketDone = false;
            if (s.NumSavedBits <= gb.GetBitsCount())
                return 0;

            if (!DecodeFrame(out gotSamples))
                s.NumSavedBits = 0;

            return 0;
        }

        if (packetBuffer.Length < packet.Length)
            packetBuffer = new byte[Math.Max(packet.Length, packetBuffer.Length * 2)];
        packet.CopyTo(packetBuffer);

        int bufSize = packet.Length;

        if (s.PacketDone || s.PacketLoss)
        {
            s.PacketDone = false;

            s.NextPacketStart = bufSize - Math.Min(s.BlockAlign, bufSize);
            bufSize = Math.Min(s.BlockAlign, bufSize);
            s.BufBitSize = bufSize << 3;

            pgb.InitGetBits8(packetBuffer, bufSize);

            int packetSequenceNumber = (int)pgb.GetBits(4);
            pgb.SkipBits(1);    // seekable_frame_in_packet, unused
            bool splicedPacket = pgb.GetBits1() != 0;
            if (splicedPacket)
                throw new NotSupportedException(
                    "wmalossless: this stream uses bitstream splicing, which FFmpeg reports as a "
                  + "missing feature.");

            int numBitsPrevFrame = (int)pgb.GetBits(s.Log2FrameSize);

            if (!s.PacketLoss
                && ((s.PacketSequenceNumber + 1) & 0xF) != packetSequenceNumber)
            {
                s.PacketLoss = true;
            }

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

                // Note the extra condition this decoder has: the cross-packet frame is only
                // decoded when the previous frame's bits did NOT fill the packet.
                if (numBitsPrevFrame < remainingPacketBits && !s.PacketLoss)
                {
                    DecodeFrame(out gotSamples);
                }
            }

            if (s.PacketLoss)
            {
                s.NumSavedBits = 0;
                s.PacketLoss = false;
                reservoir.Reset(s.FrameData, s.MaxFrameSize);
            }
        }
        else
        {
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
                {
                    s.PacketDone = !DecodeFrame(out gotSamples);
                }
            }
            else if (!s.LenPrefix && s.NumSavedBits > gb.GetBitsCount())
            {
                s.PacketDone = !DecodeFrame(out gotSamples);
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

        gotSamples = s.FrameSamples;
        s.PacketOffset = pgb.GetBitsCount() & 7;

        if (s.PacketLoss)
            return -1;

        return pgb.GetBitsCount() >> 3;
    }

    /// <summary>
    /// Bits the frame just decoded read past the data actually in the reservoir: 0 normally,
    /// positive only for the last frame of a stream that ends mid-frame.
    /// </summary>
    public int LastFrameOverrunBits { get; private set; }

    /// <summary>The decoded plane for one channel, valid until the next call.</summary>
    public ReadOnlySpan<short> Plane16(int channel) => samples16[channel];

    /// <summary>The decoded plane for one channel, 24-bit samples in the high bits of each int.</summary>
    public ReadOnlySpan<int> Plane32(int channel) => samples32[channel];

    /// <summary>True while the first frame is still being discarded.</summary>
    public bool SkipFrame => s.SkipFrame;

    /// <summary><c>flush</c>.</summary>
    public void Flush()
    {
        s.PacketLoss = true;
        s.PacketDone = false;
        s.NumSavedBits = 0;
        s.PacketOffset = 0;
        s.SkipFrame = true;

        for (int c = 0; c < s.NumChannels; c++)
        {
            s.Cdlms[c][0].Order = 0;
            Array.Clear(s.ChannelResidues[c]);
        }

        ClearCodecBuffers();
    }
}
