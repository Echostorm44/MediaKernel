// The registry entry for Musepack SV8, over the translation of ffmpeg's mpc8.c.
//
// This is what makes the codec reachable, and it carries the one piece of plumbing SV8 needs that
// no other audio codec here does: ONE PACKET HOLDS UP TO SIXTY-FOUR FRAMES, decoded by calling the
// frame decoder repeatedly over the same buffer while it reports how many bytes it consumed. A
// version that returned after the first frame would deliver a sixty-fourth of the audio with a
// sample count that merely looks like a short file.

using System;
using MediaKernel.Core.Codecs;

namespace MediaKernel.Core.Codecs.Audio.Musepack;

[Codec("musepack8", CodecType.Audio, DisplayName = "Musepack SV8 Software Decoder", Priority = 5)]
public sealed class Mpc8DecoderAdapter : AudioDecoderAdapterBase
{
    private readonly Mpc8 decoder = new();

    private int containerSampleRate;
    private bool configured;

    public override string CodecId => "musepack8";

    /// <summary>
    /// The rate, which the decoder reads from the extradata itself.
    /// </summary>
    /// <remarks>
    /// Unlike SV7 this does not have to come from the container: SV8's extradata carries a
    /// three-bit rate index, so the decoder's own figure is preferred and the container's is a
    /// fallback for the window before <c>Initialize</c>.
    /// </remarks>
    public override int SampleRate =>
        decoder.SampleRate > 0 ? decoder.SampleRate : containerSampleRate;

    public override int Channels => decoder.Channels > 0 ? decoder.Channels : 2;

    public override void ConfigureAudio(
        int sampleRate, int channels, int blockAlign = 0, int bitsPerCodedSample = 0) =>
        containerSampleRate = sampleRate;

    /// <summary>
    /// <c>mpc8_decode_init</c>: two bytes of extradata, read MSB-first and not byte-swapped.
    /// </summary>
    /// <remarks>
    /// A reserved rate index, a band count at or above 32, or more than two channels are all
    /// refusals rather than defaults - ffmpeg refuses multichannel SV8 as an unimplemented
    /// feature too, and guessing a layout would produce plausible noise.
    /// </remarks>
    public override bool Initialize(ReadOnlySpan<byte> codecPrivate)
    {
        if (!decoder.Initialize(codecPrivate))
            return false;

        configured = true;
        return true;
    }

    /// <summary>
    /// Decodes one packet whole, which is up to sixty-four frames.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The buffer is <b>sized once, for the whole packet</b>, because <c>EnsureBuffer</c> replaces
    /// the array rather than growing it: a grow part way through the loop would discard every
    /// frame already written, leaving leading silence with a correct total sample count. That
    /// exact failure cost this project a debugging session on Monkey's Audio, which accumulates
    /// across calls the same way.
    /// </para>
    /// <para>
    /// The decoder reports bytes consumed; a frame it declines to emit ends the packet rather than
    /// being skipped, because the bit position it would have advanced is no longer known.
    /// </para>
    /// </remarks>
    public override DecodedAudioFrame? Decode(ReadOnlySpan<byte> data, long presentationTimeTicks)
    {
        if (!configured)
            throw new InvalidOperationException("Musepack SV8: Decode before Initialize.");

        if (data.Length == 0)
            return null;

        int channels = decoder.Channels;
        int perPacket = decoder.FramesPerPacket;

        EnsureBuffer(perPacket * Mpc8.FrameSize * channels);

        int written = 0;
        int at = 0;
        bool first = true;

        for (int f = 0; f < perPacket && at < data.Length; f++)
        {
            int consumed = decoder.DecodeFrame(data, at, first, out int produced);

            if (consumed <= 0)
                break;

            first = false;
            at += consumed;

            if (produced <= 0)
                break;

            for (int i = 0; i < produced; i++)
            {
                for (int ch = 0; ch < channels; ch++)
                    SampleBuffer[(written + i) * channels + ch] = decoder.Output[ch][i] / 32768f;
            }

            written += produced;
        }

        return written > 0 ? MakeFrame(written, presentationTimeTicks) : null;
    }

    /// <summary>
    /// <c>mpc8_decode_flush</c>: restart at a keyframe.
    /// </summary>
    /// <remarks>
    /// SV8 frames are not independently decodable - the scale factors are coded as deltas against
    /// the previous frame's third index and the filterbank carries sixteen blocks of history - but
    /// the <i>first frame of every packet</i> is a keyframe, which is what makes a packet a valid
    /// seek point. So unlike SV7 there is no run of frames to discard: resetting to the packet
    /// boundary is enough.
    /// </remarks>
    public override void Flush() => decoder.Flush();
}
