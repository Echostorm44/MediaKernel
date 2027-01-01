// Adapters that expose the audio decoders through IAudioDecoder so DecodePipeline can use them.
//
// The decoders themselves are standalone classes with bespoke APIs (DecodeFrame, DecodePacket,
// DecodeFrameMultiChannel) and were only ever driven directly by their FATE tests. Nothing
// implemented IAudioDecoder, so the generated CodecRegistry held only the four video decoders and
// DecodePipeline.CreateAudioDecoder returned null for every audio track ever opened — every file
// played silently. These adapters are the missing wiring.
//
// Contract note: DecodedAudioFrame carries INTERLEAVED float samples and SampleCount is
// per-channel (MkPlay indexes as sampleIndex * Channels). All the decoders below already emit
// interleaved floats except FLAC, which emits interleaved ints that we scale.

using System;
using MediaKernel.Core.Codecs.AAC;
using MediaKernel.Core.Codecs.AC3;
using MediaKernel.Core.Codecs.Audio.Flac;
using MediaKernel.Core.Codecs.MP3;
using MediaKernel.Core.Codecs.Opus;
using MediaKernel.Core.Codecs.Vorbis;

namespace MediaKernel.Core.Codecs.Audio;

/// <summary>Shared plumbing for the audio decoder adapters.</summary>
public abstract class AudioDecoderAdapterBase : IAudioDecoder
{
    protected float[] SampleBuffer = new float[8192];
    private bool isDisposed;

    // One frame object per adapter, pointed at a window of SampleBuffer by MakeFrame. See the
    // lifetime note on DecodedAudioFrame: the samples are the decoder's own buffer and are valid
    // until the next Decode call, which is the contract AudioFrame.TakeOwnership honours by
    // copying into a pooled buffer.
    private readonly DecodedAudioFrame reusedFrame =
        new(0, 0, 0, 0, ReadOnlyMemory<float>.Empty);

    public abstract string CodecId { get; }
    public bool IsHardwareAccelerated => false;
    public abstract int SampleRate { get; }
    public abstract int Channels { get; }

    /// <summary>Unknown by default. See IAudioDecoder.ChannelMask.</summary>
    public virtual ulong ChannelMask => 0;

    /// <summary>Decoded samples are always 32-bit float.</summary>
    public int BitsPerSample => 32;

    public abstract bool Initialize(ReadOnlySpan<byte> codecPrivate);
    public abstract DecodedAudioFrame? Decode(ReadOnlySpan<byte> data, long presentationTimeTicks);
    public abstract void Flush();

    /// <summary>
    /// Nothing to drain by default: these decoders are handed whole frames by their container.
    /// The MPEG audio adapter, which frames its own input, overrides it.
    /// </summary>
    public virtual void DrainPendingFrames() { }

    /// <summary>
    /// Nothing to configure by default: these codecs describe themselves. The PCM adapters,
    /// whose bytes are the samples, override it. See IAudioDecoder.ConfigureAudio.
    /// </summary>
    public virtual void ConfigureAudio(
        int sampleRate, int channels, int blockAlign = 0, int bitsPerCodedSample = 0) { }

    /// <summary>Grows the scratch buffer to hold <paramref name="floatCount"/> interleaved samples.</summary>
    protected void EnsureBuffer(int floatCount)
    {
        if (SampleBuffer.Length < floatCount)
            SampleBuffer = new float[Math.Max(floatCount, SampleBuffer.Length * 2)];
    }

