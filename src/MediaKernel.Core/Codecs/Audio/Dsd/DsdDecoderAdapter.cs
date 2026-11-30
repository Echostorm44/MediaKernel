// Registry entries for DSD, over the translation of ffmpeg's dsd.c and dsddec.c.
//
// ffmpeg has four DSD decoders - least/most significant bit first, each interleaved or planar -
// and only the two PLANAR ones are registered here, because a DSF is always planar and DSF is the
// only DSD container this tree reads. The interleaved pair reaches ffmpeg through DSDIFF (.dff)
// and Matroska; registering them would put two ids in the registry that nothing could ever ask
// for, which is the "mapper nothing calls" trap. DsdDec itself handles all four, so adding a
// .dff demuxer later is two more attributes and no new decoding.

using System;
using MediaKernel.Core.Codecs;

namespace MediaKernel.Core.Codecs.Audio.Dsd;

/// <summary>
/// Shared body for the DSD adapters; the bit order and layout come from the subclass.
/// </summary>
public abstract class DsdDecoderAdapterBase : AudioDecoderAdapterBase
{
    private readonly DsdDec decoder = new();

    private int containerSampleRate;
    private int containerChannels;
    private bool configured;

    /// <summary>Whether this variant reads the least significant bit of each byte first.</summary>
    protected abstract bool LeastSignificantBitFirst { get; }

    /// <summary>Whether each channel's bytes form a contiguous run within the packet.</summary>
    protected abstract bool Planar { get; }

    public override int SampleRate => containerSampleRate;

    public override int Channels => containerChannels;

    /// <summary>
    /// The container's rate and channel count, which for DSD are the only source of them.
    /// </summary>
    /// <remarks>
    /// A DSD packet is undifferentiated bits: nothing in it states a rate, a channel count or a
    /// bit order, so all three come from the container. This override is not optional - without
    /// it the channel count is zero and the decoder refuses, which is how the WavPack adapter
    /// silently assumed stereo for months.
    /// </remarks>
    public override void ConfigureAudio(
        int sampleRate, int channels, int blockAlign = 0, int bitsPerCodedSample = 0)
    {
        containerSampleRate = sampleRate;
        containerChannels = channels;
    }

    /// <summary>
    /// <c>decode_init</c>. DSD has no codec private data at all.
    /// </summary>
    public override bool Initialize(ReadOnlySpan<byte> codecPrivate)
    {
        if (containerChannels <= 0)
            return false;

        if (!decoder.Initialize(containerChannels, LeastSignificantBitFirst, Planar))
            return false;

        configured = true;
        return true;
    }

    public override DecodedAudioFrame? Decode(ReadOnlySpan<byte> data, long presentationTimeTicks)
    {
        if (!configured)
            throw new InvalidOperationException("DSD: Decode before Initialize.");

        if (data.Length == 0) return null;

        int samples = decoder.DecodeFrame(data);
        if (samples <= 0) return null;

        int channels = containerChannels;
        EnsureBuffer(samples * channels);

        // The decoder's output is already float and already at the output rate - the filter
        // downsamples by eight as it goes - so this only interleaves. No scaling: these are
        // nominal -1..1 floats, and the filter's gain is part of the format.
        for (int ch = 0; ch < channels; ch++)
        {
            float[] plane = decoder.Output[ch];

            for (int i = 0; i < samples; i++)
                SampleBuffer[i * channels + ch] = plane[i];
        }

        return MakeFrame(samples, presentationTimeTicks);
    }

    /// <summary>
    /// Re-primes the filter, which a seek needs.
    /// </summary>
    /// <remarks>
    /// The filter carries 96 taps of history, so without this a seek bleeds up to twelve bytes of
    /// the old position into the new one. It is re-primed with the silence pattern rather than
    /// zeroed, for the reason <see cref="DsdDec"/> explains.
    /// </remarks>
    public override void Flush() => decoder.Flush();
}

/// <summary>DSD, least significant bit first, planar — what a DSF normally carries.</summary>
[Codec("dsd_lsbf_planar", CodecType.Audio,
       DisplayName = "DSD (LSB first, planar) Software Decoder", Priority = 5)]
public sealed class DsdLsbfPlanarDecoderAdapter : DsdDecoderAdapterBase
{
    public override string CodecId => "dsd_lsbf_planar";

    protected override bool LeastSignificantBitFirst => true;

    protected override bool Planar => true;
}

/// <summary>DSD, most significant bit first, planar.</summary>
[Codec("dsd_msbf_planar", CodecType.Audio,
       DisplayName = "DSD (MSB first, planar) Software Decoder", Priority = 5)]
public sealed class DsdMsbfPlanarDecoderAdapter : DsdDecoderAdapterBase
{
    public override string CodecId => "dsd_msbf_planar";

    protected override bool LeastSignificantBitFirst => false;

    protected override bool Planar => true;
}
