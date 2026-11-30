// MediaKernel - WavPack decoder: the frame entry point that ties the pieces together.
//
// A translation of wavpack_decode_frame from ffmpeg-master/libavcodec/wavpack.c. A packet holds
// one or more blocks, each carrying one or two channels, and the frame is complete only when the
// blocks between them have supplied every channel the stream declares.

using System;

using MediaKernel.Core.Codecs;

using LsbFirstBitReader = MediaKernel.Core.Codecs.Audio.Tta.TtaBitReader;

namespace MediaKernel.Core.Codecs.Audio.WavPack;

/// <summary>One decoded frame: planar channels in whichever format the block selected.</summary>
public sealed class WavPackFrame
{
    /// <summary>Samples per channel.</summary>
    public int Samples;

    /// <summary>Channels actually filled.</summary>
    public int Channels;

    /// <summary>Sample rate, including any DSD multiplier.</summary>
    public int SampleRate;

    /// <summary>Bits per sample as originally encoded, which is not the output width.</summary>
    public int OriginalBitsPerSample;

    /// <summary>Output format every block in the frame agreed on.</summary>
    public WavPackSampleType SampleType;

    /// <summary>16-bit planar output, used when <see cref="SampleType"/> says so.</summary>
    public short[][] Planes16 = [];

    /// <summary>32-bit planar output.</summary>
    public int[][] Planes32 = [];

    /// <summary>Float planar output.</summary>
    public float[][] PlanesFloat = [];
}

/// <summary>
/// WavPack's frame decoder: walks a packet's blocks and decodes each one's channels.
/// </summary>
/// <remarks>
/// <para>
/// One instance per stream, and — as everywhere in this project — <b>one instance per thread</b>.
/// It holds the per-block unpack state so that a frame does not allocate it afresh.
/// </para>
/// <para>
/// A packet is the run of blocks from the one flagged initial to the one flagged final, and the
/// demuxer hands it over whole, headers included. Each block's 32-byte header ends with the three
/// fields the block parser reads first — sample count, flags and CRC — so the body handed to the
/// parser starts 20 bytes into the header rather than after it.
/// </para>
/// </remarks>
public sealed class WavPackDecoder
{
    private WavPackUnpackState state;
    private readonly WavPackFrame frame = new();

    // DSD, allocated only once a DSD stream actually arrives - a PCM-only decoder should not
    // carry a 40 KB lookup buffer and a per-channel filter FIFO it will never read.
    private WavPackDsd.State? dsdState;
    private byte[][] dsdPlanes = [];
    private Dsd.DsdDec? dsdFilter;
    private int dsdFilterChannels;

    /// <summary>Why the last decode failed, when it did.</summary>
    public string? Refusal { get; private set; }