    /// <summary>
    /// Presents the first <paramref name="samplesPerChannel"/> interleaved frames of the scratch
    /// buffer as a decoded frame. Returns null for an empty result so callers never emit a
    /// zero-length frame.
    /// </summary>
    /// <remarks>
    /// Nothing is copied and nothing is allocated: the frame is a window onto
    /// <see cref="SampleBuffer"/> and the frame object itself is reused. That is the contract
    /// <see cref="DecodedAudioFrame"/> documents, and it is why
    /// <see cref="MediaKernel.Core.AudioFrame.TakeOwnership"/> copies rather than aliases - the
    /// pipeline pumps the decoder again immediately after handing a frame to its channel, so a
    /// frame that aliased this buffer would be overwritten before its reader saw it.
    /// </remarks>
    protected DecodedAudioFrame? MakeFrame(int samplesPerChannel, long pts)
    {
        int channels = Channels;
        if (samplesPerChannel <= 0 || channels <= 0)
            return null;

        int total = samplesPerChannel * channels;
        if (SampleBuffer.Length < total)
            throw new InvalidOperationException(
                $"{CodecId}: decoded {total} interleaved samples into a buffer of "
              + $"{SampleBuffer.Length}; EnsureBuffer was not called for this frame.");

        reusedFrame.Set(samplesPerChannel, channels, SampleRate, pts,
                        new ReadOnlyMemory<float>(SampleBuffer, 0, total));
        return reusedFrame;
    }

    protected virtual void DisposeCore() { }

    public void Dispose()
    {
        if (isDisposed) return;
        isDisposed = true;
        DisposeCore();
        GC.SuppressFinalize(this);
    }
}

// ── MP3 ──────────────────────────────────────────────────────────────────

[Codec("mp3", CodecType.Audio, DisplayName = "MP3 (MPEG-1/2 Layer III) Software Decoder", Priority = 5)]
public sealed class Mp3DecoderAdapter : AudioDecoderAdapterBase
{
    private readonly Mp3Decoder decoder = new();

    public override string CodecId => "mp3";
    public override int SampleRate => decoder.SampleRate;
    public override int Channels => decoder.ChannelCount;

    /// <summary>MP3 is self-describing; every frame header carries rate and channel mode.</summary>
    public override bool Initialize(ReadOnlySpan<byte> codecPrivate) => true;

    public override DecodedAudioFrame? Decode(ReadOnlySpan<byte> data, long presentationTimeTicks)
    {
        // 1152 samples x 2 channels is the largest MP3 frame.
        EnsureBuffer(1152 * 2);
        if (!decoder.DecodeFrame(data, SampleBuffer, out int samplesPerChannel))
            return null;
        return MakeFrame(samplesPerChannel, presentationTimeTicks);
    }

    public override void Flush() => decoder.Reset();
}

// ── AAC ──────────────────────────────────────────────────────────────────

[Codec("aac", CodecType.Audio, DisplayName = "AAC (LC/Main) Software Decoder", Priority = 5)]
public sealed class AacDecoderAdapter : AudioDecoderAdapterBase
{
    private readonly AacDecoder decoder = new();
    private float[][] channelBuffers = [];
    private int channels;
    private bool configured;

    public override string CodecId => "aac";
    public override int SampleRate => decoder.SampleRate;
    public override int Channels => channels;
    public override ulong ChannelMask => decoder.ChannelMask;

    /// <inheritdoc cref="AacDecoder.StatesFaacDelay"/>
    internal bool StatesFaacDelay => decoder.StatesFaacDelay;

    public override bool Initialize(ReadOnlySpan<byte> codecPrivate)
    {
        // Matroska stores a bare AudioSpecificConfig. MP4 stores the whole esds box, with the
        // config buried in a DecoderSpecificInfo descriptor — feeding that to the config parser
        // yields nonsense (a 48 kHz stereo file was read as 96 kHz, and the wrong sample-rate
        // index then drove the scale-factor band tables out of bounds). Raw ADTS streams carry
        // no config at all and configure themselves from the first frame header.
        if (codecPrivate.Length == 0)
            return true;

        ReadOnlySpan<byte> asc = AdtsParser.TryExtractAudioSpecificConfig(codecPrivate, out var extracted)
            ? extracted
            : codecPrivate;

        var config = AdtsParser.ParseAudioSpecificConfig(asc);
        if (config is null)
            return false;

        try
        {
            decoder.Initialize(config);
        }
        catch (NotSupportedException)
        {
            // AN UNIMPLEMENTED AAC OBJECT TYPE IS A REFUSAL, NOT AN EXCEPTION OUT OF HERE.
            //
            // The decoder is right to throw - unknown input fails loudly - but this method's
            // contract is to return false, and the pipeline's CreateAudioDecoder reads that as
            // "no decoder for this track". Letting the throw escape breaks the CONTAINER rather
            // than the track: an MPEG-4 ALS file (object type 36) in an MP4 made both the
            // container-naming sweep and the playability sweep fail while merely opening it,
            // because the esds is parsed during stream enumeration.
            //
            // An unimplemented codec is meant to behave the way adpcm_thp already does: the
            // container opens, the stream is listed with its real codec name, and nothing
            // decodes it. Only NotSupportedException is caught, so a genuinely malformed config
            // still propagates.
            return false;
        }

        configured = true;
        return true;
    }

