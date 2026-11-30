// MediaKernel - WavPack decoder: the block header and its metadata sub-blocks.
//
// A translation of wavpack_decode_block from ffmpeg-master/libavcodec/wavpack.c. Everything the
// decorrelation and entropy coder need arrives through here: the terms, the weights, the sample
// history, the entropy medians, the hybrid parameters and the int32/float descriptors. It is
// parsing rather than arithmetic, and the failure mode is different in kind — a misparse does not
// produce slightly wrong audio, it feeds plausible-looking rubbish to code that is already known
// correct.

using System;
using System.Buffers.Binary;

using LsbFirstBitReader = MediaKernel.Core.Codecs.Audio.Tta.TtaBitReader;

namespace MediaKernel.Core.Codecs.Audio.WavPack;

/// <summary>What a parsed block turned out to contain, and how to decode it.</summary>
public struct WavPackBlockInfo
{
    /// <summary>Samples this block carries.</summary>
    public int Samples;

    /// <summary>The block's 32-bit flag word, straight from the header.</summary>
    public uint FrameFlags;

    /// <summary>The CRC the block claims over its decoded audio.</summary>
    public uint Crc;

    /// <summary>Output format the flags select.</summary>
    public WavPackSampleType SampleType;

    /// <summary>Bits per sample as originally encoded, which is not the output width.</summary>
    public int OriginalBitsPerSample;

    /// <summary>Two channels of output.</summary>
    public bool Stereo;

    /// <summary>Two channels actually <i>coded</i>, which false-stereo blocks make false.</summary>
    public bool StereoIn;

    /// <summary>Sample rate, already multiplied by the DSD rate factor.</summary>
    public int SampleRate;

    /// <summary>Channel count from a channel-info sub-block, or 0 when absent.</summary>
    public int Channels;

    /// <summary>Channel mask from a channel-info sub-block, or 0 when absent.</summary>
    public ulong ChannelMask;

    /// <summary>Whether the stream spans several blocks per packet.</summary>
    public bool MultiBlock;

    /// <summary>Whether a DSD sub-block was present.</summary>
    public bool IsDsd;

    /// <summary>DSD encoding mode: 0 copy, 1 fast, 3 high.</summary>
    public int DsdMode;

    /// <summary>
    /// Where the DSD payload starts within the block, or -1 when there is no DSD sub-block.
    /// </summary>
    /// <remarks>
    /// This is the sub-block's data with its FIRST TWO BYTES SKIPPED, which is what
    /// <c>wavpack.c</c> does: those two are the rate shift and the encoding mode, both already
    /// consumed by the parser into <see cref="SampleRate"/> and <see cref="DsdMode"/>, and the C
    /// says so by initialising its byte reader with <c>gb.buffer, size - 2</c> after reading
    /// them. Reported as an offset for the same reason <see cref="DataOffset"/> is.
    /// </remarks>
    public int DsdDataOffset;

    /// <summary>How many bytes of DSD payload, excluding the rate and mode bytes.</summary>
    public int DsdDataLength;

    /// <summary>
    /// Where the packed-samples sub-block starts within the block, or -1 when absent.
    /// </summary>
    /// <remarks>
    /// The parser reports offsets rather than constructing the bit readers itself, because a
    /// reader is a <c>ref struct</c> and cannot be returned in a field. The caller builds one
    /// over <c>block.Slice(DataOffset, DataLength)</c>. That also keeps the parser free of
    /// decoder state, so there is nothing per-call hidden in a static.
    /// </remarks>
    public int DataOffset;

    /// <summary>How many bytes of packed samples.</summary>
    public int DataLength;

    /// <summary>Where the extra-bits sub-block starts, or -1 when absent.</summary>
    public int ExtraBitsOffset;

    /// <summary>How many bytes of extra-bits data, including its leading 32-bit CRC.</summary>
    public int ExtraBitsLength;
}