    /// <summary>
    /// Decodes one packet into planar channels.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A mono block in a stereo stream is duplicated, not left silent.</b> False stereo —
    /// a stereo stream whose two channels happen to be identical — codes one channel and sets a
    /// flag, and FFmpeg copies the decoded plane across. Skipping that gives a file that plays at
    /// half volume on one side, which sounds like a mixing choice rather than a bug.
    /// </para>
    /// <para>
    /// <b>The channel count is checked at the end, not assumed.</b> A packet whose blocks supply
    /// fewer channels than the stream declares is refused, because the unfilled planes would be
    /// silence that nothing distinguishes from real silence.
    /// </para>
    /// </remarks>
    public WavPackFrame? Decode(ReadOnlySpan<byte> packet, int declaredChannels)
    {
        Refusal = null;

        if (packet.Length <= WavPackConstants.HeaderSize)
        {
            Refusal = $"a packet needs more than {WavPackConstants.HeaderSize} bytes, " +
                      $"got {packet.Length}";
            return null;
        }

        // The first block's header names the frame's sample count and modulation.
        int samples = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(
            packet[20..]);
        uint firstFlags = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(
            packet[24..]);

        if (samples <= 0 || samples > WavPackConstants.MaxSamples)
        {
            Refusal = $"the packet declares {samples} samples, outside 1..{WavPackConstants.MaxSamples}";
            return null;
        }

        bool packetIsDsd = (firstFlags & WavPackConstants.DsdData) != 0;

        int channelOffset = 0;
        int blockNumber = 0;
        int offset = 0;
        bool haveFormat = false;

        while (packet.Length - offset > WavPackConstants.HeaderSize)
        {
            // The stored size counts the 24 header bytes that follow the size field, and the body
            // the parser wants starts at header offset 20 - so the parser sees size - 12 bytes.
            int storedSize = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(
                packet[(offset + 4)..]);
            int bodySize = storedSize - 12;
            int bodyStart = offset + 20;
            int available = packet.Length - bodyStart;

            if (bodySize <= 0 || bodySize > available)
            {
                Refusal = $"block {blockNumber} declares a {bodySize}-byte body with " +
                          $"{available} bytes left in the packet";
                return null;
            }

            var body = packet.Slice(bodyStart, bodySize);

            if (!WavPackBlock.TryParse(body, ref state, out var info, out string? why))
            {
                Refusal = $"block {blockNumber}: {why}";
                return null;
            }

            if (info.Samples != samples)
            {
                Refusal = $"block {blockNumber} carries {info.Samples} samples where the packet " +
                          $"declares {samples} - a mismatched sequence";
                return null;
            }

            if (info.IsDsd != packetIsDsd)
            {
                Refusal = $"block {blockNumber} mixes DSD and PCM within one packet";
                return null;
            }

            if (!haveFormat)
            {
                PrepareFrame(info, samples, declaredChannels);
                haveFormat = true;
            }
            else if (info.SampleType != frame.SampleType)
            {
                Refusal = $"block {blockNumber} is {info.SampleType} where the frame is " +
                          $"{frame.SampleType}";
                return null;
            }

            int channelsThisBlock = info.Stereo ? 2 : 1;
            if (channelOffset + channelsThisBlock > declaredChannels)
            {
                Refusal = $"block {blockNumber} would write channel " +
                          $"{channelOffset + channelsThisBlock - 1} of a {declaredChannels}" +
                          "-channel stream";
                return null;
            }

            if (info.IsDsd)
            {
                if (!DecodeDsdBlock(body, in info, samples, declaredChannels, channelOffset,
                                    out string? dsdWhy))
                {
                    Refusal = $"block {blockNumber}: {dsdWhy}";
                    return null;
                }

                channelOffset += channelsThisBlock;
                offset = bodyStart + bodySize;
                blockNumber++;
                continue;
            }

            if (info.DataOffset < 0)
            {
                Refusal = $"block {blockNumber} has no packed-samples sub-block";
                return null;
            }

            var reader = new LsbFirstBitReader(body.Slice(info.DataOffset, info.DataLength));

            // The extra-bits stream is a SECOND reader over a different part of the block, and
            // its first 32 bits are a CRC rather than payload.
            var extra = info.ExtraBitsOffset >= 0 && state.GotExtraBits
                ? new LsbFirstBitReader(
                    body.Slice(info.ExtraBitsOffset + 4, info.ExtraBitsLength - 4))
                : new LsbFirstBitReader([]);

            if (info.StereoIn)
            {
                if (!UnpackStereoInto(ref reader, ref extra, channelOffset))
                {
                    Refusal = $"block {blockNumber}: the decoder refused the block - two sample " +
                              "magnitudes exceeded what 16-bit output allows";
                    return null;
                }
            }
            else
            {
                UnpackMonoInto(ref reader, ref extra, channelOffset);

                // False stereo: one channel coded, both channels output.
                if (info.Stereo)
                    DuplicatePlane(channelOffset);
            }

            channelOffset += channelsThisBlock;
            offset = bodyStart + bodySize;
            blockNumber++;
        }

        if (!haveFormat)
        {
            Refusal = "the packet contained no decodable block";
            return null;
        }

        if (channelOffset != declaredChannels)
        {
            Refusal = $"the packet's blocks supplied {channelOffset} channels, but the stream " +
                      $"declares {declaredChannels}";
            return null;
        }

        frame.Channels = channelOffset;
        return frame;
    }

    private void PrepareFrame(in WavPackBlockInfo info, int samples, int channels)
    {
        frame.Samples = samples;
        frame.SampleRate = info.SampleRate;
        frame.SampleType = info.SampleType;
        frame.OriginalBitsPerSample = info.OriginalBitsPerSample;

        // Reused across frames: a stream's geometry rarely changes, and reallocating per frame
        // would make the decoder allocate per frame, which this project treats as a defect.
        switch (info.SampleType)
        {
            case WavPackSampleType.Int16Planar:
                EnsurePlanes(ref frame.Planes16, channels, samples);
                break;
            case WavPackSampleType.Int32Planar:
                EnsurePlanes(ref frame.Planes32, channels, samples);
                break;
            default:
                EnsurePlanes(ref frame.PlanesFloat, channels, samples);
                break;
        }
    }

