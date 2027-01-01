// The registry entry for WMA Lossless.

using System;
using MediaKernel.Core.Codecs;

namespace MediaKernel.Core.Codecs.Audio.Wma;

/// <summary>The registry entry for WMA Lossless.</summary>
/// <remarks>
/// Same shape as the WMA Pro adapter: the whole WAVEFORMATEX comes in, a packet is offered
/// repeatedly until the decoder stops consuming it, and one <see cref="Decode"/> call yields at
/// most one frame.
/// <para>
/// The 24-bit path matters here in a way it does not for most codecs: the decoder's output for a
/// 24-bit stream is <c>int32</c> with the sample in the HIGH bits - FFmpeg's
/// <c>bits_per_raw_sample = 24</c> with <c>AV_SAMPLE_FMT_S32P</c> - so the float conversion
/// divides by 2^31 and not by 2^23.
/// </para>
/// </remarks>
[Codec("wmalossless", CodecType.Audio, DisplayName = "WMA Lossless Software Decoder",
       Priority = 5)]
public sealed class WmaLosslessDecoderAdapter : AudioDecoderAdapterBase
{
    private readonly WmaLosslessDecoder decoder = new();

    private byte[] packet = [];
    private int packetLength;
    private int packetOffset;
    private bool endOfStream;
    private bool drained;
    private int sampleRate;
    private int channels;
    private int blockAlign;

    public override string CodecId => "wmalossless";

    public override int SampleRate => decoder.SampleRate;

    public override int Channels => decoder.Channels;

    public override ulong ChannelMask => decoder.ChannelMask;

    /// <summary>
    /// Bits the frame just returned read past the end of its data. Zero for every frame whose
    /// bitstream is complete; positive only for the final frame of a truncated stream, whose
    /// tail is reconstructed from bits the file does not contain.
    /// </summary>
    public int LastFrameOverrunBits => decoder.LastFrameOverrunBits;

    public override void ConfigureAudio(int sampleRate, int channels, int blockAlign = 0,
                                        int bitsPerCodedSample = 0)
    {
        this.sampleRate = sampleRate;
        this.channels = channels;
        this.blockAlign = blockAlign;
    }

    public override bool Initialize(ReadOnlySpan<byte> codecPrivate)
    {
        if (codecPrivate.Length < 18)
            return false;

        int tag = codecPrivate[0] | (codecPrivate[1] << 8);
        if (tag != 0x0163)
            return false;

        int wfChannels = codecPrivate[2] | (codecPrivate[3] << 8);
        int wfSampleRate = codecPrivate[4] | (codecPrivate[5] << 8)
                         | (codecPrivate[6] << 16) | (codecPrivate[7] << 24);
        int wfBlockAlign = codecPrivate[12] | (codecPrivate[13] << 8);
        int extraSize = codecPrivate[16] | (codecPrivate[17] << 8);

        ReadOnlySpan<byte> extradata = codecPrivate.Length >= 18 + extraSize
            ? codecPrivate.Slice(18, extraSize)
            : codecPrivate[18..];

        if (sampleRate <= 0) sampleRate = wfSampleRate;
        if (channels <= 0) channels = wfChannels;
        if (blockAlign <= 0) blockAlign = wfBlockAlign;

        decoder.Initialize(extradata, sampleRate, channels, blockAlign);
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
            if (packetOffset >= packetLength)
            {
                if (!endOfStream || drained)
                    return null;

                // The reservoir can hold SEVERAL frames the stream never got a packet for, so
                // this drains until the decoder stops producing - which is what FFmpeg's
                // AV_CODEC_CAP_DELAY loop does with a null packet. Draining once left three of
                // the four FATE files a whole number of frames short.
                decoder.DecodePacket(ReadOnlySpan<byte>.Empty, out int tailSamples);

                if (tailSamples > 0)
                    return Emit(tailSamples, presentationTimeTicks);

                drained = true;
                return null;
            }

            int consumed = decoder.DecodePacket(
                packet.AsSpan(packetOffset, packetLength - packetOffset), out int gotSamples);

            if (consumed < 0)
            {
                packetOffset = packetLength;
                return null;
            }

            packetOffset += consumed;

            if (consumed == 0 && gotSamples == 0)
            {
                packetOffset = packetLength;
                return null;
            }

            if (gotSamples > 0)
                return Emit(gotSamples, presentationTimeTicks);
        }
    }

    private DecodedAudioFrame? Emit(int samples, long presentationTimeTicks)
    {
        int ch = decoder.Channels;
        if (ch <= 0 || samples <= 0)
            return null;

        EnsureBuffer(samples * ch);

        if (decoder.BitsPerSample == 16)
        {
            const float Scale = 1f / 32768f;
            for (int c = 0; c < ch; c++)
            {
                ReadOnlySpan<short> plane = decoder.Plane16(c);
                for (int i = 0; i < samples; i++)
                    SampleBuffer[(i * ch) + c] = plane[i] * Scale;
            }
        }
        else
        {
            // 24-bit samples sit in the HIGH bits of an int32, which is what
            // AV_SAMPLE_FMT_S32P with bits_per_raw_sample 24 means - so this divides by 2^31.
            const float Scale = 1f / 2147483648f;
            for (int c = 0; c < ch; c++)
            {
                ReadOnlySpan<int> plane = decoder.Plane32(c);
                for (int i = 0; i < samples; i++)
                    SampleBuffer[(i * ch) + c] = plane[i] * Scale;
            }
        }

        return MakeFrame(samples, presentationTimeTicks);
    }
}