    public override DecodedAudioFrame? Decode(ReadOnlySpan<byte> data, long presentationTimeTicks)
    {
        // An ADTS frame carries a header the decoder must not see: DecodeFrameMultiChannel reads
        // raw AAC payload, so leaving the header on made it misparse the first element and return
        // nothing. Containers (MP4, MKV) hand over bare payload and are passed through untouched.
        var payload = data;
        if (AdtsParser.TryParseHeader(data, out var header) && header.IsValid &&
            header.FrameLength <= data.Length)
        {
            if (!configured)
            {
                // Raw ADTS: take the configuration from the first frame we see.
                decoder.InitializeFromAdts(in header);
                configured = true;
            }
            payload = data[header.HeaderSize..header.FrameLength];
        }
        else if (!configured)
        {
            return null;
        }

        EnsureChannelBuffers();
        int decodedChannels = decoder.DecodeFrameMultiChannel(payload, channelBuffers, out int channelCount);
        if (decodedChannels <= 0 || channelCount <= 0)
            return null;

        // DO NOT TRUST THE COUNTS FROM A FRAME THAT MAY BE DAMAGED. The decoder's own concealment
        // path once reported 15 channels after writing 8, and this loop indexed channelBuffers[8]
        // - an IndexOutOfRangeException out of the pipeline on a corrupt stream that ffmpeg
        // decodes without complaint. That is fixed at the source too; this check stays because
        // the decoder is the thing being tested, and a decoder under test is exactly what should
        // not be taken at its word about the size of a buffer this method owns.
        if (channelCount > channelBuffers.Length
            || decodedChannels > channelBuffers[0].Length)
        {
            return null;
        }

        channels = channelCount;

        // AAC decodes into planar per-channel buffers; interleave for DecodedAudioFrame.
        int samplesPerChannel = decodedChannels;
        EnsureBuffer(samplesPerChannel * channelCount);
        for (int ch = 0; ch < channelCount; ch++)
        {
            var source = channelBuffers[ch];
            for (int i = 0; i < samplesPerChannel; i++)
                SampleBuffer[i * channelCount + ch] = source[i];
        }

        return MakeFrame(samplesPerChannel, presentationTimeTicks);
    }

    private void EnsureChannelBuffers()
    {
        const int MaxChannels = 8;
        const int MaxSamplesPerFrame = 2048; // 1024 long block, doubled for SBR headroom
        if (channelBuffers.Length >= MaxChannels) return;

        channelBuffers = new float[MaxChannels][];
        for (int i = 0; i < MaxChannels; i++)
            channelBuffers[i] = new float[MaxSamplesPerFrame];
    }

    public override void Flush() { /* AacDecoder keeps no cross-frame state we can reset */ }
}

// ── FLAC ─────────────────────────────────────────────────────────────────

[Codec("flac", CodecType.Audio, DisplayName = "FLAC Software Decoder", Priority = 5)]
public sealed class FlacDecoderAdapter : AudioDecoderAdapterBase
{
    private readonly FlacDecoder decoder = new();
    private int[] intBuffer = new int[8192];

    public override string CodecId => "flac";
    public override int SampleRate => (int)(decoder.StreamInfo?.SampleRate ?? 0);
    public override int Channels => decoder.StreamInfo?.ChannelCount ?? 0;

    public override bool Initialize(ReadOnlySpan<byte> codecPrivate)
    {
        // Matroska stores the whole "fLaC" header block chain as codec private data.
        if (codecPrivate.Length == 0)
            return true;
        return decoder.ParseStreamHeader(codecPrivate, out _);
    }