    /// <summary>
    /// Unpacks one DSD block and runs the DSD-to-PCM filter over the channels it supplied.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>False stereo copies the DSD BYTES, not the decoded floats.</b> FFmpeg's copy is
    /// <c>memcpy(samples_r, samples_l, bpp * s-&gt;samples)</c> and it runs while the buffer
    /// still holds DSD bytes, because the filter does not run until every block is unpacked.
    /// Copying after the filter instead would be wrong rather than merely different: each
    /// channel's filter carries a FIFO of history across blocks, so the two channels only
    /// produce the same floats from the same bytes when their FIFOs agree, which they do not in
    /// general. One byte copy and two filter runs is what the C does and what this does.
    /// </para>
    /// <para>
    /// <b>Filtering here rather than after the whole packet is deliberate and equivalent.</b>
    /// FFmpeg filters every channel at the end, in parallel, because its filter state is
    /// per-channel and independent. Each channel is supplied by exactly one block, so running
    /// the filter as that block completes visits each channel's state in the same order with
    /// the same input - and it keeps the DSD byte planes from having to stay valid across the
    /// whole packet.
    /// </para>
    /// </remarks>
    private bool DecodeDsdBlock(ReadOnlySpan<byte> body, in WavPackBlockInfo info, int samples,
                                int declaredChannels, int channelOffset, out string? refusal)
    {
        if (info.DsdDataOffset < 0 || info.DsdDataLength <= 0)
        {
            refusal = "the block is flagged DSD and carries no DSD payload";
            return false;
        }

        if (info.SampleType != WavPackSampleType.FloatPlanar)
        {
            refusal = $"a DSD block decodes to {info.SampleType}, and only float output is " +
                      "defined for it";
            return false;
        }

        dsdState ??= new WavPackDsd.State();
        EnsurePlanes(ref dsdPlanes, declaredChannels, samples);

        var payload = body.Slice(info.DsdDataOffset, info.DsdDataLength);
        bool stereoIn = info.StereoIn;

        Span<byte> left = dsdPlanes[channelOffset].AsSpan(0, samples);
        Span<byte> right = stereoIn
            ? dsdPlanes[channelOffset + 1].AsSpan(0, samples)
            : Span<byte>.Empty;

        bool ok = info.DsdMode switch
        {
            3 => WavPackDsd.UnpackHigh(payload, samples, info.Crc, dsdState, left, right,
                                       out refusal),
            1 => WavPackDsd.UnpackFast(payload, samples, info.Crc, dsdState, left, right,
                                       out refusal),
            0 => WavPackDsd.UnpackCopy(payload, samples, info.Crc, left, right, out refusal),

            // The parser already refuses anything but 0, 1 and 3, so reaching this means the
            // parser and this switch disagree - which fails loudly rather than decoding as copy.
            _ => throw new InvalidOperationException(
                     $"WavPack DSD mode {info.DsdMode} passed the parser and has no decoder"),
        };

        if (!ok)
            return false;

        // False stereo: one channel coded, both output, copied as BYTES - see the remarks.
        int channelsOut = info.Stereo ? 2 : 1;

        if (!stereoIn && info.Stereo)
            left.CopyTo(dsdPlanes[channelOffset + 1].AsSpan(0, samples));

        EnsureDsdFilter(declaredChannels);

        for (int i = 0; i < channelsOut; i++)
        {
            int channel = channelOffset + i;
            dsdFilter!.TranslateChannel(channel, samples,
                                        dsdPlanes[channel].AsSpan(0, samples),
                                        frame.PlanesFloat[channel]);
        }

        refusal = null;
        return true;
    }

    /// <summary>
    /// Creates the shared DSD-to-PCM filter, or rebuilds it when the channel count changes.
    /// </summary>
    /// <remarks>
    /// Rebuilding resets every channel's FIFO, which is what a geometry change means and what
    /// FFmpeg does - it reallocates its DSDContext array and calls <c>wv_dsd_reset</c>. Holding
    /// the old state across a change would carry one channel's history into another's.
    /// </remarks>
    private void EnsureDsdFilter(int channels)
    {
        if (dsdFilter is not null && dsdFilterChannels == channels)
            return;

        dsdFilter = new Dsd.DsdDec();

        // MSB first, which is the 0 FFmpeg passes as ff_dsd2pcm_translate's lsbf argument from
        // wavpack.c. Planar is irrelevant here: this path calls TranslateChannel directly with
        // its own stride rather than going through DecodeFrame's packet layout.
        dsdFilter.Initialize(channels, leastSignificantBitFirst: false, isPlanar: true);
        dsdFilterChannels = channels;
    }

