// The registry entry for Monkey's Audio, over the translation of ffmpeg's apedec.c.
//
// This is what makes the codec reachable: ApeDec is bit-exact against ffmpeg across the whole
// sample corpus, and without these lines nothing in the pipeline could ask it for a sample.

using System;
using MediaKernel.Core.Codecs;

namespace MediaKernel.Core.Codecs.Audio.Ape;

[Codec("ape", CodecType.Audio, DisplayName = "Monkey's Audio Software Decoder", Priority = 5)]
public sealed class ApeDecoderAdapter : AudioDecoderAdapterBase
{
    private readonly ApeDec decoder = new();

    private int containerSampleRate;
    private int containerChannels;
    private int containerBitsPerCodedSample;
    private bool configured;

    public override string CodecId => "ape";

    public override int SampleRate => containerSampleRate;

    public override int Channels => containerChannels;

    /// <summary>
    /// The container's figures, which for APE are the only source of them.
    /// </summary>
    /// <remarks>
    /// Unlike WavPack, an APE frame says nothing about its own rate, width or channel count -
    /// those live in the file header and reach the decoder through here. The bit depth matters
    /// twice over: it selects the output scaling and, for 24-bit, it turns on the predictor's
    /// two-pass interim mode.
    /// </remarks>
    public override void ConfigureAudio(
        int sampleRate, int channels, int blockAlign = 0, int bitsPerCodedSample = 0)
    {
        containerSampleRate = sampleRate;
        containerChannels = channels;
        containerBitsPerCodedSample = bitsPerCodedSample;
    }

    /// <summary>
    /// <c>ape_decode_init</c>. The codec private data is the six-byte version, compression level
    /// and format flags, and APE cannot be decoded without it.
    /// </summary>
    /// <remarks>
    /// There is no in-band configuration to fall back on: the file version alone selects between
    /// five entropy coders and three predictors, so a missing or wrong-length extradata is a
    /// refusal rather than a default.
    /// </remarks>
    public override bool Initialize(ReadOnlySpan<byte> codecPrivate)
    {
        if (codecPrivate.Length != ApeDec.ExtradataSize)
            return false;

        if (!decoder.Initialize(codecPrivate, containerChannels,
                                containerBitsPerCodedSample, containerSampleRate))
        {
            return false;
        }

        configured = true;
        return true;
    }

    /// <summary>
    /// Decodes one packet whole.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>An APE packet holds far more blocks than one call to the decoder returns.</b> ffmpeg's
    /// decoder emits at most <c>max_samples</c> (4,608 by default) per call and is invoked
    /// repeatedly with the <i>same</i> packet until it reports nothing left; a frame at v3.95 or
    /// later is 294,912 blocks, so that is 64 calls. This adapter drains the packet into one
    /// frame, because the pipeline's contract is one frame per packet — a version that returned
    /// after the first call would deliver 4,608 of every 294,912 blocks and sound like a stutter
    /// rather than like a broken decoder.
    /// </para>
    /// <para>
    /// The buffer that implies is large and deliberately reused: 294,912 blocks of stereo float is
    /// 2.4 MB, allocated once and grown never in steady state.
    /// </para>
    /// </remarks>
    public override DecodedAudioFrame? Decode(ReadOnlySpan<byte> data, long presentationTimeTicks)
    {
        if (!configured)
            throw new InvalidOperationException("APE: Decode before Initialize.");

        if (data.Length == 0) return null;

        int channels = decoder.Channels;
        if (channels <= 0) return null;

        // The first call consumes the packet header and sets the block count; the rest are
        // continuations and must be given an empty span, which is ffmpeg's own contract.
        int produced = decoder.DecodeFrame(data);
        if (produced <= 0) return null;

        int written = 0;
        int[] planes;

        // SIZED ONCE, FOR THE WHOLE PACKET, because EnsureBuffer DISCARDS what is already there:
        // it replaces the array rather than copying into a larger one. Every other adapter
        // decodes one chunk per call so that never matters; this one accumulates 64 chunks, and
        // growing part-way through silently threw away everything written before the grow. The
        // symptom was the first 128,503 samples of a 5,334,336-sample file arriving as ZEROS
        // while the total count matched exactly - so a length check passed and the audio began
        // with nearly three seconds of silence.
        //
        // The decoder knows the packet's block count after its first call, so one allocation is
        // enough and no copy is needed.
        EnsureBuffer((produced + decoder.BlocksRemaining) * channels);

        while (true)
        {
            planes = decoder.Decoded;
            int plane0 = decoder.Plane0;
            int plane1 = decoder.Plane1;

            // FFMPEG'S OUTPUT STAGE NARROWS BEFORE IT SCALES, and the narrowing is load-bearing.
            //
            // `ape_decode_frame` writes a 16-bit file as `*sample16++ = s->decoded[ch][i]` - an
            // implicit cast to int16_t, so a decoded value outside 16-bit range WRAPS, and that
            // wrapped value is the sample. Scaling the raw int instead was wrong for 128,503 of
            // 5,334,336 samples on one file: 2.4% of a lossless decode, which is audible and is
            // invisible to any check on the sample count. 8-bit is offset into unsigned, and
            // 24-bit is shifted up into a 32-bit container, so each width has its own stage and
            // its own full scale.
            for (int ch = 0; ch < channels; ch++)
            {
                int plane = ch == 0 ? plane0 : plane1;

                switch (containerBitsPerCodedSample)
                {
                    case 8:
                        for (int i = 0; i < produced; i++)
                        {
                            byte sample = (byte)((planes[plane + i] + 0x80) & 0xFF);
                            SampleBuffer[(written + i) * channels + ch] = (sample - 128) / 128f;
                        }
                        break;

                    case 24:
                        for (int i = 0; i < produced; i++)
                        {
                            int sample = planes[plane + i] * 256;
                            SampleBuffer[(written + i) * channels + ch] = sample / 2147483648f;
                        }
                        break;

                    default:
                        for (int i = 0; i < produced; i++)
                        {
                            short sample = (short)planes[plane + i];
                            SampleBuffer[(written + i) * channels + ch] = sample / 32768f;
                        }
                        break;
                }
            }

            written += produced;

            if (!decoder.HasMoreBlocks)
                break;

            produced = decoder.DecodeFrame(default);
            if (produced <= 0)
                break;
        }

        return MakeFrame(written, presentationTimeTicks);
    }

    /// <summary>
    /// <c>ape_flush</c>: drop the partly decoded frame.
    /// </summary>
    /// <remarks>
    /// Every APE frame restarts the range coder, the predictors and all three filter levels, so
    /// a frame decoded after a seek is as correct as one decoded in sequence and there is no
    /// history to rebuild.
    /// </remarks>
    public override void Flush() => decoder.Flush();
}