    public override DecodedAudioFrame? Decode(ReadOnlySpan<byte> data, long presentationTimeTicks)
    {
        int channels = Channels;
        if (channels <= 0)
            return null;

        int capacity = 65535 * channels;
        if (intBuffer.Length < capacity)
            intBuffer = new int[capacity];

        if (!decoder.DecodeFrame(data, intBuffer, out int samplesPerChannel, out _))
            return null;
        if (samplesPerChannel <= 0)
            return null;

        // FLAC yields integer samples at the stream's bit depth; scale to normalised float.
        int bitsPerSample = decoder.StreamInfo?.BitsPerSample ?? 16;
        float scale = 1f / (1 << (bitsPerSample - 1));

        int total = samplesPerChannel * channels;
        EnsureBuffer(total);
        for (int i = 0; i < total; i++)
            SampleBuffer[i] = intBuffer[i] * scale;

        return MakeFrame(samplesPerChannel, presentationTimeTicks);
    }

    public override void Flush() { }
}

// ── Vorbis ───────────────────────────────────────────────────────────────

[Codec("vorbis", CodecType.Audio, DisplayName = "Vorbis Software Decoder", Priority = 5)]
public sealed class VorbisDecoderAdapter : AudioDecoderAdapterBase
{
    private readonly VorbisDecoder decoder = new();
    private bool initialized;

    public override string CodecId => "vorbis";
    public override int SampleRate => initialized ? decoder.SampleRate : 0;
    public override int Channels => initialized ? decoder.ChannelCount : 0;

    public override bool Initialize(ReadOnlySpan<byte> codecPrivate)
    {
        // Vorbis needs all three header packets. Matroska packs them with Xiph lacing:
        // [count-1][len0 as 255,255,...,rem][len1 ...][ident][comment][setup].
        if (codecPrivate.Length == 0)
            return false;

        if (!TrySplitXiphHeaders(codecPrivate, out var ident, out var comment, out var setup))
            return false;

        decoder.Initialize(ident, comment, setup);
        initialized = true;
        return true;
    }

    public override DecodedAudioFrame? Decode(ReadOnlySpan<byte> data, long presentationTimeTicks)
    {
        if (!initialized)
            return null;

        var pcm = decoder.DecodePacket(data);
        int channels = Channels;
        if (pcm.Length == 0 || channels <= 0)
            return null;

        int samplesPerChannel = pcm.Length / channels;
        EnsureBuffer(pcm.Length);
        pcm.CopyTo(SampleBuffer);
        return MakeFrame(samplesPerChannel, presentationTimeTicks);
    }

    /// <summary>Splits Xiph-laced codec private data into the three Vorbis header packets.</summary>
    private static bool TrySplitXiphHeaders(
        ReadOnlySpan<byte> data,
        out ReadOnlySpan<byte> ident, out ReadOnlySpan<byte> comment, out ReadOnlySpan<byte> setup)
    {
        ident = comment = setup = default;
        if (data.Length < 3 || data[0] != 2)
            return false;

        int pos = 1;
        int len0 = 0, len1 = 0;
        while (pos < data.Length && data[pos] == 255) { len0 += 255; pos++; }
        if (pos >= data.Length) return false;
        len0 += data[pos++];
        while (pos < data.Length && data[pos] == 255) { len1 += 255; pos++; }
        if (pos >= data.Length) return false;
        len1 += data[pos++];

        if (pos + len0 + len1 > data.Length)
            return false;

        ident = data.Slice(pos, len0);
        comment = data.Slice(pos + len0, len1);
        setup = data.Slice(pos + len0 + len1);
        return true;
    }

    public override void Flush() { }
}

// ── Opus ─────────────────────────────────────────────────────────────────

[Codec("opus", CodecType.Audio, DisplayName = "Opus Software Decoder", Priority = 5)]
public sealed class OpusDecoderAdapter : AudioDecoderAdapterBase
{
    private OpusDecoder? decoder;
    private OpusMultistreamDecoder? surround;
    private int channels = 2;

    public override string CodecId => "opus";
    public override int SampleRate => OpusDecoder.OutputSampleRate;
    public override int Channels => channels;

