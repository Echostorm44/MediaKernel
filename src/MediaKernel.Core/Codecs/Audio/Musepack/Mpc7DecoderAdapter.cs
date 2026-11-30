// The registry entry for Musepack SV7, over the translation of ffmpeg's mpc7.c.
//
// This is what makes the codec reachable. Mpc7 is bit-exact against ffmpeg across the whole of
// the one available sample - 15,587,712 samples per channel, zero differing - and without these
// lines nothing in the pipeline could ask it for a sample. "Correct decoder, reachable by
// nothing" has happened more than a dozen times in this tree, so the wiring lands with the codec
// rather than in a later sweep.

using System;
using MediaKernel.Core.Codecs;

namespace MediaKernel.Core.Codecs.Audio.Musepack;

[Codec("musepack7", CodecType.Audio, DisplayName = "Musepack SV7 Software Decoder", Priority = 5)]
public sealed class Mpc7DecoderAdapter : AudioDecoderAdapterBase
{
    private readonly Mpc7 decoder = new();

    private int containerSampleRate;
    private bool configured;

    public override string CodecId => "musepack7";

    public override int SampleRate => containerSampleRate;

    /// <summary>Always two. SV7 is stereo whether or not mid-side coding is on.</summary>
    public override int Channels => Mpc7.Channels;

    /// <summary>
    /// The sample rate, which for SV7 comes only from the container.
    /// </summary>
    /// <remarks>
    /// An SV7 packet says nothing about its own rate - the header carries a two-bit index into
    /// {44100, 48000, 37800, 32000}, and the decoder never sees it. The channel count is not taken
    /// from here at all, because the format has exactly one.
    /// </remarks>
    public override void ConfigureAudio(
        int sampleRate, int channels, int blockAlign = 0, int bitsPerCodedSample = 0) =>
        containerSampleRate = sampleRate;

    /// <summary>
    /// <c>mpc7_decode_init</c>. The sixteen bytes of extradata, which SV7 cannot decode without.
    /// </summary>
    /// <remarks>
    /// They carry the band count and the mid-side flag, so there is nothing to fall back on: a
    /// missing or short extradata is a refusal rather than a default. Guessing <c>maxbands</c>
    /// would decode the file as near-silence, which is how that field's one real bug presented.
    /// </remarks>
    public override bool Initialize(ReadOnlySpan<byte> codecPrivate)
    {
        if (!decoder.Initialize(codecPrivate))
            return false;

        configured = true;
        return true;
    }

    /// <summary>
    /// Decodes one packet to one frame.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One packet is one frame here, unlike Monkey's Audio - an SV7 frame is 1,152 samples per
    /// channel and the decoder produces all of them in a single call, so the buffer is sized once
    /// and there is no accumulation for a grow to discard.
    /// </para>
    /// <para>
    /// A packet the decoder declines to emit returns null rather than a silent frame. That
    /// happens only after a flush, while the thirty-two frames of filterbank and scale-factor
    /// history are being rebuilt; emitting those would put audibly wrong audio at the start of
    /// every seek.
    /// </para>
    /// </remarks>
    public override DecodedAudioFrame? Decode(ReadOnlySpan<byte> data, long presentationTimeTicks)
    {
        if (!configured)
            throw new InvalidOperationException("Musepack SV7: Decode before Initialize.");

        if (data.Length == 0)
            return null;

        int produced = decoder.DecodeFrame(data, out bool emit);

        if (!emit || produced <= 0)
            return null;

        EnsureBuffer(produced * Mpc7.Channels);

        short[] left = decoder.Output[0];
        short[] right = decoder.Output[1];

        for (int i = 0; i < produced; i++)
        {
            SampleBuffer[i * 2] = left[i] / 32768f;
            SampleBuffer[i * 2 + 1] = right[i] / 32768f;
        }

        return MakeFrame(produced, presentationTimeTicks);
    }

    /// <summary>
    /// <c>mpc7_decode_flush</c>: drop the delta-coded scale factors and the filter history.
    /// </summary>
    /// <remarks>
    /// Unlike Monkey's Audio, an SV7 frame is <b>not</b> independently decodable: its scale
    /// factors are coded as deltas against the previous frame and the filterbank carries sixteen
    /// blocks of history. ffmpeg therefore decodes and discards thirty-two frames after a flush,
    /// and so does this - which is why <see cref="Decode"/> can legitimately return null.
    /// </remarks>
    public override void Flush() => decoder.Flush();
}