/// <summary>
/// WavPack's block parser: the 32-bit header fields and the metadata sub-blocks.
/// </summary>
public static class WavPackBlock
{
    /// <summary>
    /// <c>wavpack_decode_block</c>'s parsing half: fills the unpack state from one block.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Three sub-blocks store their contents in reverse.</b> The terms, the weights and the
    /// sample history are all written to <c>decorr[terms - i - 1]</c>, because the encoder applied
    /// the passes in the opposite order to the one the decoder undoes them in. Reading them
    /// forwards produces a decoder that runs the right passes with the wrong parameters, which
    /// decodes to audio rather than to an error.
    /// </para>
    /// <para>
    /// <b>The weight correction is asymmetric on purpose.</b> A stored weight is multiplied by 8
    /// and then, <i>only when positive</i>, nudged up by <c>(w + 64) &gt;&gt; 7</c>. Applying it
    /// to negative weights too — the natural thing to write — biases every negative weight by
    /// about 0.8%, which is far too small to look like a bug and quite large enough to fail a CRC.
    /// </para>
    /// <para>
    /// <b>A sub-block's declared size is in 16-bit words</b>, so it is doubled, and the
    /// <see cref="WavPackIdFlags.Odd"/> flag then means one byte of that is padding — subtracted
    /// from the usable size but still skipped at the end of the iteration. Bounds are checked
    /// against the <i>undecremented</i> size, which is what is actually present.
    /// </para>
    /// <para>
    /// <b>Not every malformed sub-block is fatal.</b> The C skips and continues for a bad
    /// entropy, hybrid or int32 descriptor, and only refuses outright for a missing channel count
    /// or sample rate; and an extra-bits block that is too short for the samples it must cover
    /// <i>clears the flag</i> rather than failing, so the block decodes without its extra
    /// precision. Those distinctions are preserved, because turning a skip into a refusal makes
    /// files stop playing that FFmpeg plays.
    /// </para>
    /// </remarks>
    /// <returns>
    /// <c>true</c> when the block is complete enough to decode. On <c>false</c>,
    /// <paramref name="refusal"/> says why.
    /// </returns>
    public static bool TryParse(ReadOnlySpan<byte> block, ref WavPackUnpackState state,
                                out WavPackBlockInfo info, out string? refusal)
    {
        info = default;
        refusal = null;

        if (block.Length < 12)
        {
            refusal = $"a block needs at least 12 bytes of header, got {block.Length}";
            return false;
        }

        // Each block starts fresh: the C memsets decorr and the channel state, and leaves a stale
        // value in neither. Carrying a previous block's terms over would decode silently.
        state.Decorr ??= new Decorr[WavPackConstants.MaxTerms];
        Array.Clear(state.Decorr);
        state.Entropy = default;
        state.Terms = 0;
        state.ExtraBits = 0;
        state.And = 0;
        state.Or = 0;
        state.Shift = 0;
        state.PostShift = 0;
        state.GotExtraBits = false;
        state.FloatFlag = 0;
        state.FloatShift = 0;
        state.FloatMaxExp = 0;

        int offset = 0;
        info.Samples = (int)ReadLe32(block, ref offset);
        info.FrameFlags = ReadLe32(block, ref offset);
        uint flags = info.FrameFlags;

        info.SampleType =
            (flags & (WavPackConstants.FloatData | WavPackConstants.DsdData)) != 0
                ? WavPackSampleType.FloatPlanar
                : (flags & 0x03) <= 1
                    ? WavPackSampleType.Int16Planar
                    : WavPackSampleType.Int32Planar;

        int bytesPerSample = info.SampleType == WavPackSampleType.Int16Planar ? 2 : 4;
        info.OriginalBitsPerSample = (int)(((flags & 0x03) + 1) << 3);
        info.MultiBlock =
            (flags & WavPackConstants.SingleBlock) != WavPackConstants.SingleBlock;

        info.Stereo = (flags & WavPackConstants.Mono) == 0;
        info.StereoIn = (flags & WavPackConstants.FalseStereo) != 0 ? false : info.Stereo;
        state.Joint = (flags & WavPackConstants.JointStereo) != 0;
        state.Hybrid = (flags & WavPackConstants.HybridMode) != 0;
        state.Entropy.StereoIn = info.StereoIn;
        state.Entropy.Hybrid = state.Hybrid;
        state.Entropy.HybridBitrate = (flags & WavPackConstants.HybridBitrate) != 0;

        state.PostShift = bytesPerSample * 8 - info.OriginalBitsPerSample
                          + (int)((flags >> 13) & 0x1f);

        if (state.PostShift < 0 || state.PostShift > 31)
        {
            refusal = $"post_shift is {state.PostShift}, outside 0..31";
            return false;
        }

        // -1 shifted left is the C's own idiom here and it is doing real work: the result is a
        // sign-extended mask, so the minimum clip for 16-bit originals is -32768 rather than 0.
        state.HybridMaxClip = (int)((1L << (info.OriginalBitsPerSample - 1)) - 1);
        state.HybridMinClip = (int)(ulong.MaxValue << (info.OriginalBitsPerSample - 1));

        info.Crc = ReadLe32(block, ref offset);
        state.Samples = info.Samples;

        bool gotTerms = false, gotWeights = false, gotSamples = false;
        bool gotEntropy = false, gotPcm = false, gotFloat = false, gotHybrid = false;
        int customSampleRate = 0;
        int rateMultiplier = 1;
        int dataStart = -1, dataLength = 0;
        int extraStart = -1, extraLength = 0;
        int dsdStart = -1, dsdLength = 0;

        // ── the metadata sub-blocks ──
        while (offset < block.Length)
        {
            int id = block[offset++];

            if (offset >= block.Length)
                break;

            int size = block[offset++];

            if ((id & WavPackIdFlags.Long) != 0)
            {
                if (offset + 2 > block.Length)
                    break;

                size |= BinaryPrimitives.ReadUInt16LittleEndian(block[offset..]) << 8;
                offset += 2;
            }

            size <<= 1;         // declared in 16-bit words
            int storedSize = size;

            if ((id & WavPackIdFlags.Odd) != 0)
                size--;

            if (size < 0)
            {
                // The C logs and BREAKS rather than returning: whatever was parsed so far may
                // still be a decodable block.
                break;
            }

            if (block.Length - offset < storedSize)
                break;

            int body = offset;
            var payload = block.Slice(body, size);

            switch ((WavPackId)(id & WavPackIdFlags.Mask))
            {
                case WavPackId.DecTerms:
                    if (size > WavPackConstants.MaxTerms)
                    {
                        state.Terms = 0;
                        break;
                    }

                    state.Terms = size;
                    for (int i = 0; i < state.Terms; i++)
                    {
                        byte val = payload[i];
                        // Reverse order: the encoder applied the passes the other way round.
                        state.Decorr[state.Terms - i - 1].Value = (val & 0x1F) - 5;
                        state.Decorr[state.Terms - i - 1].Delta = val >> 5;
                    }

                    gotTerms = true;
                    break;

                case WavPackId.DecWeights:
                {
                    if (!gotTerms)
                        break;

                    int weights = size >> (info.StereoIn ? 1 : 0);
                    if (weights > WavPackConstants.MaxTerms || weights > state.Terms)
                        break;

                    int p = 0;
                    for (int i = 0; i < weights; i++)
                    {
                        ref Decorr decorr = ref state.Decorr[state.Terms - i - 1];

                        decorr.WeightA = (sbyte)payload[p++] * (1 << 3);
                        // Only when POSITIVE. Applying this to negative weights too biases them
                        // by ~0.8% - too small to look wrong, large enough to fail a CRC.
                        if (decorr.WeightA > 0)
                            decorr.WeightA += (decorr.WeightA + 64) >> 7;

                        if (info.StereoIn)
                        {
                            decorr.WeightB = (sbyte)payload[p++] * (1 << 3);
                            if (decorr.WeightB > 0)
                                decorr.WeightB += (decorr.WeightB + 64) >> 7;
                        }
                    }

                    gotWeights = true;
                    break;
                }

                case WavPackId.DecSamples:
                {
                    if (!gotTerms)
                        break;

                    int consumed = 0;
                    int p = 0;

                    // Backwards through the passes, stopping when the sub-block runs out: a
                    // block may carry history for only some of its terms.
                    for (int i = state.Terms - 1; i >= 0 && consumed < size; i--)
                    {
                        ref Decorr decorr = ref state.Decorr[i];

                        if (decorr.Value > 8)
                        {
                            decorr.SamplesA[0] = WavPackData.Exp2Of(ReadLe16(payload, ref p));
                            decorr.SamplesA[1] = WavPackData.Exp2Of(ReadLe16(payload, ref p));

                            if (info.StereoIn)
                            {
                                decorr.SamplesB[0] = WavPackData.Exp2Of(ReadLe16(payload, ref p));
                                decorr.SamplesB[1] = WavPackData.Exp2Of(ReadLe16(payload, ref p));
                                consumed += 4;
                            }

                            consumed += 4;
                        }
                        else if (decorr.Value < 0)
                        {
                            // Two values, and the count advances by FOUR even in mono. Not a
                            // typo in the C - the cross-channel terms always store a pair.
                            decorr.SamplesA[0] = WavPackData.Exp2Of(ReadLe16(payload, ref p));
                            decorr.SamplesB[0] = WavPackData.Exp2Of(ReadLe16(payload, ref p));
                            consumed += 4;
                        }
                        else
                        {
                            for (int j = 0; j < decorr.Value; j++)
                            {
                                decorr.SamplesA[j] = WavPackData.Exp2Of(ReadLe16(payload, ref p));
                                if (info.StereoIn)
                                {
                                    decorr.SamplesB[j] =
                                        WavPackData.Exp2Of(ReadLe16(payload, ref p));
                                }
                            }

                            consumed += decorr.Value * 2 * (info.StereoIn ? 2 : 1);
                        }
                    }

                    gotSamples = true;
                    break;
                }

                case WavPackId.Entropy:
                {
                    int expected = 6 * (info.StereoIn ? 2 : 1);
                    if (size != expected)
                        break;      // skipped, not fatal

                    int p = 0;
                    for (int j = 0; j <= (info.StereoIn ? 1 : 0); j++)
                    {
                        for (int i = 0; i < 3; i++)
                            state.Entropy.Channels[j].Median[i] =
                                WavPackData.Exp2Of(ReadLe16(payload, ref p));
                    }

                    gotEntropy = true;
                    break;
                }

                case WavPackId.Hybrid:
                {
                    int p = 0;
                    int remaining = size;
                    int channels = info.StereoIn ? 2 : 1;

                    if (state.Entropy.HybridBitrate)
                    {
                        for (int i = 0; i < channels; i++)
                        {
                            state.Entropy.Channels[i].SlowLevel =
                                WavPackData.Exp2Of(ReadLe16(payload, ref p));
                            remaining -= 2;
                        }
                    }

                    for (int i = 0; i < channels; i++)
                    {
                        state.Entropy.Channels[i].BitrateAcc =
                            (uint)BinaryPrimitives.ReadUInt16LittleEndian(payload[p..]) << 16;
                        p += 2;
                        remaining -= 2;
                    }

                    // The delta is OPTIONAL: when the sub-block has nothing left it is zero, not
                    // carried over from a previous block.
                    for (int i = 0; i < channels; i++)
                    {
                        state.Entropy.Channels[i].BitrateDelta = remaining > 0
                            ? (uint)WavPackData.Exp2Of(ReadLe16(payload, ref p))
                            : 0u;
                    }

                    gotHybrid = true;
                    break;
                }

                case WavPackId.Int32Info:
                {
                    if (size != 4)
                        break;      // skipped, not fatal

                    byte v0 = payload[0], v1 = payload[1], v2 = payload[2], v3 = payload[3];

                    if (v0 > 30)
                        break;      // the C logs and continues, leaving extra_bits at zero

                    state.ExtraBits = v0;

                    // Three descriptors, each overriding the shift, and the LAST one that is
                    // non-zero wins because they are separate ifs rather than a switch.
                    if (v1 != 0)
                        state.Shift = v1;

                    if (v2 != 0)
                    {
                        state.And = state.Or = 1;
                        state.Shift = v2;
                    }

                    if (v3 != 0)
                    {
                        state.And = 1;
                        state.Shift = v3;
                    }

                    if (state.Shift > 31)
                    {
                        state.And = state.Or = state.Shift = 0;
                        break;
                    }

                    // The original WavPack decoder treats 32-bit lossy audio as 24-bit so that
                    // clipping lands in the right place; FFmpeg copies that, and a port that
                    // "corrects" it clips 32-bit hybrid files wrongly.
                    if (state.Hybrid && bytesPerSample == 4
                        && state.PostShift < 8 && state.Shift > 8)
                    {
                        state.PostShift += 8;
                        state.Shift -= 8;
                        state.HybridMaxClip >>= 8;
                        state.HybridMinClip >>= 8;
                    }

                    break;
                }

                case WavPackId.FloatInfo:
                    if (size != 4)
                        break;      // skipped, not fatal

                    state.FloatFlag = payload[0];
                    state.FloatShift = payload[1];
                    state.FloatMaxExp = payload[2];

                    if (state.FloatShift > 31)
                    {
                        state.FloatShift = 0;
                        break;
                    }

                    gotFloat = true;
                    break;

                case WavPackId.Data:
                    dataStart = body;
                    dataLength = size;
                    gotPcm = true;
                    break;

                case WavPackId.DsdData:
                    if (size < 2)
                        break;

                    rateMultiplier = payload[0];
                    if (rateMultiplier > 30)
                    {
                        refusal = $"DSD rate shift is {rateMultiplier}, above 30";
                        return false;
                    }

                    rateMultiplier = 1 << rateMultiplier;
                    info.DsdMode = payload[1];

                    if (info.DsdMode != 0 && info.DsdMode != 1 && info.DsdMode != 3)
                    {
                        refusal = $"DSD encoding mode {info.DsdMode} is not 0, 1 or 3";
                        return false;
                    }

                    dsdStart = body + 2;
                    dsdLength = size - 2;
                    info.IsDsd = true;
                    break;

                case WavPackId.ExtraBits:
                    if (size <= 4)
                        break;

                    extraStart = body;
                    extraLength = size;
                    state.GotExtraBits = true;
                    break;

                case WavPackId.ChanInfo:
                {
                    if (size <= 1)
                    {
                        refusal = $"channel-info sub-block is {size} bytes, too short to name a " +
                                  "channel count";
                        return false;
                    }

                    info.Channels = payload[0];
                    int p = 1;

                    // The mask width is implied by the sub-block length, and the two longest
                    // forms also extend the channel COUNT by four more bits.
                    switch (size - 2)
                    {
                        case 0: info.ChannelMask = payload[p]; break;
                        case 1: info.ChannelMask =
                            BinaryPrimitives.ReadUInt16LittleEndian(payload[p..]); break;
                        case 2: info.ChannelMask = ReadLe24(payload, p); break;
                        case 3: info.ChannelMask =
                            BinaryPrimitives.ReadUInt32LittleEndian(payload[p..]); break;
                        case 4:
                            info.Channels |= (payload[p + 1] & 0xF) << 8;
                            info.Channels += 1;
                            info.ChannelMask = ReadLe24(payload, p + 2);
                            break;
                        case 5:
                            info.Channels |= (payload[p + 1] & 0xF) << 8;
                            info.Channels += 1;
                            info.ChannelMask =
                                BinaryPrimitives.ReadUInt32LittleEndian(payload[(p + 2)..]);
                            break;
                        default:
                            // The C logs and falls through with chmask unset, which is a
                            // recoverable state - the default layout is used.
                            break;
                    }

                    break;
                }

                case WavPackId.SampleRate:
                    if (size != 3)
                    {
                        refusal = $"custom sample-rate sub-block is {size} bytes, not 3";
                        return false;
                    }

                    customSampleRate = (int)ReadLe24(payload, 0);
                    break;

                default:
                    break;      // unknown sub-blocks are skipped, which is how the format extends
            }

            offset = body + size;

            // The odd-length pad byte, skipped whether or not the sub-block was understood.
            if ((id & WavPackIdFlags.Odd) != 0)
                offset++;
        }

        // ── what a decodable block must have ──
        if (gotPcm)
        {
            if (!gotTerms) { refusal = "no decorrelation-terms sub-block"; return false; }
            if (!gotWeights) { refusal = "no decorrelation-weights sub-block"; return false; }
            if (!gotSamples) { refusal = "no decorrelation-samples sub-block"; return false; }
            if (!gotEntropy) { refusal = "no entropy sub-block"; return false; }

            if (state.Hybrid && !gotHybrid)
            {
                refusal = "the block is hybrid but carries no hybrid configuration";
                return false;
            }

            if (!gotFloat && info.SampleType == WavPackSampleType.FloatPlanar)
            {
                refusal = "float output was selected but no float-info sub-block is present";
                return false;
            }

            if (state.GotExtraBits && info.SampleType != WavPackSampleType.FloatPlanar)
            {
                // Short extra-bits data CLEARS the flag rather than refusing: the block still
                // decodes, without its extra precision. A refusal here stops files playing that
                // FFmpeg plays.
                int available = (extraLength - 4) * 8;
                int wanted = state.Samples * state.ExtraBits << (info.StereoIn ? 1 : 0);
                if (available < wanted)
                    state.GotExtraBits = false;
            }
        }

        if (!gotPcm && !info.IsDsd)
        {
            refusal = "neither packed samples nor DSD data were found in the block";
            return false;
        }

        int rateIndex = (int)((flags >> 23) & 0xf);
        if (rateIndex == 0xf)
        {
            if (customSampleRate == 0)
            {
                refusal = "the block asks for a custom sample rate and carries none";
                return false;
            }

            info.SampleRate = customSampleRate;
        }
        else
        {
            info.SampleRate = WavPackConstants.Rates[rateIndex];
        }

        if ((long)info.SampleRate * rateMultiplier > int.MaxValue)
        {
            refusal = $"sample rate {info.SampleRate} times the DSD factor {rateMultiplier} " +
                      "overflows";
            return false;
        }

        info.SampleRate *= rateMultiplier;

        info.DataOffset = dataStart;
        info.DataLength = dataLength;
        info.ExtraBitsOffset = extraStart;
        info.ExtraBitsLength = extraLength;
        info.DsdDataOffset = dsdStart;
        info.DsdDataLength = dsdLength;
        return true;
    }

    private static uint ReadLe32(ReadOnlySpan<byte> data, ref int offset)
    {
        uint value = BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
        offset += 4;
        return value;
    }

    private static short ReadLe16(ReadOnlySpan<byte> data, ref int offset)
    {
        short value = BinaryPrimitives.ReadInt16LittleEndian(data[offset..]);
        offset += 2;
        return value;
    }

    private static uint ReadLe24(ReadOnlySpan<byte> data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16));
}