    public override bool Initialize(ReadOnlySpan<byte> codecPrivate)
    {
        // The OpusHead identification header carries the channel count at byte 9.
        if (codecPrivate.Length >= 10 && codecPrivate[..8].SequenceEqual("OpusHead"u8))
            channels = codecPrivate[9];

        // Any mapping but the plain one is several streams in one packet.
        if (channels > OpusDecoder.MaxChannels || (codecPrivate.Length > 18 && codecPrivate[18] != 0))
        {
            surround = OpusMultistreamDecoder.Create(codecPrivate);
            return surround is not null;
        }

        if (channels < 1)
            return false;

        decoder = new OpusDecoder(channels);
        return codecPrivate.Length == 0 || decoder.Initialize(codecPrivate);
    }

    public override DecodedAudioFrame? Decode(ReadOnlySpan<byte> data, long presentationTimeTicks)
    {
        if (decoder is null && surround is null)
            return null;

        // An empty span is the pipeline asking whether anything is still buffered, not a lost
        // packet. The Opus decoder conceals a lost packet by generating one, so without this
        // the drain loop invented 64 frames of its own for every real one - 64,192 frames out
        // of a file holding 1,001.
        if (data.IsEmpty)
            return null;

        EnsureBuffer(OpusMultistreamDecoder.MaxPacketSamples * channels);
        if (!(surround?.DecodePacket(data, SampleBuffer, out int samplesPerChannel)
              ?? decoder!.DecodePacket(data, SampleBuffer, out samplesPerChannel)))
            return null;
        return MakeFrame(samplesPerChannel, presentationTimeTicks);
    }

    public override void Flush() { }
}

// ── AC-3 ─────────────────────────────────────────────────────────────────

[Codec("ac3", CodecType.Audio, DisplayName = "AC-3 Software Decoder", Priority = 5)]
public class Ac3DecoderAdapter : AudioDecoderAdapterBase, IStatesMixLevels
{
    AudioMixLevels? IStatesMixLevels.MixLevels => decoder.MixLevels;

    private readonly Ac3Decoder decoder = new();

    /// <summary>What is left of a packet that holds more than one frame.</summary>
    private byte[] rest = [];
    private int restLength;

    public override string CodecId => "ac3";
    public override int SampleRate => decoder.SampleRate;
    public override int Channels => decoder.ChannelCount;
    public override ulong ChannelMask => decoder.ChannelMask;

    /// <summary>AC-3 is self-describing; the sync frame carries rate and channel layout.</summary>
    public override bool Initialize(ReadOnlySpan<byte> codecPrivate) => true;

    public override DecodedAudioFrame? Decode(ReadOnlySpan<byte> data, long presentationTimeTicks)
    {
        EnsureBuffer(Ac3Decoder.SamplesPerFrame * Ac3Decoder.MaxChannels);

        // Six E-AC-3 frames of one block each are one sample of an MP4 file, so the decoder says
        // how much of the packet it used and gets the rest on the next call.
        if (data.IsEmpty)
            data = rest.AsSpan(0, restLength);
        else
            restLength = 0;

        while (!data.IsEmpty)
        {
            int used = decoder.DecodePacket(data, SampleBuffer, out int samplesPerChannel);

            // A packet that makes no sense is dropped whole, as FFmpeg drops it.
            data = used <= 0 ? [] : data[used..];

            if (samplesPerChannel > 0)
            {
                Keep(data);
                return MakeFrame(samplesPerChannel, presentationTimeTicks);
            }
        }

        restLength = 0;
        return null;
    }

    private void Keep(ReadOnlySpan<byte> data)
    {
        restLength = data.Length;
        if (data.IsEmpty)
            return;
        if (rest.Length < data.Length)
            rest = new byte[Math.Max(data.Length, rest.Length * 2)];
        data.CopyTo(rest);
    }

    public override void Flush()
    {
        restLength = 0;
        decoder.Reset();
    }
}

/// <summary>
/// The same decoder under the other name, as in FFmpeg, where both are ac3dec.c. Each reads the
/// bit stream id and takes either.
/// </summary>
[Codec("eac3", CodecType.Audio, DisplayName = "E-AC-3 Software Decoder", Priority = 5)]
public sealed class Eac3DecoderAdapter : Ac3DecoderAdapter
{
    public override string CodecId => "eac3";
}
