// The registry entry for WMA Pro.

using System;
using MediaKernel.Core.Codecs;

namespace MediaKernel.Core.Codecs.Audio.Wma;

/// <summary>The registry entry for WMA Pro.</summary>
/// <remarks>
/// <para>
/// WMA Pro has a bit reservoir: a frame can span packets, and a packet can hold several frames.
/// So this adapter keeps the current packet and calls the decoder repeatedly, advancing by the
/// byte count it returns, which is exactly how FFmpeg's generic audio decode loop drives a
/// decoder that returns bytes consumed. One <see cref="Decode"/> call yields at most one frame,
/// and the pipeline drains the rest by calling again with an empty span.
/// </para>
/// <para>
/// <c>block_align</c> is required and comes from the container, not the extradata. It is the
/// packet size, and <c>log2_frame_size</c> - the width of the length field every packet header
/// begins with - is derived from it, so a stream without it cannot be parsed at all.
/// </para>
/// </remarks>
[Codec("wmapro", CodecType.Audio, DisplayName = "WMA Pro Software Decoder", Priority = 5)]
public sealed class WmaProDecoderAdapter : AudioDecoderAdapterBase
{
    private readonly WmaProDecoder decoder = new();

    private float[][] planar = [];
    private byte[] packet = [];
    private int packetLength;
    private int packetOffset;
    private bool endOfStream;
    private bool drained;
    private int sampleRate;
    private int channels;
    private int blockAlign;

    public override string CodecId => "wmapro";

    public override int SampleRate => decoder.SampleRate;

    public override int Channels => decoder.Channels;

    public override ulong ChannelMask => decoder.ChannelMask;

    /// <summary>
    /// The container's rate, channel count and block alignment, which the extradata does not
    /// fully carry. <c>block_align</c> is the one that cannot be defaulted.
    /// </summary>
    public override void ConfigureAudio(int sampleRate, int channels, int blockAlign = 0,
                                        int bitsPerCodedSample = 0)
    {
        this.sampleRate = sampleRate;
        this.channels = channels;
        this.blockAlign = blockAlign;
    }

    public override bool Initialize(ReadOnlySpan<byte> codecPrivate)
    {
        // The demuxers hand over the WHOLE WAVEFORMATEX for WMA, not the extradata that follows
        // it, because the WMA family needs the bit rate and block alignment from its fixed part.
        // WmaDecoderAdapterBase does the same for v1 and v2; this follows that convention rather
        // than inventing a second one.
        if (codecPrivate.Length < 18)
            return false;

        int tag = codecPrivate[0] | (codecPrivate[1] << 8);
        if (tag != 0x0162)
            return false;

        int wfChannels = codecPrivate[2] | (codecPrivate[3] << 8);
        int wfSampleRate = codecPrivate[4] | (codecPrivate[5] << 8)
                         | (codecPrivate[6] << 16) | (codecPrivate[7] << 24);
        int wfBlockAlign = codecPrivate[12] | (codecPrivate[13] << 8);
        int extraSize = codecPrivate[16] | (codecPrivate[17] << 8);

        ReadOnlySpan<byte> extradata = codecPrivate.Length >= 18 + extraSize
            ? codecPrivate.Slice(18, extraSize)
            : codecPrivate[18..];

        // The container's own track header wins where it disagrees; where it says nothing, the
        // WAVEFORMATEX stands.
        if (sampleRate <= 0) sampleRate = wfSampleRate;
        if (channels <= 0) channels = wfChannels;
        if (blockAlign <= 0) blockAlign = wfBlockAlign;

        if (sampleRate <= 0 || blockAlign <= 0)
            throw new InvalidOperationException(
                "wmapro: neither the container nor the WAVEFORMATEX gave a sample rate and a "
              + "block_align. block_align is the packet size and sets the width of every packet "
              + "header's length field, so it cannot be defaulted.");

        decoder.Initialize(extradata, sampleRate, channels, blockAlign);

        planar = new float[decoder.Channels][];
        for (int c = 0; c < planar.Length; c++)
            planar[c] = new float[decoder.SamplesPerFrame];

        return true;
    }

    public override void Flush()
    {
        decoder.Flush();
        packetLength = 0;
        packetOffset = 0;
        endOfStream = false;
        drained = false;
    }

    public override void DrainPendingFrames() => endOfStream = true;

    public override DecodedAudioFrame? Decode(ReadOnlySpan<byte> data, long presentationTimeTicks)
    {
        if (!data.IsEmpty)
        {
            if (packet.Length < data.Length)
                packet = new byte[data.Length];
            data.CopyTo(packet);
            packetLength = data.Length;
            packetOffset = 0;
        }

        while (true)
        {
            bool haveInput = packetOffset < packetLength;

            if (!haveInput)
            {
                if (!endOfStream || drained)
                    return null;

                // End of stream: the decoder still holds half a frame of overlap.
                int tailSamples;
                decoder.DecodePacket(ReadOnlySpan<byte>.Empty, planar, out tailSamples);
                drained = true;

                return tailSamples > 0 ? Emit(tailSamples, presentationTimeTicks) : null;
            }

            int consumed = decoder.DecodePacket(
                packet.AsSpan(packetOffset, packetLength - packetOffset), planar,
                out int gotSamples);

            if (consumed < 0)
            {
                // A packet the decoder rejected. FFmpeg returns AVERROR_INVALIDDATA and the
                // caller moves on; dropping it here is the same behaviour.
                packetOffset = packetLength;
                return null;
            }

            packetOffset += consumed;

            // A pass that consumed nothing and produced nothing cannot make progress.
            if (consumed == 0 && gotSamples == 0)
            {
                packetOffset = packetLength;
                return null;
            }

            if (gotSamples > 0)
                return Emit(gotSamples, presentationTimeTicks);
        }
    }

    /// <summary>
    /// Interleave one frame and apply the trims the frame header asked for.
    /// </summary>
    /// <remarks>
    /// <c>trim_start</c> and <c>trim_end</c> are the encoder's padding, and the C applies them by
    /// moving the frame's data pointer and shortening it. A frame trimmed to nothing produces no
    /// output at all rather than a zero-length frame.
    /// </remarks>
    private DecodedAudioFrame? Emit(int samples, long presentationTimeTicks)
    {
        int trimStart = decoder.TakeTrimStart();
        int trimEnd = decoder.TakeTrimEnd();

        if (trimStart >= samples || trimEnd >= samples)
            return null;

        int first = trimStart;
        int count = samples - trimStart - trimEnd;
        if (count <= 0)
            return null;

        int ch = decoder.Channels;
        EnsureBuffer(count * ch);

        for (int c = 0; c < ch; c++)
        {
            float[] source = planar[c];
            for (int i = 0; i < count; i++)
                SampleBuffer[(i * ch) + c] = source[first + i];
        }

        return MakeFrame(count, presentationTimeTicks);
    }
}
