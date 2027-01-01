// Port of the multistream half of libavcodec/opus/dec.c: opus_decode_packet and the channel map
// of ff_opus_parse_extradata.

namespace MediaKernel.Core.Codecs.Opus;

/// <summary>
/// Opus with more than two channels: several one- and two-channel streams in every packet, and a
/// table in the header that says which of their channels goes where.
/// </summary>
internal sealed class OpusMultistreamDecoder
{
    /// <summary>A packet is 120 ms at most, and a stream that changes its mode adds a little.</summary>
    public const int MaxPacketSamples = 5760 + OpusDecoder.MaxFlushSamples;

    private readonly OpusHeader header;
    private readonly Substream[] streams;

    /// <summary>For each output channel its stream and channel in there, or a stream of -1 for silence.</summary>
    private readonly (int Stream, int Channel)[] map;
    private OpusOutputStage stage;

    private sealed class Substream(int channels)
    {
        public readonly OpusDecoder Decoder = new(channels);
        public readonly int Channels = channels;

        /// <summary>Interleaved. The first <see cref="Waiting"/> samples are left from the last packet.</summary>
        public readonly float[] Samples = new float[2 * MaxPacketSamples * channels];
        public int Waiting;
    }

    private OpusMultistreamDecoder(in OpusHeader header, (int, int)[] map)
    {
        this.header = header;
        this.map = map;
        stage = new OpusOutputStage(header);
        streams = new Substream[header.StreamCount];
        for (int i = 0; i < streams.Length; i++)
            streams[i] = new Substream(i < header.CoupledStreamCount ? 2 : 1);
    }

    public int Channels => header.ChannelCount;

    /// <summary>A decoder for this OpusHead, or null where the header makes no sense.</summary>
    public static OpusMultistreamDecoder? Create(ReadOnlySpan<byte> opusHead)
    {
        if (!OpusPacketParser.TryParseHeader(opusHead, out OpusHeader header)
            || header.ChannelMappingFamily is not (0 or 1 or 2 or 255)
            || (header.ChannelMappingFamily == 1 && header.ChannelCount > 8))
            return null;

        // Mapping 1 has the channels in Vorbis's order, and everything after a decoder expects
        // them in WAV's.
        ReadOnlySpan<byte> order = header.ChannelMappingFamily == 1
            ? Vorbis.VorbisDecoder.OutputOrder(header.ChannelCount) : [];

        var map = new (int, int)[header.ChannelCount];
        for (int ch = 0; ch < map.Length; ch++)
        {
            int index = header.ChannelMapping[order.IsEmpty ? ch : order[ch]];
            if (index == 255)
                map[ch] = (-1, 0);
            else if (index >= header.StreamCount + header.CoupledStreamCount)
                return null;
            else if (index < 2 * header.CoupledStreamCount)
                map[ch] = (index / 2, index & 1);
            else
                map[ch] = (index - header.CoupledStreamCount, 0);
        }

        return new OpusMultistreamDecoder(header, map);
    }

    /// <summary><c>opus_decode_packet</c>. Interleaved samples; false for a packet that makes no sense.</summary>
    public bool DecodePacket(ReadOnlySpan<byte> packet, Span<float> output, out int samplesPerChannel)
    {
        samplesPerChannel = 0;
        int duration = 0, ready = int.MaxValue;

        for (int i = 0; i < streams.Length; i++)
        {
            Substream stream = streams[i];

            // All but the last state their own length.
            if (!OpusPacketParser.TryParsePacket(packet, i != streams.Length - 1, out OpusPacketInfo info)
                || (i > 0 && OpusPacketParser.GetPacketDuration(info) != duration))
            {
                foreach (Substream each in streams)
                    each.Waiting = 0;
                return false;
            }

            duration = OpusPacketParser.GetPacketDuration(info);
            stream.Waiting += stream.Decoder.DecodeFrames(
                packet, info, stream.Samples.AsSpan(stream.Waiting * stream.Channels));
            ready = Math.Min(ready, stream.Waiting);
            packet = packet[info.PacketSize..];
        }

        int channels = Channels;
        for (int ch = 0; ch < channels; ch++)
        {
            (int index, int channel) = map[ch];
            if (index < 0)
            {
                for (int i = 0; i < ready; i++)
                    output[(i * channels) + ch] = 0;
                continue;
            }

            Substream stream = streams[index];
            for (int i = 0; i < ready; i++)
                output[(i * channels) + ch] = stream.Samples[(i * stream.Channels) + channel];
        }

        // A stream of speech can be some samples behind one of music. Those ahead wait.
        foreach (Substream stream in streams)
        {
            stream.Waiting -= ready;
            stream.Samples.AsSpan(ready * stream.Channels, stream.Waiting * stream.Channels).CopyTo(stream.Samples);
        }

        samplesPerChannel = stage.Finish(output, ready, channels);
        return true;
    }
}

/// <summary>What the header asks to be done to the sound: a beginning to leave out and a gain.</summary>
internal struct OpusOutputStage(OpusHeader header)
{
    private int toSkip = header.PreSkip;

    public int Finish(Span<float> output, int samples, int channels)
    {
        if (toSkip > 0)
        {
            int skip = Math.Min(toSkip, samples);
            output[(skip * channels)..(samples * channels)].CopyTo(output);
            samples -= skip;
            toSkip -= skip;
        }

        if (header.OutputGain != 0)
        {
            float gain = header.OutputGainLinear;
            foreach (ref float sample in output[..(samples * channels)])
                sample *= gain;
        }

        return samples;
    }
}