    private static void EnsurePlanes<T>(ref T[][] planes, int channels, int samples)
    {
        if (planes.Length < channels)
            Array.Resize(ref planes, channels);

        for (int i = 0; i < channels; i++)
        {
            if (planes[i] is null || planes[i].Length < samples)
                planes[i] = new T[samples];
        }
    }

    private void UnpackMonoInto(ref LsbFirstBitReader reader, ref LsbFirstBitReader extra,
                                int channel)
    {
        switch (frame.SampleType)
        {
            case WavPackSampleType.Int16Planar:
                WavPackUnpack.UnpackMono(ref state, ref reader, ref extra,
                                         frame.Planes16[channel], [], [],
                                         WavPackSampleType.Int16Planar);
                break;
            case WavPackSampleType.Int32Planar:
                WavPackUnpack.UnpackMono(ref state, ref reader, ref extra,
                                         [], frame.Planes32[channel], [],
                                         WavPackSampleType.Int32Planar);
                break;
            default:
                WavPackUnpack.UnpackMono(ref state, ref reader, ref extra,
                                         [], [], frame.PlanesFloat[channel],
                                         WavPackSampleType.FloatPlanar);
                break;
        }
    }

    private bool UnpackStereoInto(ref LsbFirstBitReader reader, ref LsbFirstBitReader extra,
                                  int channel)
    {
        return frame.SampleType switch
        {
            WavPackSampleType.Int16Planar => WavPackUnpack.UnpackStereo(
                ref state, ref reader, ref extra,
                frame.Planes16[channel], frame.Planes16[channel + 1],
                [], [], [], [], WavPackSampleType.Int16Planar),

            WavPackSampleType.Int32Planar => WavPackUnpack.UnpackStereo(
                ref state, ref reader, ref extra,
                [], [], frame.Planes32[channel], frame.Planes32[channel + 1],
                [], [], WavPackSampleType.Int32Planar),

            _ => WavPackUnpack.UnpackStereo(
                ref state, ref reader, ref extra,
                [], [], [], [],
                frame.PlanesFloat[channel], frame.PlanesFloat[channel + 1],
                WavPackSampleType.FloatPlanar)
        };
    }

    private void DuplicatePlane(int channel)
    {
        switch (frame.SampleType)
        {
            case WavPackSampleType.Int16Planar:
                frame.Planes16[channel].AsSpan(0, frame.Samples)
                    .CopyTo(frame.Planes16[channel + 1]);
                break;
            case WavPackSampleType.Int32Planar:
                frame.Planes32[channel].AsSpan(0, frame.Samples)
                    .CopyTo(frame.Planes32[channel + 1]);
                break;
            default:
                frame.PlanesFloat[channel].AsSpan(0, frame.Samples)
                    .CopyTo(frame.PlanesFloat[channel + 1]);
                break;
        }
    }
}

/// <summary>The registry entry for WavPack.</summary>
/// <remarks>
/// <para>
/// This is what makes the codec <b>reachable</b>. Everything above it is verified against FFmpeg's
/// own C and would have been worth nothing to a listener without this class and the
/// <c>DemuxerFactory</c> probe beside it — "correct decoder, reachable by nothing" is a failure
/// this project has hit more than a dozen times, which is why the rule is to wire a codec in when
/// it lands rather than in a later sweep.
/// </para>
/// <para>
/// <b>WavPack needs no extradata.</b> Every block states its own rate, width, channel count and
/// flags, so unlike TTA there is nothing for <see cref="Initialize"/> to parse — which is also why
/// the rate and channel count are not known until the first packet has been decoded.
/// </para>
/// </remarks>
[Codec("wavpack", CodecType.Audio, DisplayName = "WavPack Software Decoder", Priority = 5)]
public sealed class WavPackDecoderAdapter : AudioDecoderAdapterBase
{
    private readonly WavPackDecoder decoder = new();
    private int channels;
    private int sampleRate;

    public override string CodecId => "wavpack";

    public override int SampleRate => sampleRate;

    public override int Channels => channels;

    /// <summary>
    /// The channel count the container declared, when it declared one.
    /// </summary>
    /// <remarks>
    /// A WavPack packet cannot be decoded without knowing how many channels to expect: the frame
    /// is complete only when its blocks have supplied them all, and the check that they did is
    /// what catches a truncated packet. The demuxer reads the count from the stream, so it is set
    /// here rather than guessed.
    /// </remarks>
    public int DeclaredChannels { get; set; }

    /// <summary>
    /// Takes the container's channel count, which is the only thing that sets
    /// <see cref="DeclaredChannels"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This override was missing, and <see cref="DeclaredChannels"/> was therefore set by
    /// nothing anywhere in the tree</b> - not in <c>src/</c>, not in a test. It was read once,
    /// always found zero, and the fallback assumed two channels. So the adapter had never decoded
    /// anything but stereo through the pipeline, while the property's own remarks explained
    /// carefully why the container had to supply it.
    /// </para>
    /// <para>
    /// Nothing caught it because the fallback was <i>right</i> for every WavPack file in
    /// <c>TestMedia</c>: all of them were stereo, and the gate's multichannel rows drive
    /// <see cref="WavPackDecoder"/> directly with an explicit count rather than going through this
    /// adapter. It surfaced the day a real 24-bit 96 kHz 5.1 file arrived, as
    /// "block 1 would write channel 2 of a 2-channel stream" - the decoder refusing correctly on
    /// a channel count it had been handed wrongly.
    /// </para>
    /// </remarks>
    public override void ConfigureAudio(
        int sampleRate, int channels, int blockAlign = 0, int bitsPerCodedSample = 0)
    {
        if (channels > 0)
            DeclaredChannels = channels;
    }

    /// <summary>
    /// Nothing to parse: a WavPack block is self-describing, so there is no extradata.
    /// </summary>
    public override bool Initialize(ReadOnlySpan<byte> codecPrivate) => true;

    /// <summary>
    /// Nothing to flush. Every block carries its own decorrelation weights, sample history and
    /// entropy medians, and the parser clears all three before reading them - so a block decoded
    /// after a seek is as correct as one decoded in sequence.
    /// </summary>
    public override void Flush() { }

    public override DecodedAudioFrame? Decode(ReadOnlySpan<byte> data, long presentationTimeTicks)
    {
        if (data.Length == 0) return null;

        int expected = DeclaredChannels > 0 ? DeclaredChannels : 2;
        var frame = decoder.Decode(data, expected);

        if (frame is null)
        {
            // Loud rather than silent: a refused packet with no explanation is how a decoder gets
            // reported as working while producing nothing.
            throw new InvalidOperationException($"wavpack: {decoder.Refusal}");
        }

        channels = frame.Channels;
        sampleRate = frame.SampleRate;

        int total = frame.Samples * frame.Channels;
        EnsureBuffer(total);

        // The pipeline is float and interleaved; WavPack decodes to planar in one of three
        // formats. The 32-bit scale uses the ORIGINAL bit depth, not the container width: a
        // 24-bit file decodes into 32-bit planes already shifted up, so dividing by 2^31 is
        // right and dividing by 2^23 would be 256x too loud.
        switch (frame.SampleType)
        {
            case WavPackSampleType.Int16Planar:
                for (int c = 0; c < frame.Channels; c++)
                {
                    short[] plane = frame.Planes16[c];
                    for (int i = 0; i < frame.Samples; i++)
                        SampleBuffer[i * frame.Channels + c] = plane[i] * (1f / 32768f);
                }
                break;

            case WavPackSampleType.Int32Planar:
                for (int c = 0; c < frame.Channels; c++)
                {
                    int[] plane = frame.Planes32[c];
                    for (int i = 0; i < frame.Samples; i++)
                        SampleBuffer[i * frame.Channels + c] = plane[i] * (1f / 2147483648f);
                }
                break;

            default:
                // Already float, and already in the -1..1 range the pipeline wants.
                for (int c = 0; c < frame.Channels; c++)
                {
                    float[] plane = frame.PlanesFloat[c];
                    for (int i = 0; i < frame.Samples; i++)
                        SampleBuffer[i * frame.Channels + c] = plane[i];
                }
                break;
        }

        return MakeFrame(frame.Samples, presentationTimeTicks);
    }
}
