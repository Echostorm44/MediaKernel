using System;
using System.Buffers.Binary;
using MediaKernel.Core.Demuxers;
using MediaKernel.Core.Codecs.Audio.Flac;
using MediaKernel.Core.Codecs.Audio.Dts;
using System.IO;

// The demuxer and the decoder each declare a FlacStreamInfo, and this file needs both.
using CodecStreamInfo = MediaKernel.Core.Codecs.Audio.Flac.FlacStreamInfo;

namespace MediaKernel.Core.Demuxers;

/// <summary>
/// A container-less audio stream: MP3, ADTS AAC or AC-3 bytes with no wrapper around them.
/// Shoutcast and Icecast serve exactly this, so the pipeline needs to treat it as a first-class
/// input rather than a special case.
/// </summary>
/// <remarks>
/// The three demuxers behind this already expose the same shape, but they share no base type.
/// Adapting them here keeps <see cref="DecodePipeline"/> from growing another nullable field and
/// another branch in every method for each new elementary format.
/// </remarks>
public interface IElementaryAudioSource : IDisposable
{
    /// <summary>Codec id as the decoder registry knows it, e.g. "mp3", "aac", "ac3", "eac3".</summary>
    string CodecId { get; }

    int SampleRate { get; }

    int ChannelCount { get; }

    /// <summary>Stream duration, or <see cref="TimeSpan.Zero"/> when it cannot be known - which is
    /// the normal case for a live stream.</summary>
    TimeSpan Duration { get; }

    /// <summary>
    /// Whether <see cref="Duration"/> was estimated rather than counted or declared.
    /// </summary>
    /// <remarks>
    /// A DEFAULT IMPLEMENTATION BECAUSE ONLY ONE SOURCE CAN ANSWER YES. Every other elementary
    /// format here either declares its length in a header or does not claim one at all. The MPEG
    /// audio case is specific: no Xing and no VBRI header, with a bitrate that actually varies, so
    /// the length follows only from a frame count. Putting this on the interface without a default
    /// would be a dozen implementations of <c>false</c> for the benefit of one.
    /// </remarks>
    bool DurationIsEstimated => false;

    /// <summary>
    /// Whether the file states how long it is, so that one which ends early can be told from one
    /// that is simply that long.
    /// </summary>
    bool DeclaresLength => Duration > TimeSpan.Zero && !DurationIsEstimated;

    /// <summary>
    /// Whether that statement counts samples rather than bytes, so that audio lost on the way
    /// through the file shows as a difference from it.
    /// </summary>
    bool DeclaresSamples => false;

    /// <summary>What each channel is, where the format says so. Null otherwise.</summary>
    Audio.Ebur128ChannelRole[]? ChannelRoles => null;

    /// <summary>
    /// Bits a second of the coded audio, over the whole stream, or zero when it cannot be told.
    /// </summary>
    /// <param name="start">Where a tag in front of the audio ends, in bytes.</param>
    /// <param name="end">Where the tags behind the audio begin.</param>
    /// <remarks>
    /// The default is for a file that holds audio and tags and nothing else. A format that also
    /// stores pictures or other chunks beside its audio answers for itself.
    /// </remarks>
    double AverageBitRate(long start, long end)
    {
        (long from, long to) = AudioRegion(start, end);
        return Duration > TimeSpan.Zero ? Math.Max(0, to - from) * 8.0 / Duration.TotalSeconds : 0;
    }

    /// <summary>
    /// The bytes of the file that are coded audio, given the ones that are not tags.
    /// </summary>
    (long Start, long End) AudioRegion(long start, long end) => (start, end);

    /// <summary>
    /// Whether the file ends over a second before the audio its own header declares.
    /// </summary>
    /// <param name="start">Where a tag in front of the audio ends, in bytes.</param>
    /// <param name="end">Where the tags behind the audio begin.</param>
    /// <param name="fileLength">The length of the file.</param>
    bool IsCutShort(long start, long end, long fileLength)
    {
        (long from, long to) = AudioRegion(start, end);
        return EndsEarly(from, to - from, fileLength, Duration);
    }

    /// <summary>
    /// What a writer that could not go back and fill in the size leaves there: ffmpeg all ones,
    /// sox a little under two gigabytes. Neither is a length.
    /// </summary>
    internal static bool IsUnfilled(long declared) =>
        declared is >= 0x7F00_0000 and <= 0x8000_0000 or >= 0xFFFF_F000 and <= 0xFFFF_FFFF;

    /// <summary>Whether a declared run of bytes passes the end of the file by over a second.</summary>
    protected static bool EndsEarly(long from, long declared, long fileLength, TimeSpan duration)
    {
        if (IsUnfilled(declared))
            return false;

        return declared > 0 && duration > TimeSpan.Zero
            && from + declared - fileLength > declared / duration.TotalSeconds;
    }

    /// <summary>
    /// Returns the next frame, or null at end of stream.
    /// </summary>
    /// <remarks>
    /// The frame is always whole - unlike the container demuxers this never requires seeking back
    /// into the source, which is what makes it usable on a non-seekable network stream - but it is
    /// not necessarily a copy. See the lifetime note on <see cref="DemuxerPacket.Data"/>: a source
    /// may hand out a window onto its own read buffer, valid until the next call here. This used
    /// to say "the packet owns its payload"; it stopped being true when the MPEG audio, ADTS and
    /// AC-3 sources stopped allocating a fresh array for every frame, and a caller that keeps a
    /// payload has to copy it.
    /// </remarks>
    DemuxerPacket? ReadFrame();

    /// <summary>
    /// Whether a seek may read past packets without decoding them, up to the pre-roll before
    /// the place asked for.
    /// </summary>
    /// <remarks>
    /// True only where a packet states its own length and the decoder needs no more of the past
    /// than <see cref="DecodePipeline"/>'s pre-roll gives it. It stays false for Shorten, whose
    /// packets are slices of one continuous bitstream, for Musepack, whose scale factors are
    /// deltas from the frame before, and for block-coded WAV, whose timestamps count blocks.
    /// </remarks>
    bool PacketsCanBeSkipped => false;

    /// <summary>
    /// Moves close to a position without reading what lies between, for a format where that can
    /// be worked out. The next packet starts at or before the position and states its true time.
    /// </summary>
    /// <returns>False when the source did not move, which leaves the caller to read forward.</returns>
    bool TrySeek(long targetTicks) => false;

    /// <summary>
    /// Bytes in one coded block, for a format whose decoder cannot work it out: ADPCM carries
    /// its predictor in a block header, so the block size is part of the format and not of the
    /// payload. Zero for everything else.
    /// </summary>
    int BlockAlign => 0;

    /// <summary>Bits per CODED sample, where the container states it. Zero otherwise.</summary>
    int BitsPerCodedSample => 0;

    /// <summary>
    /// Out-of-band configuration the decoder needs before the first packet - a FLAC header
    /// chain, an ALAC magic cookie, an OpusHead. Null for a format that configures itself from
    /// every frame header.
    /// </summary>
    byte[]? CodecPrivate => null;

    /// <summary>
    /// Samples per channel of encoder priming to discard at the start of the stream, which is
    /// what makes the join between two tracks gapless. Zero when the format carries no such
    /// statement, or when this file does not make it.
    /// </summary>
    /// <remarks>
    /// This is the elementary-stream counterpart of an MP4 edit list: the container equivalent
    /// reaches <see cref="DecodePipeline"/> through its own route, and both end up in the same
    /// discard path. MP3 is the only elementary format here that states it - in the LAME
    /// extension of its Xing tag - so every other source keeps the zero.
    ///
    /// Zero is also a legitimate padding, so a source that has the field but found it absent
    /// must return zero rather than something sentinel; there is nothing for a caller to do
    /// differently in the two cases.
    /// </remarks>
    long StartSkipSamples => 0;
}

internal sealed class MpegAudioSource(MpegAudioDemuxer demuxer) : IElementaryAudioSource
{
    public string CodecId => demuxer.Codec;
    public int SampleRate => demuxer.SampleRate;
    public int ChannelCount => demuxer.ChannelCount;
    public TimeSpan Duration => demuxer.Duration;
    public bool DurationIsEstimated => demuxer.DurationIsEstimated;
    public bool PacketsCanBeSkipped => true;

    public DemuxerPacket? ReadFrame() => demuxer.ReadFrame();
    public void Dispose() => demuxer.Dispose();

    public double AverageBitRate(long start, long end) => demuxer.AverageBitRate(end);
    public (long Start, long End) AudioRegion(long start, long end) => (demuxer.FirstAudioFrame, end);
    public bool DeclaresLength => demuxer.HasLengthHeader;
    public bool DeclaresSamples => demuxer.HasLengthHeader;
    public bool IsCutShort(long start, long end, long fileLength) => demuxer.IsCutShort(end);

    /// <summary>The LAME tag's encoder priming plus the MP3 decoder's own delay.</summary>
    public long StartSkipSamples => demuxer.StartSkipSamples;
}

internal sealed class AdtsAudioSource(AacDemuxer demuxer) : IElementaryAudioSource
{
    public string CodecId => demuxer.Codec;
    public int SampleRate => demuxer.SampleRate;
    public int ChannelCount => demuxer.ChannelCount;
    public TimeSpan Duration => demuxer.Duration;
    public bool DurationIsEstimated => demuxer.DurationIsEstimated;
    public bool DeclaresLength => false;
    public bool PacketsCanBeSkipped => true;
    public (long Start, long End) AudioRegion(long start, long end) => (demuxer.DataStart, end);

    public DemuxerPacket? ReadFrame() => demuxer.ReadFrame();
    public void Dispose() => demuxer.Dispose();
}

/// <summary>
/// A raw Shorten stream. The rate and channel count come from the header the demuxer parsed;
/// the packets are slices of one continuous bitstream, so the decoder frames its own input.
/// </summary>
internal sealed class ShortenAudioSource(ShortenDemuxer demuxer) : IElementaryAudioSource
{
    public string CodecId => demuxer.Codec;
    public int SampleRate => demuxer.SampleRate;
    public int ChannelCount => demuxer.ChannelCount;
    public TimeSpan Duration => demuxer.Duration;
    public DemuxerPacket? ReadFrame() => demuxer.ReadFrame();
    public void Dispose() => demuxer.Dispose();
}

internal sealed class Ac3AudioSource(Ac3Demuxer demuxer) : IElementaryAudioSource
{
    public string CodecId => demuxer.Codec;
    public int SampleRate => demuxer.SampleRate;
    public int ChannelCount => demuxer.ChannelCount;
    public TimeSpan Duration => demuxer.Duration;
    public bool DeclaresLength => false;
    public bool PacketsCanBeSkipped => true;
    public (long Start, long End) AudioRegion(long start, long end) => (demuxer.DataStart, end);

    public DemuxerPacket? ReadFrame() => demuxer.ReadFrame();
    public void Dispose() => demuxer.Dispose();
}

/// <summary>
/// A WAV file as an elementary audio stream: the format chunk says what the samples are, and
/// the data chunk is nothing but samples.
/// </summary>
/// <remarks>
/// <para>
/// The packet size is a choice this class makes and the file does not: raw PCM has no frames.
/// One tenth of a second keeps a packet small enough to stay in cache and large enough that a
/// long file is not a million packets, and it is always a whole number of sample frames because
/// <c>WavDemuxer.ReadSamples</c> aligns to <c>BlockAlign</c>.
/// </para>
/// <para>
/// The codec id is the ffmpeg name for the format - <c>pcm_s16le</c>, <c>pcm_f32le</c>,
/// <c>pcm_alaw</c> - because that is what selects the decoder, and it is derived from the format
/// tag and the bit width rather than assumed. A tag this decoder does not handle fails loudly
/// here instead of being read as 16-bit by default.
/// </para>
/// </remarks>
internal sealed class WavAudioSource : IElementaryAudioSource
{
    private readonly WavDemuxer demuxer;
    private readonly byte[] buffer;
    private readonly int bytesPerFrame;
    private long samplesRead;

    public WavAudioSource(WavDemuxer wav)
    {
        demuxer = wav;
        WavFormat f = wav.Format;

        CodecId = CodecIdFor(f);
        SampleRate = (int)f.SampleRate;
        ChannelCount = f.Channels;

        // For PCM this is one sample frame; for a block-coded stream BlockAlign is the whole
        // block, which is what ReadSamples aligns to and what the decoder expects per packet.
        bytesPerFrame = f.BlockAlign > 0
            ? f.BlockAlign
            : Math.Max(1, f.Channels * (Math.Max(8, (int)f.BitsPerSample) / 8));

        BlockAlign = f.BlockAlign;

        // ff_get_wav_header overrides bits_per_coded_sample for G.726 from the bit rate
        // (riffdec.c), because for G.726 the format chunk's bits-per-sample field is not the
        // code size. The code size is the ONLY thing that says how to read the bitstream -
        // there is no header of any kind in it - so a stream read at the wrong one decodes to
        // noise without ever failing.
        BitsPerCodedSample = CodecId == "adpcm_g726" && SampleRate > 0
            ? (int)(f.BytesPerSecond * 8 / (uint)SampleRate)
            : f.BitsPerSample;

        // A block-based codec must be fed whole blocks, and one block is one packet: ADPCM
        // carries its predictor in the block header, so a packet cut anywhere else decodes to
        // noise. Raw PCM has no such constraint, and a tenth of a second keeps the packet
        // count sensible.
        int packetBytes = (IsBlockCoded ? 1 : Math.Max(1, SampleRate / 10)) * bytesPerFrame;

        // G.726 is the one exception to both halves of that. Its codes run continuously for
        // the length of the stream with no block structure at all - the format chunk says the
        // block alignment is one byte - so a packet may be any size, as long as its BITS are a
        // whole number of codes. A packet that is a multiple of code_size bytes always is.
        if (CodecId == "adpcm_g726" && BitsPerCodedSample > 0)
            packetBytes = Math.Max(1, packetBytes / BitsPerCodedSample) * BitsPerCodedSample;

        // BlockAlign means nothing here, and whoever writes one puts something else in it.
        if (HoldsCodedFrames)
            packetBytes = 4096;

        buffer = new byte[packetBytes];
    }

    /// <summary>
    /// True when one packet must be exactly one coded block. G.726 is named here as the
    /// exception it is: it is an `adpcm_` codec with no blocks, and feeding it one byte at a
    /// time would work but would make a second of audio four thousand packets.
    /// </summary>
    private bool IsBlockCoded =>
        (CodecId.StartsWith("adpcm", StringComparison.Ordinal) && CodecId != "adpcm_g726")
        || CodecId is "gsm" or "gsm_ms";

    /// <summary>
    /// Whether this is a run of coded frames that packets cut anywhere, which wavdec.c has
    /// parsed (<c>AVSTREAM_PARSE_FULL_RAW</c>). MPEG audio never gets here.
    /// </summary>
    internal bool HoldsCodedFrames => CodecId is "aac" or "ac3" or "eac3" or "dts";

    public string CodecId { get; }

    public int SampleRate { get; }

    public int ChannelCount { get; }

    /// <summary>
    /// <c>BlockAlign</c> from the format chunk. A block-based codec needs it and cannot work
    /// it out; raw PCM ignores it.
    /// </summary>
    public int BlockAlign { get; }

    /// <summary><c>BitsPerSample</c> from the format chunk - the CODED width.</summary>
    public int BitsPerCodedSample { get; }

    public TimeSpan Duration => TimeSpan.FromSeconds(demuxer.DurationSeconds);

    public bool DeclaresLength => Duration > TimeSpan.Zero
        && AudioRegion(0, 0) is var (from, to) && !IElementaryAudioSource.IsUnfilled(to - from);

    public Audio.Ebur128ChannelRole[]? ChannelRoles =>
        Audio.ChannelRoles.FromMask(demuxer.Format.ChannelMask, ChannelCount);

    /// <summary>
    /// The ffmpeg codec name for a WAV format chunk: <c>ff_wav_codec_get_id</c> over
    /// <c>ff_codec_wav_tags</c>, which is what <c>ff_get_wav_header</c> does.
    /// </summary>
    /// <remarks>
    /// What this replaces was a hand-written list of eight tags that threw for the rest -
    /// the third such list found in this tree, after AVI's and ASF's. The table has 84 rows,
    /// so a WAV holding GSM or Truespeech or any of the forty-odd ADPCM variants is now
    /// named correctly and finds no decoder, instead of refusing to open.
    ///
    /// WAVE_FORMAT_EXTENSIBLE is handled the way <c>parse_waveformatex</c> handles it, and
    /// that matters: <c>ff_get_wav_header</c> deliberately does not look tag 0xFFFE up in
    /// the table, because there is a row for DFPWM on that tag and it would win. The real
    /// format is in the subformat GUID, and a GUID whose last twelve bytes are one of the
    /// three base GUIDs wraps a wave format tag in its first four.
    /// </remarks>
    public static string CodecIdFor(WavFormat f)
    {
        uint tag = (ushort)f.FormatTag;

        if (f.FormatTag == WavFormatTag.Extensible)
        {
            Span<byte> guid = stackalloc byte[16];
            if (!f.SubFormat.TryWriteBytes(guid))
                throw new NotSupportedException("WAV: could not read the subformat GUID.");

            if (RiffTags.IsFormatTagGuid(guid))
            {
                tag = BinaryPrimitives.ReadUInt32LittleEndian(guid);
            }
            else
            {
                return RiffTags.CodecGuidGetId(RiffTags.CodecWavGuids, guid)
                    ?? throw new NotSupportedException(
                        $"WAV: WAVEFORMATEXTENSIBLE subformat {f.SubFormat} is in no table "
                      + "in ffmpeg, so there is no codec to name.");
            }
        }

        return RiffTags.WavCodecGetId(tag, f.BitsPerSample)
            ?? throw new NotSupportedException(
                $"WAV: format tag 0x{tag:X4} is in ff_codec_wav_tags nowhere, so there is no "
              + "codec to name. Reading it as PCM would produce noise rather than an error.");
    }

    public bool TrySeek(long targetTicks)
    {
        // Samples and blocks are the same thing only for PCM; see ReadFrame.
        if (IsBlockCoded || HoldsCodedFrames || CodecId == "adpcm_g726" || SampleRate <= 0)
            return false;

        long frame = targetTicks * SampleRate / TimeSpan.TicksPerSecond;
        if (!demuxer.SeekToSample(frame))
            return false;

        samplesRead = demuxer.CurrentSamplePosition;
        return true;
    }

    /// <summary>Of the data chunk, as far as the file really holds it.</summary>
    public (long Start, long End) AudioRegion(long start, long end) => (demuxer.DataChunkOffset, Math.Min(end, demuxer.DataChunkOffset + demuxer.DataChunkSize));

    public bool IsCutShort(long start, long end, long fileLength) =>
        IElementaryAudioSource.EndsEarly(demuxer.DataChunkOffset, demuxer.DataChunkSize, fileLength, Duration);

    public DemuxerPacket? ReadFrame()
    {
        int read = HoldsCodedFrames ? demuxer.ReadBytes(buffer) : demuxer.ReadSamples(buffer);
        if (read <= 0) return null;

        // For a block-coded stream bytesPerFrame is a whole block, so this counts blocks and
        // the timestamps below are in blocks rather than samples. They stay monotonic, and a
        // packet's own sample count comes from the decoder.
        long frames = read / bytesPerFrame;

        // AC-3, DTS and AAC are a run of bytes here, and only the byte rate says how long one is.
        if (HoldsCodedFrames && demuxer.Format.BytesPerSecond > 0)
            frames = read * (long)SampleRate / demuxer.Format.BytesPerSecond;

        long ptsTicks = SampleRate > 0
            ? samplesRead * TimeSpan.TicksPerSecond / SampleRate
            : 0;
        long durationTicks = SampleRate > 0
            ? frames * TimeSpan.TicksPerSecond / SampleRate
            : 0;
        samplesRead += frames;

        // A WINDOW onto the read buffer, not a copy. The interface's contract changed when
        // the MPEG audio, ADTS and AC-3 sources stopped allocating per frame - see the
        // lifetime note on DemuxerPacket.Data - and this one was left behind, so every
        // packet of every WAV allocated its own array. The no-alloc gate measured 824 bytes
        // a read on a G.726 WAV and 96 on a GSM one, which is the packet size each time.
        return new DemuxerPacket(
            0, ptsTicks, ptsTicks, durationTicks, true, new ReadOnlyMemory<byte>(buffer, 0, read));
    }

    public void Dispose() => demuxer.Dispose();
}

/// <summary>
/// An AIFF or AIFF-C file as an elementary audio stream. AIFF samples are big-endian, which is
/// the whole reason <c>pcm_s16be</c> exists.
/// </summary>
internal sealed class AiffAudioSource : IElementaryAudioSource
{
    private readonly AiffDemuxer demuxer;
    private readonly byte[] buffer;
    private readonly int bytesPerFrame;
    private long samplesRead;

    public AiffAudioSource(AiffDemuxer aiff, AiffInfo info)
    {
        demuxer = aiff;
        CodecId = CodecIdFor(info);
        SampleRate = info.SampleRate;
        ChannelCount = info.NumChannels;

        bytesPerFrame = Math.Max(1, info.NumChannels * ((info.SampleSize + 7) / 8));
        int framesPerPacket = Math.Max(1, SampleRate / 10);
        buffer = new byte[framesPerPacket * bytesPerFrame];
    }

    public string CodecId { get; }

    public int SampleRate { get; }

    public int ChannelCount { get; }

    public TimeSpan Duration => SampleRate > 0
        ? TimeSpan.FromSeconds((double)demuxer.Info.NumSampleFrames / SampleRate)
        : TimeSpan.Zero;

    public Audio.Ebur128ChannelRole[]? ChannelRoles => demuxer.ChannelRoles;

    /// <summary>Of the sound chunk alone.</summary>
    public (long Start, long End) AudioRegion(long start, long end) => (demuxer.Info.DataOffset, demuxer.Info.DataOffset + demuxer.Info.DataSize);

    /// <summary>
    /// The ffmpeg codec name for an AIFF COMM chunk. AIFF-C names its compression in a four
    /// character code; the uncompressed ones are NONE and sowt, and sowt is the same samples
    /// the other way round, which is the one case where an AIFF is little-endian.
    /// </summary>
    public static string CodecIdFor(AiffInfo info)
    {
        string compression = (info.CompressionType ?? "NONE").Trim();
        if (compression.Length == 0) compression = "NONE";

        switch (compression)
        {
            case "NONE":
            case "twos":
                return info.SampleSize switch
                {
                    8 => "pcm_s8",
                    16 => "pcm_s16be",
                    24 => "pcm_s24be",
                    32 => "pcm_s32be",
                    _ => throw new NotSupportedException(
                        $"AIFF: {info.SampleSize}-bit NONE is not a width pcm.c decodes."),
                };

            case "sowt":
                return info.SampleSize switch
                {
                    8 => "pcm_s8",
                    16 => "pcm_s16le",
                    24 => "pcm_s24le",
                    32 => "pcm_s32le",
                    _ => throw new NotSupportedException(
                        $"AIFF: {info.SampleSize}-bit sowt is not a width pcm.c decodes."),
                };

            case "fl32":
            case "FL32":
                return "pcm_f32be";

            case "fl64":
            case "FL64":
                return "pcm_f64be";

            case "alaw":
            case "ALAW":
                return "pcm_alaw";

            case "ulaw":
            case "ULAW":
                return "pcm_mulaw";

            default:
                throw new NotSupportedException(
                    $"AIFF: compression type '{compression}' is not PCM. Reading it as PCM "
                  + "would produce noise rather than an error.");
        }
    }

    public bool TrySeek(long targetTicks)
    {
        if (SampleRate <= 0
            || !demuxer.SeekToSampleFrame(targetTicks * SampleRate / TimeSpan.TicksPerSecond))
            return false;

        samplesRead = demuxer.CurrentSampleFrame;
        return true;
    }

    public DemuxerPacket? ReadFrame()
    {
        int read = demuxer.ReadSamples(buffer);
        if (read <= 0) return null;

        read -= read % bytesPerFrame;
        if (read <= 0) return null;

        long frames = read / bytesPerFrame;
        long ptsTicks = SampleRate > 0 ? samplesRead * TimeSpan.TicksPerSecond / SampleRate : 0;
        long durationTicks = SampleRate > 0 ? frames * TimeSpan.TicksPerSecond / SampleRate : 0;
        samplesRead += frames;

        return new DemuxerPacket(
            0, ptsTicks, ptsTicks, durationTicks, true, buffer.AsMemory(0, read));
    }

    public void Dispose() => demuxer.Dispose();
}

/// <summary>
/// A Sun/NeXT AU file as an elementary audio stream. Everything in it is big-endian, and the
/// format was G.711's first home: mu-law is encoding 1 and A-law 27.
/// </summary>
internal sealed class AuAudioSource : IElementaryAudioSource
{
    private readonly AuDemuxer demuxer;
    private readonly byte[] buffer;
    private readonly int bytesPerFrame;
    private long samplesRead;

    public AuAudioSource(AuDemuxer au)
    {
        demuxer = au;
        AuFileHeader h = au.Header;

        CodecId = CodecIdFor(h.Encoding);
        SampleRate = (int)h.SampleRate;
        ChannelCount = (int)h.ChannelCount;

        bytesPerFrame = Math.Max(1, h.BytesPerFrame);
        int framesPerPacket = Math.Max(1, SampleRate / 10);
        buffer = new byte[framesPerPacket * bytesPerFrame];
    }

    public string CodecId { get; }

    public int SampleRate { get; }

    public int ChannelCount { get; }

    public TimeSpan Duration => TimeSpan.FromSeconds(demuxer.Duration);

    /// <summary>
    /// The ffmpeg codec name for an AU encoding type. The ADPCM and G.722 encodings are listed
    /// in AuEncodingType and are not PCM; they throw here rather than being read as linear,
    /// which would be noise.
    /// </summary>
    public static string CodecIdFor(AuEncodingType encoding) => encoding switch
    {
        AuEncodingType.MuLaw8 => "pcm_mulaw",
        AuEncodingType.ALaw8 => "pcm_alaw",
        AuEncodingType.Linear8 => "pcm_s8",
        AuEncodingType.Linear16 => "pcm_s16be",
        AuEncodingType.Linear24 => "pcm_s24be",
        AuEncodingType.Linear32 => "pcm_s32be",
        AuEncodingType.Float32 => "pcm_f32be",
        AuEncodingType.Float64 => "pcm_f64be",
        _ => throw new NotSupportedException(
            $"AU: encoding {encoding} is not PCM. G.721, G.722 and G.723 need an ADPCM "
          + "decoder, and reading one as linear PCM would produce noise rather than an error."),
    };

    public bool TrySeek(long targetTicks)
    {
        if (SampleRate <= 0
            || !demuxer.SeekToSampleFrame(targetTicks * SampleRate / TimeSpan.TicksPerSecond))
            return false;

        samplesRead = demuxer.CurrentSampleFrame;
        return true;
    }

    public DemuxerPacket? ReadFrame()
    {
        int read = demuxer.ReadSamples(buffer);
        if (read <= 0) return null;

        long frames = read / bytesPerFrame;
        long ptsTicks = SampleRate > 0 ? samplesRead * TimeSpan.TicksPerSecond / SampleRate : 0;
        long durationTicks = SampleRate > 0 ? frames * TimeSpan.TicksPerSecond / SampleRate : 0;
        samplesRead += frames;

        return new DemuxerPacket(
            0, ptsTicks, ptsTicks, durationTicks, true, buffer.AsMemory(0, read));
    }

    public void Dispose() => demuxer.Dispose();
}

/// <summary>
/// A native FLAC file as an elementary audio stream.
/// </summary>
/// <remarks>
/// <para>
/// A FLAC stream carries no frame index and no frame-length field, so finding frame boundaries is
/// the whole job; <see cref="FlacParser"/> does it, and this class only moves bytes between the
/// stream and the parser. The old <c>FlacDemuxer.TryReadFrame</c> is not used: it cuts the stream
/// at the next byte pair that looks like a sync code, and on these very test files 116 byte pairs
/// look like one where there are 91 frames.
/// </para>
/// <para>
/// The codec private data is the file's own header chain, from "fLaC" to the first frame, because
/// that is what <c>FlacDecoderAdapter.Initialize</c> parses - the same bytes Matroska stores in
/// CodecPrivate. Read from the file rather than rebuilt from the parsed STREAMINFO, so that a
/// serialisation bug here cannot misreport the stream to the decoder.
/// </para>
/// </remarks>
internal sealed class FlacAudioSource : IElementaryAudioSource
{
    /// <summary>
    /// The sample depth from STREAMINFO, which is where FLAC states it and the only place.
    /// </summary>
    /// <remarks>
    /// Left at the interface's default of zero until the lossless trimmer asked for it and was
    /// told a 16-bit FLAC had no bit depth. A FLAC frame header may leave the depth as "see
    /// STREAMINFO", so the header chain is the only answer - and this class already holds it.
    /// </remarks>
    public int BitsPerCodedSample => streamInfo.BitsPerSample;

    private readonly Stream stream;
    private readonly FlacStreamInfo streamInfo;
    private readonly CodecStreamInfo codecStreamInfo;
    private readonly long audioStart;
    private FlacParser parser;
    private bool clockFromHeader;
    private readonly byte[] readBuffer = new byte[16 * 1024];
    private long samplesEmitted;
    private bool endOfStream;

    public FlacAudioSource(Stream stream, FlacFile file)
    {
        this.stream = stream;
        streamInfo = file.StreamInfo;
        codecStreamInfo = ToCodecStreamInfo(streamInfo);
        parser = new FlacParser(codecStreamInfo);
        audioStart = stream.CanSeek ? stream.Position : 0;

        // The header chain, for the decoder. The stream is positioned at the first frame.
        CodecPrivate = new byte[file.AudioDataOffset];
        long resume = stream.Position;
        stream.Position = 0;
        stream.ReadExactly(CodecPrivate, 0, CodecPrivate.Length);
        stream.Position = resume;
    }

    /// <summary>"fLaC" plus the metadata blocks, as Matroska would store them.</summary>
    public byte[] CodecPrivate { get; }

    /// <summary>
    /// The demuxer's STREAMINFO as the decoder's, which is the shape
    /// <see cref="FlacDecoder.ParseFrameHeader"/> takes. The parser needs only the three fields a
    /// frame header can omit - sample rate, block size and sample size - but passing the whole
    /// block keeps the two in step if that changes.
    /// </summary>
    private static CodecStreamInfo ToCodecStreamInfo(in FlacStreamInfo info) => new(
        (ushort)info.MinBlockSize,
        (ushort)info.MaxBlockSize,
        (uint)info.MinFrameSize,
        (uint)info.MaxFrameSize,
        (uint)info.SampleRate,
        (byte)info.Channels,
        (byte)info.BitsPerSample,
        (ulong)info.TotalSamples,
        info.Md5Signature ?? []);

    public string CodecId => "flac";

    public int SampleRate => (int)streamInfo.SampleRate;

    public int ChannelCount => streamInfo.Channels;

    public TimeSpan Duration => streamInfo.Duration;

    public bool DeclaresSamples => true;

    /// <summary>From the first frame, because the pictures are in the chain before it.</summary>
    public (long Start, long End) AudioRegion(long start, long end) => (audioStart, end);

    /// <summary>
    /// STREAMINFO counts samples and not bytes, so the last frame of the file is asked for its number.
    /// </summary>
    public bool IsCutShort(long start, long end, long fileLength)
    {
        long total = (long)streamInfo.TotalSamples;
        if (total <= 0 || SampleRate <= 0 || end <= audioStart)
            return false;

        int size = Math.Clamp((int)streamInfo.MaxFrameSize * 2, 64 * 1024, 1024 * 1024);
        byte[] window = System.Buffers.ArrayPool<byte>.Shared.Rent(size);
        long resume = stream.Position;

        try
        {
            stream.Position = Math.Max(audioStart, end - size);
            int want = (int)Math.Min(size, end - stream.Position);
            int read = stream.ReadAtLeast(window.AsSpan(0, want), want, throwOnEndOfStream: false);

            for (int i = read - LongestHeader; i >= 0; i--)
            {
                if (IsFrame(window.AsSpan(i, read - i), out var header)
                    && FirstSampleOf(header) is var first && first < total)
                {
                    return total - first - header.BlockSize > SampleRate;
                }
            }

            return false;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(window);
            stream.Position = resume;
        }
    }

    public DemuxerPacket? ReadFrame()
    {
        while (true)
        {
            // Anything the parser can already prove, before reading more.
            if (TryTakeFrame(out var ready))
                return ready;

            if (endOfStream)
            {
                while (parser.Flush(out var tail))
                {
                    if (parser.CurrentFrameIsJunk)
                        continue;
                    return MakePacket(tail);
                }
                return null;
            }

            int read = stream.ReadAtLeast(readBuffer, readBuffer.Length, throwOnEndOfStream: false);
            if (read <= 0)
            {
                endOfStream = true;
                continue;
            }

            pending = readBuffer.AsMemory(0, read);
            pendingOffset = 0;
        }
    }

    public bool PacketsCanBeSkipped => true;

    /// <summary>
    /// Bisects the file on the sample number every FLAC frame header states.
    /// </summary>
    /// <remarks>
    /// A SEEKTABLE is optional, commonly absent and sometimes wrong, and the frame headers are
    /// neither. A header is believed when it carries the right CRC-8, agrees with STREAMINFO and
    /// numbers itself between its neighbours. A false one that passed all three would cost some
    /// decoding and not the position, because the clock is taken again from the first frame the
    /// parser proves with a CRC-16.
    /// </remarks>
    public bool TrySeek(long targetTicks)
    {
        if (!stream.CanSeek || SampleRate <= 0)
            return false;

        const int closeEnough = 64 * 1024;
        long target = targetTicks * SampleRate / TimeSpan.TicksPerSecond;
        long low = audioStart, high = stream.Length;
        long lowSample = 0;
        long highSample = streamInfo.TotalSamples > 0 ? (long)streamInfo.TotalSamples : long.MaxValue;
        byte[] window = System.Buffers.ArrayPool<byte>.Shared.Rent(closeEnough);

        try
        {
            while (high - low > closeEnough)
            {
                long middle = low + (high - low) / 2;
                if (!FindFrame(window.AsSpan(0, closeEnough), middle, high, lowSample, highSample,
                               out long at, out long sample))
                {
                    high = middle;
                }
                else if (sample <= target)
                {
                    low = at;
                    lowSample = sample;
                }
                else
                {
                    high = middle;
                    highSample = sample;
                }
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(window);
        }

        stream.Position = low;
        parser = new FlacParser(codecStreamInfo);
        pending = default;
        pendingOffset = 0;
        endOfStream = false;
        clockFromHeader = true;
        return true;
    }

    private bool FindFrame(Span<byte> window, long from, long limit, long lowSample,
                           long highSample, out long at, out long sample)
    {
        while (from < limit)
        {
            stream.Position = from;
            int want = (int)Math.Min(window.Length, limit - from);
            int read = stream.ReadAtLeast(window[..want], want, throwOnEndOfStream: false);

            for (int i = 0; i + LongestHeader <= read; i++)
            {
                if (!IsFrame(window[i..read], out var header))
                    continue;

                long number = FirstSampleOf(header);
                if (number < lowSample || number > highSample)
                    continue;

                at = from + i;
                sample = number;
                return true;
            }

            if (read < want || read <= LongestHeader)
                break;
            from += read - LongestHeader + 1;
        }

        at = sample = 0;
        return false;
    }

    private const int LongestHeader = 16;

    /// <summary>Whether a frame header with the right CRC, agreeing with STREAMINFO, begins here.</summary>
    private bool IsFrame(ReadOnlySpan<byte> at, out MediaKernel.Core.Codecs.Audio.Flac.FlacFrameHeader header)
    {
        header = default;
        return at[0] == 0xFF && (at[1] & 0xFE) == 0xF8
            && FlacDecoder.ParseFrameHeader(at, codecStreamInfo, out header, out _)
            && header.SampleRate == codecStreamInfo.SampleRate
            && header.ChannelCount == codecStreamInfo.ChannelCount
            && header.BitsPerSample == codecStreamInfo.BitsPerSample;
    }

    /// <summary>A fixed-block-size stream numbers its frames, a variable one its samples.</summary>
    private long FirstSampleOf(in MediaKernel.Core.Codecs.Audio.Flac.FlacFrameHeader header) => header.VariableBlockSize
        ? (long)header.FrameOrSampleNumber
        : (long)header.FrameOrSampleNumber * streamInfo.MaxBlockSize;

    private Memory<byte> pending;
    private int pendingOffset;

    /// <summary>Where a frame is copied out of the parser; see <see cref="MakePacket"/>.</summary>
    private byte[] frameCopy = new byte[1 << 14];

    /// <summary>
    /// Push what is left of the last read into the parser until it yields a frame or runs out.
    /// </summary>
    /// <remarks>
    /// A false return from <see cref="FlacParser.Parse"/> does not mean there is no frame: the
    /// parser buffers, decides, and hands the frame over on the following call. The loop therefore
    /// ends only when the parser stops taking input.
    /// </remarks>
    private bool TryTakeFrame(out DemuxerPacket? packet)
    {
        packet = null;
        while (pendingOffset < pending.Length)
        {
            bool got = parser.Parse(pending.Span[pendingOffset..], out int consumed, out var frame);
            pendingOffset += consumed;

            if (got)
            {
                if (parser.CurrentFrameIsJunk)
                    continue;
                packet = MakePacket(frame);
                return true;
            }

            if (consumed == 0)
                return false;
        }
        return false;
    }

    private DemuxerPacket MakePacket(ReadOnlyMemory<byte> frame)
    {
        long blockSize = parser.CurrentFrameHeader.BlockSize;
        if (clockFromHeader)
        {
            samplesEmitted = FirstSampleOf(parser.CurrentFrameHeader);
            clockFromHeader = false;
        }
        long ptsTicks = SampleRate > 0 ? samplesEmitted * TimeSpan.TicksPerSecond / SampleRate : 0;
        long durationTicks = SampleRate > 0 ? blockSize * TimeSpan.TicksPerSecond / SampleRate : 0;
        samplesEmitted += blockSize;

        // The parser's memory is only valid until its next call, so the frame is copied out -
        // into a buffer this source reuses, not a fresh array. That is the lifetime
        // DemuxerPacket.Data documents: valid until the next ReadFrame here. A fresh array cost
        // about 11 KB per frame, which on a FLAC stream is the largest single allocation on the
        // decode thread.
        if (frameCopy.Length < frame.Length)
            frameCopy = new byte[Math.Max(frame.Length, frameCopy.Length * 2)];
        frame.Span.CopyTo(frameCopy);

        return new DemuxerPacket(0, ptsTicks, ptsTicks, durationTicks, true,
                                 frameCopy.AsMemory(0, frame.Length));
    }

    public void Dispose() { }
}

/// <summary>
/// A raw DTS elementary stream: nothing but core frames, each carrying its own length.
/// </summary>
/// <remarks>
/// <para>
/// Far simpler than <see cref="FlacAudioSource"/>, and for one reason: a DTS core frame header
/// states its own byte size, so finding the next frame is addition rather than the CRC-scored
/// search <c>flac_parser.c</c> needs. The sync word is still checked at every candidate position
/// so that a stream which starts mid-frame resynchronises instead of cutting every frame at the
/// wrong place.
/// </para>
/// <para>
/// Only the big-endian 16-bit layout is handled here, which is what the probe detects.
/// <see cref="MediaKernel.Core.Codecs.Audio.Dts.Dca.ConvertBitstream"/> in the decoder handles
/// all four, so a little-endian or 14-bit frame arriving from a container still decodes; it is
/// only the raw-file case that is not probed for.
/// </para>
/// </remarks>
internal sealed class DtsAudioSource : IElementaryAudioSource
{
    private readonly Stream stream;
    private byte[] buffer = new byte[1 << 16];
    private int length;
    private int position;
    private bool endOfStream;
    private long samplesEmitted;
    private long bytesRemaining;

    private int sampleRate;
    private int channelCount;

    /// <param name="byteLimit">
    /// How many bytes from the stream's current position belong to this stream. A raw <c>.dts</c>
    /// file runs to the end, but a DTS-HD container's elementary data is one chunk inside a file
    /// whose later chunks contain encoded frames of their own, so reading past the chunk decodes
    /// bytes that are not part of the programme.
    /// </param>
    public DtsAudioSource(Stream stream, long byteLimit = long.MaxValue)
    {
        this.stream = stream;
        bytesRemaining = byteLimit;

        // Read the first frame's header so the track can be described before anything decodes.
        // The position is left where it was, because ReadFrame starts from the beginning.
        Fill();
        int at = FindSync(out bool isExss);
        if (at >= 0 && !isExss && TryDescribe(at))
        {
            // Described from the core header; nothing consumed.
        }
        else if (at >= 0 && isExss)
        {
            // No core to describe the track with. The sample rate comes out of the XLL common
            // header instead, which is also where the frame duration comes from, and the
            // channel count comes from the container - a raw core-less .dts has no way to
            // state it, which is why a .dtshd carries AUPR-HDR.
            ExssXllSamplesAt(at, Math.Min(ExssFrameSizeAt(at), length - at));
        }
    }

    public string CodecId => "dts";

    public int SampleRate => sampleRate;

    public int ChannelCount => channelCount;

    /// <summary>
    /// Not known. A raw DTS file has no header and no index, and the frame count is only
    /// discoverable by walking the whole file - which is what
    /// <see cref="TimeSpan.Zero"/> means to every caller of this interface.
    /// </summary>
    public TimeSpan Duration => TimeSpan.Zero;

    public bool PacketsCanBeSkipped => true;

    public DemuxerPacket? ReadFrame()
    {
        while (true)
        {
            int at = FindSync(out bool isExss);
            if (at >= 0)
            {
                // An EXSS sync word with no core in front of it: the substream is the whole
                // frame, and its declared size is the frame size.
                int frameSize = isExss ? ExssFrameSizeAt(at) : FrameSizeAt(at);

                if (isExss && at + 10 > length && !endOfStream)
                {
                    // Not enough bytes to read the substream's own length yet.
                    position = at;
                    Fill();
                    continue;
                }

                // A DTS-HD frame is the core frame AND the extension substream that follows it,
                // delivered as one packet - that is what dca_parser.c's frame-end rule produces
                // and what the decoder expects, because the extensions refine the core's own
                // subbands. Splitting them hands the decoder a core frame it decodes at core
                // quality and then an orphan substream it cannot use.
                if (frameSize > 0 && !isExss)
                {
                    int exssAt = (at + frameSize + 3) & ~3;
                    if (exssAt + 10 <= length)
                    {
                        if (IsExssSyncAt(exssAt))
                        {
                            int exssSize = ExssFrameSizeAt(exssAt);
                            if (exssSize > 0)
                                frameSize = exssAt - at + exssSize;
                        }
                    }
                    else if (!endOfStream)
                    {
                        // Not enough bytes to tell yet. Read more rather than guess.
                        position = at;
                        Fill();
                        continue;
                    }
                }

                if (frameSize > 0 && at + frameSize <= length)
                {
                    position = at + frameSize;

                    if (sampleRate == 0 && !isExss)
                        TryDescribe(at);

                    int samples = isExss
                        ? ExssXllSamplesAt(at, frameSize)
                        : SamplesAt(at);
                    if (samples < 0)
                        samples = 0;
                    long ptsTicks = sampleRate > 0
                        ? samplesEmitted * TimeSpan.TicksPerSecond / sampleRate : 0;
                    long durationTicks = sampleRate > 0
                        ? (long)samples * TimeSpan.TicksPerSecond / sampleRate : 0;
                    samplesEmitted += samples;

                    return new DemuxerPacket(0, ptsTicks, ptsTicks, durationTicks, true,
                                             buffer.AsSpan(at, frameSize).ToArray());
                }

                // A frame the buffer cannot hold yet. Keep it and read more.
                position = at;
            }
            else
            {
                // Nothing usable; keep the last three bytes in case a sync word straddles.
                position = Math.Max(0, length - 3);
            }

            if (endOfStream)
                return null;

            Fill();
        }
    }

    /// <summary>Compact what is left and read more on top of it.</summary>
    private void Fill()
    {
        if (position > 0)
        {
            Array.Copy(buffer, position, buffer, 0, length - position);
            length -= position;
            position = 0;
        }

        if (length == buffer.Length)
            Array.Resize(ref buffer, buffer.Length * 2);

        int want = (int)Math.Min(buffer.Length - length, bytesRemaining);
        if (want <= 0)
        {
            endOfStream = true;
            return;
        }

        int read = stream.Read(buffer, length, want);
        if (read <= 0)
        {
            endOfStream = true;
        }
        else
        {
            length += read;
            bytesRemaining -= read;
        }
    }

    /// <summary>The next big-endian core sync word at or after <see cref="position"/>, or -1.</summary>
    /// <summary>
    /// The next frame start, which is EITHER a core sync word or an extension substream one.
    /// </summary>
    /// <remarks>
    /// <c>dca_parser.c</c>'s <c>IS_MARKER</c> is <c>IS_CORE_MARKER || IS_EXSS_MARKER</c>, and
    /// the second half is not redundant: a DTS-HD Master Audio stream authored with no
    /// backward-compatible core - <c>xll_51_24_48_none</c> in FFmpeg's own suite - contains no
    /// core sync word anywhere, so looking only for that one finds no frames at all and reports
    /// an empty track rather than an error.
    /// </remarks>
    private int FindSync(out bool isExss)
    {
        for (int at = position; at + DcaLimits.CoreFrameHeaderSize <= length; at++)
        {
            if (buffer[at] == 0x7F && buffer[at + 1] == 0xFE
                && buffer[at + 2] == 0x80 && buffer[at + 3] == 0x01)
            {
                isExss = false;
                return at;
            }
            if (IsExssSyncAt(at))
            {
                isExss = true;
                return at;
            }
        }
        isExss = false;
        return -1;
    }

    /// <summary>
    /// The sample count of an extension substream frame that carries XLL and no core.
    /// </summary>
    /// <remarks>
    /// <c>dca_parse_params</c>'s XLL branch, which reads the sample count straight out of the
    /// XLL common header rather than from an asset field: 32 bits of sync word, 4 of version, 8
    /// of header size, then the frame-size field whose WIDTH is itself the next five bits plus
    /// one, 4 bits of channel set count, and then the two four-bit logs whose SUM is
    /// log2(samples per frame). Returns -1 when the header is not there or not XLL.
    /// <para>
    /// The doubling above 96 kHz is the second frequency band: the header counts samples per
    /// band, and two bands interleave to twice as many.
    /// </para>
    /// </remarks>
    private int ExssXllSamplesAt(int at, int frameSize)
    {
        var reader = default(MediaKernel.Core.Codecs.MpegVideo.GetBitContext);
        int window = Math.Min(frameSize, length - at);
        if (window < 16)
            return -1;

        byte[] bytes = buffer.AsSpan(at, window).ToArray();
        var exss = new DcaExssParser();
        if (!exss.Parse(bytes, 0, window))
            return -1;
        if ((exss.Asset.ExtensionMask & DcaExtensionMask.ExssXll) == 0)
            return -1;

        int xllAt = exss.Asset.XllOffset;
        if (xllAt < 0 || xllAt + 8 > window)
            return -1;

        reader.InitGetBits8(bytes, xllAt, Math.Min(exss.Asset.XllSize, window - xllAt));
        if (reader.GetBits(32) != DcaSyncwords.Xll)
            return -1;
        if (reader.GetBits(4) != 0)
            return -1;

        reader.SkipBits(8);
        reader.SkipBits((int)reader.GetBits(5) + 1);
        reader.SkipBits(4);
        int nsamplesLog2 = (int)reader.GetBits(4) + (int)reader.GetBits(4);
        if (nsamplesLog2 > 24)
            return -1;

        int rate = exss.Asset.MaxSampleRate;
        if (rate > 0)
            sampleRate = rate;

        return (1 + (rate > 96000 ? 1 : 0)) << nsamplesLog2;
    }

    /// <summary>
    /// frame_size from the header: 14 bits starting at bit 46, plus one.
    /// </summary>
    private int FrameSizeAt(int at)
    {
        int size = ((buffer[at + 5] & 0x03) << 12 | buffer[at + 6] << 4 | buffer[at + 7] >> 4) + 1;
        return size >= 96 ? size : -1;
    }

    /// <summary>True when the extension substream sync word sits at this offset.</summary>
    private bool IsExssSyncAt(int at)
        => buffer[at] == 0x64 && buffer[at + 1] == 0x58
        && buffer[at + 2] == 0x20 && buffer[at + 3] == 0x25;

    /// <summary>
    /// <c>EXSS_FRAMESIZE</c> from dca_parser.c: the byte length an extension substream declares
    /// for itself.
    /// </summary>
    /// <remarks>
    /// Counting the header out from the sync word: 32 bits of sync, 8 user defined, 2 of
    /// substream index, then a flag saying whether the two length fields are the short or the
    /// long form. Short is an 8-bit header length and a 16-bit substream size; long is 12 and
    /// 20. So the field this wants starts at bit 51 or bit 55 and the widest case ends at bit
    /// 74, which is why the caller needs ten bytes in hand before asking.
    /// </remarks>
    private int ExssFrameSizeAt(int at)
    {
        bool wideHdr = (buffer[at + 5] & 0x20) != 0;
        int bitPos = 43 + 8 + 4 * (wideHdr ? 1 : 0);
        int nbits = 16 + 4 * (wideHdr ? 1 : 0);

        int value = 0;
        for (int i = 0; i < nbits; i++)
        {
            int bit = bitPos + i;
            value = value << 1 | (buffer[at + (bit >> 3)] >> (7 - (bit & 7))) & 1;
        }
        return value + 1;
    }

    /// <summary>npcmblocks * 32: the PCM samples per channel this frame decodes to.</summary>
    private int SamplesAt(int at)
    {
        int npcmblocks = ((buffer[at + 4] & 0x01) << 6 | buffer[at + 5] >> 2) + 1;
        return npcmblocks * DcaLimits.PcmBlockSamples;
    }

    private bool TryDescribe(int at)
    {
        var header = default(DcaCoreFrameHeader);
        var reader = default(MediaKernel.Core.Codecs.MpegVideo.GetBitContext);
        byte[] window = buffer.AsSpan(at, Math.Min(32, length - at)).ToArray();
        reader.InitGetBits8(window, window.Length);

        if (Dca.ParseCoreFrameHeader(ref header, ref reader) != DcaParseError.None)
            return false;

        sampleRate = (int)DcaData.SampleRates[header.SrCode];

        // The channel count comes from the audio mode plus the LFE flag, which is what the core
        // decoder derives its speaker mask from.
        channelCount = DcaData.Channels[header.AudioMode] + (header.LfePresent != 0 ? 1 : 0);
        return true;
    }

    public void Dispose() { }
}

/// <summary>
/// A CAF file as an elementary audio stream. <see cref="CafDec"/> does the reading; this turns
/// its packets into the pipeline's, and its frame counts into timestamps.
/// </summary>
/// <remarks>
/// The priming and remainder the packet table declares are reported rather than applied. CAF
/// states an encoder delay the same way an MP4 edit list does, and nothing in this pipeline
/// trims decoded samples yet - MP4's skip is read by its own caller too. Reporting it here at
/// least puts the number where a caller can reach it instead of losing it in the demuxer.
/// </remarks>
internal sealed class CafAudioSource : IElementaryAudioSource
{
    private readonly CafDec caf;
    private byte[] buffer = new byte[4096];

    public CafAudioSource(CafDec caf) => this.caf = caf;

    public string CodecId => caf.CodecId;

    public int SampleRate => caf.SampleRate;

    public int ChannelCount => caf.ChannelCount;

    public int BlockAlign => caf.BlockAlign;

    public int BitsPerCodedSample => caf.BitsPerCodedSample;

    public byte[]? CodecPrivate => caf.Extradata;

    public Audio.Ebur128ChannelRole[]? ChannelRoles => caf.ChannelRoles;

    /// <summary>Encoder delay in sample frames, zero when the file declares none.</summary>
    public int InitialPadding => caf.InitialPadding;

    /// <summary>Padding in sample frames at the end of the last packet.</summary>
    public uint TrailingPadding => caf.TrailingPadding;

    public TimeSpan Duration => caf.SampleRate > 0 && caf.StreamDuration > 0
        ? TimeSpan.FromSeconds(caf.StreamDuration / (double)caf.SampleRate)
        : TimeSpan.Zero;

    /// <summary>Of the data chunk alone.</summary>
    public (long Start, long End) AudioRegion(long start, long end) => (caf.DataStart, caf.DataSize > 0 ? caf.DataStart + caf.DataSize : end);

    public DemuxerPacket? ReadFrame()
    {
        if (!caf.ReadPacket(ref buffer, out CafPacketInfo info))
            return null;

        // The packet table counts in sample frames and a negative timestamp is how CAF says
        // "this much of the first packet is priming". The pipeline's timestamps are ticks and
        // start at zero, so the priming is where the clock starts.
        long startFrame = Math.Max(0, info.Pts);
        long ptsTicks = caf.SampleRate > 0
            ? startFrame * TimeSpan.TicksPerSecond / caf.SampleRate
            : 0;
        long durationTicks = caf.SampleRate > 0
            ? info.Frames * TimeSpan.TicksPerSecond / caf.SampleRate
            : 0;

        // A window onto the reused buffer, which the interface allows: valid until the next
        // call here. Copying would be an allocation on every packet.
        //
        // info.Remainder is the 'pakt' chunk's trailing padding, which is only ever set on
        // the last packet. A block-coded format decodes whole blocks, so without this the
        // pipeline emits the encoder's padding past the end of the file - 60 samples on a
        // two-second IMA ADPCM CAF, which ffmpeg trims and nothing here did.
        return new DemuxerPacket(
            0, ptsTicks, ptsTicks, durationTicks, true, buffer.AsMemory(0, info.Size),
            endTrimSamples: (int)info.Remainder);
    }

    public void Dispose() { }
}

/// <summary>
/// A VOC file as an elementary audio stream.
/// </summary>
/// <remarks>
/// A VOC states its sample rate, channel count and codec in its first data block rather than in
/// a header - ffmpeg sets AVFMTCTX_NOHEADER on this format for exactly that reason - so the
/// first packet is read here in the constructor and held until the first ReadFrame asks for it.
/// Everything this interface exposes about the track is only knowable afterwards.
/// </remarks>
internal sealed class VocAudioSource : IElementaryAudioSource
{
    private readonly VocDec voc;
    private byte[] buffer = new byte[2048];
    private VocPacketInfo first;
    private bool firstPending;

    public VocAudioSource(VocDec voc)
    {
        this.voc = voc;
        firstPending = voc.ReadPacket(ref buffer, out first);
    }

    public string CodecId => voc.CodecId;

    public int SampleRate => voc.SampleRate;

    public int ChannelCount => voc.ChannelCount;

    public int BitsPerCodedSample => voc.BitsPerCodedSample;

    /// <summary>
    /// Not known. A VOC is a chain of blocks with no total length, and the last one may declare
    /// no size at all, so the duration costs a walk of the whole file.
    /// </summary>
    public TimeSpan Duration => TimeSpan.Zero;

    public DemuxerPacket? ReadFrame()
    {
        VocPacketInfo info;
        if (firstPending)
        {
            firstPending = false;
            info = first;
        }
        else if (!voc.ReadPacket(ref buffer, out info))
        {
            return null;
        }

        // A packet of a codec whose frame duration ffmpeg cannot work out carries NOPTS, and
        // the pipeline's timestamps are ticks from zero. Clamping to zero there would claim a
        // timestamp the file does not have, so such a packet is given the only honest answer
        // available to a monotonic clock: the previous one's.
        long ptsTicks = info.Pts != VocDec.NoPts && voc.SampleRate > 0
            ? info.Pts * TimeSpan.TicksPerSecond / voc.SampleRate
            : lastPtsTicks;
        long durationTicks = voc.SampleRate > 0
            ? info.Duration * TimeSpan.TicksPerSecond / voc.SampleRate
            : 0;
        lastPtsTicks = ptsTicks;

        // A window onto the reused buffer, valid until the next call, as the interface allows.
        return new DemuxerPacket(
            0, ptsTicks, ptsTicks, durationTicks, true, buffer.AsMemory(0, info.Size));
    }

    private long lastPtsTicks;

    public void Dispose() { }
}

/// <summary>
/// A Maxis XA file as an elementary audio stream. One packet is one ADPCM block, which is what
/// the decoder has to be fed: the block carries its own coefficients and shift, and the
/// predictor runs on across blocks, so a packet cut anywhere else decodes to noise.
/// </summary>
internal sealed class XaAudioSource : IElementaryAudioSource
{
    private readonly XaDec xa;
    private readonly byte[] buffer;
    private long samplesEmitted;

    public XaAudioSource(XaDec xa)
    {
        this.xa = xa;
        buffer = new byte[xa.BlockAlign];
    }

    public string CodecId => xa.CodecId;

    public int SampleRate => xa.SampleRate;

    public int ChannelCount => xa.ChannelCount;

    /// <summary>
    /// The block size, which the ADPCM decoder needs and the file does not state - the
    /// header's own block-align field is one of the three xa_read_header skips.
    /// </summary>
    public int BlockAlign => xa.BlockAlign;

    /// <summary>Four, which is what EA ADPCM codes a sample in.</summary>
    public int BitsPerCodedSample => 4;

    /// <summary>
    /// From the decoded size in the header, which is a count of OUTPUT bytes: sixteen-bit
    /// samples, one per channel.
    /// </summary>
    /// <remarks>
    /// It used to read that figure as a count of input blocks and multiply by the 28 frames
    /// each one decodes to, which made <c>SC2KBUG.XA</c> 211 seconds long where ffprobe
    /// measures 56.6 - and 4,991,624 output bytes is exactly 1,247,906 stereo frames at
    /// sixteen bits, which is 56.6 seconds at 22050 Hz.
    /// </remarks>
    public TimeSpan Duration => xa.SampleRate > 0 && xa.ChannelCount > 0
        ? TimeSpan.FromSeconds(xa.OutSize / (2.0 * xa.ChannelCount) / xa.SampleRate)
        : TimeSpan.Zero;

    public DemuxerPacket? ReadFrame()
    {
        if (!xa.ReadPacket(buffer, out int size, out int duration))
            return null;

        long ptsTicks = xa.SampleRate > 0
            ? samplesEmitted * TimeSpan.TicksPerSecond / xa.SampleRate
            : 0;
        long durationTicks = xa.SampleRate > 0
            ? duration * TimeSpan.TicksPerSecond / xa.SampleRate
            : 0;
        samplesEmitted += duration;

        return new DemuxerPacket(
            0, ptsTicks, ptsTicks, durationTicks, true, buffer.AsMemory(0, size));
    }

    public void Dispose() { }
}

/// <summary>
/// A TTA file as an elementary audio stream. One packet is one frame, and its length comes
/// from the seek table rather than from the frame itself.
/// </summary>
internal sealed class TtaAudioSource : IElementaryAudioSource
{
    private readonly TtaDec tta;
    private byte[] buffer = new byte[1 << 16];

    public TtaAudioSource(TtaDec tta) => this.tta = tta;

    public string CodecId => tta.CodecId;

    public int SampleRate => tta.SampleRate;

    public int ChannelCount => tta.ChannelCount;

    public int BitsPerCodedSample => tta.BitsPerCodedSample;

    /// <summary>
    /// The 22-byte TTA1 header. The decoder reads the format, channel count, bit depth, rate
    /// and total length out of it and refuses a stream without it, exactly as ffmpeg's does -
    /// a TTA frame carries none of that.
    /// </summary>
    public byte[]? CodecPrivate => tta.Extradata;

    public TimeSpan Duration => tta.SampleRate > 0
        ? TimeSpan.FromSeconds(tta.NbSamples / (double)tta.SampleRate)
        : TimeSpan.Zero;

    public bool DeclaresSamples => true;

    /// <summary>The frames, which the seek table in front of them measures.</summary>
    public (long Start, long End) AudioRegion(long start, long end) => tta.FrameRegion;

    public bool PacketsCanBeSkipped => true;

    public bool TrySeek(long targetTicks) => tta.SampleRate > 0 && tta.CanSeek
        && tta.ReadSeek(targetTicks * tta.SampleRate / TimeSpan.TicksPerSecond);

    public DemuxerPacket? ReadFrame()
    {
        if (!tta.ReadPacket(ref buffer, out int size, out long dts, out int duration))
            return null;

        long ptsTicks = tta.SampleRate > 0
            ? dts * TimeSpan.TicksPerSecond / tta.SampleRate
            : 0;
        long durationTicks = tta.SampleRate > 0
            ? duration * TimeSpan.TicksPerSecond / tta.SampleRate
            : 0;

        return new DemuxerPacket(
            0, ptsTicks, ptsTicks, durationTicks, true, buffer.AsMemory(0, size));
    }

    public void Dispose() { }
}

/// <summary>
/// WavPack as an elementary audio source.
/// </summary>
/// <remarks>
/// A WavPack packet is the run of blocks from the one flagged initial to the one flagged final,
/// and it is handed over whole, headers included, because the decoder reads each block's header
/// to find its metadata sub-blocks. There is no codec private data: every block states its own
/// rate, width and channel count, which is why <see cref="CodecPrivate"/> is null rather than
/// a header slice.
/// </remarks>
internal sealed class WavPackAudioSource : IElementaryAudioSource
{
    private readonly WvDec wv;

    /// <summary>
    /// Reused across packets. The demuxer grows this and never replaces it, so a
    /// steady-state stream settles on one array. It allocated a fresh array per packet until
    /// the allocation gate measured 20,964 bytes a read on the day the codec landed - and a
    /// demuxer that allocates per packet drops frames exactly as readily as a decoder that
    /// allocates per frame.
    /// </summary>
    private byte[] buffer = [];

    public WavPackAudioSource(WvDec wv) => this.wv = wv;

    public string CodecId => "wavpack";

    public int SampleRate => wv.SampleRate;

    public int ChannelCount => wv.ChannelCount;

    public int BitsPerCodedSample => wv.BitsPerCodedSample;

    /// <summary>
    /// None. A WavPack block is self-describing, unlike TTA where the file header IS the
    /// extradata.
    /// </summary>
    public byte[]? CodecPrivate => null;

    public TimeSpan Duration => wv.SampleRate > 0 && wv.TotalSamples > 0
        ? TimeSpan.FromSeconds(wv.TotalSamples / (double)wv.SampleRate)
        : TimeSpan.Zero;

    public bool DeclaresSamples => true;

    public Audio.Ebur128ChannelRole[]? ChannelRoles => Audio.ChannelRoles.FromMask(wv.ChannelMask, ChannelCount);

    public bool PacketsCanBeSkipped => true;

    public DemuxerPacket? ReadFrame()
    {
        if (!wv.ReadPacket(ref buffer, out int size, out long pts, out int duration))
            return null;

        long ptsTicks = wv.SampleRate > 0
            ? pts * TimeSpan.TicksPerSecond / wv.SampleRate
            : 0;
        long durationTicks = wv.SampleRate > 0
            ? duration * TimeSpan.TicksPerSecond / wv.SampleRate
            : 0;

        // Every WavPack block is independently decodable - the parser clears the decorrelation
        // and entropy state before reading each one - so every packet is a seek point.
        return new DemuxerPacket(
            0, ptsTicks, ptsTicks, durationTicks, true, buffer.AsMemory(0, size));
    }

    public void Dispose() { }
}
/// <summary>
/// Monkey's Audio frames from <see cref="ApeDemuxer"/>.
/// </summary>
/// <remarks>
/// <para>
/// The packet is handed over with the demuxer's eight-byte prefix still on the front - the block
/// count and bit offset - because <c>ApeDec</c> reads them back off it, exactly as ffmpeg's
/// decoder does. Stripping them here would look tidier and would feed the decoder a block count
/// taken from the audio.
/// </para>
/// <para>
/// <see cref="CodecPrivate"/> is the six-byte ALACSpecificConfig equivalent: version, compression
/// level and format flags. Unlike WavPack, where every block is self-describing, APE cannot be
/// decoded without it - the version alone selects between five different entropy coders and three
/// predictors.
/// </para>
/// </remarks>
internal sealed class ApeAudioSource : IElementaryAudioSource
{
    private readonly ApeDemuxer ape;

    /// <summary>
    /// Reused across packets, grown by the demuxer and never replaced, so a steady-state stream
    /// settles on one array. An APE frame is large - 294,912 blocks at v3.95 and later - so a
    /// fresh array per packet would be the worst kind of per-read allocation.
    /// </summary>
    private byte[] buffer = [];

    public ApeAudioSource(ApeDemuxer ape) => this.ape = ape;

    public string CodecId => "ape";

    public int SampleRate => ape.SampleRate;

    public int ChannelCount => ape.Channels;

    public int BitsPerCodedSample => ape.BitsPerCodedSample;

    /// <summary>Version, compression level and format flags. The decoder refuses without it.</summary>
    public byte[]? CodecPrivate => ape.Extradata;

    public bool DeclaresSamples => true;

    public TimeSpan Duration => ape.SampleRate > 0 && ape.Duration > 0
        ? TimeSpan.FromSeconds(ape.Duration / (double)ape.SampleRate)
        : TimeSpan.Zero;

    /// <summary>From the first frame, past the seek table and the stored WAV header.</summary>
    public (long Start, long End) AudioRegion(long start, long end) => (ape.FirstFramePosition, end);

    /// <summary>The seek table says where every frame begins; the last must be in the file.</summary>
    public bool IsCutShort(long start, long end, long fileLength) => ape.LastFramePosition >= fileLength;

    public bool PacketsCanBeSkipped => true;

    public bool TrySeek(long targetTicks) => ape.SampleRate > 0
        && ape.Seek(targetTicks * ape.SampleRate / TimeSpan.TicksPerSecond, out _);

    public DemuxerPacket? ReadFrame()
    {
        if (!ape.ReadPacket(ref buffer, out int size, out long pts, out int duration))
            return null;

        long ptsTicks = ape.SampleRate > 0
            ? pts * TimeSpan.TicksPerSecond / ape.SampleRate
            : 0;
        long durationTicks = ape.SampleRate > 0
            ? duration * TimeSpan.TicksPerSecond / ape.SampleRate
            : 0;

        // Every APE frame restarts the range coder, the predictors and the filters, so each one
        // is independently decodable and every packet is a keyframe.
        return new DemuxerPacket(
            0, ptsTicks, ptsTicks, durationTicks, true, buffer.AsMemory(0, size));
    }

    public void Dispose() { }
}

/// <summary>
/// Musepack SV7 frames from <see cref="MpcDemuxer"/>.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="CodecPrivate"/> is the sixteen bytes of extradata and is <b>not</b> optional: it
/// carries the band count and the mid-side flag, and the decoder refuses without it. There is no
/// in-band configuration to fall back on.
/// </para>
/// <para>
/// Every packet is marked a keyframe, which is true of where the stream can be <i>started</i>
/// from and not of what a packet decodes to on its own: SV7 scale factors are delta coded against
/// the previous frame and the filterbank carries sixteen blocks of history, so the decoder
/// discards thirty-two frames after a seek rather than emitting wrong ones. The seekability
/// belongs here; the history belongs to the decoder.
/// </para>
/// </remarks>
internal sealed class MpcAudioSource : IElementaryAudioSource
{
    private readonly MpcDemuxer mpc;

    /// <summary>
    /// Reused across packets and grown by the demuxer, never replaced, so a steady-state stream
    /// settles on one array rather than allocating per read.
    /// </summary>
    private byte[] buffer = [];

    public MpcAudioSource(MpcDemuxer mpc) => this.mpc = mpc;

    public string CodecId => mpc.CodecId;

    public int SampleRate => mpc.SampleRate;

    public int ChannelCount => mpc.Channels;

    public int BitsPerCodedSample => mpc.BitsPerCodedSample;

    public byte[]? CodecPrivate => mpc.Extradata;

    public bool DeclaresSamples => true;

    public TimeSpan Duration => mpc.SampleRate > 0 && mpc.Duration > 0
        ? TimeSpan.FromSeconds(mpc.Duration / (double)mpc.SampleRate)
        : TimeSpan.Zero;

    public DemuxerPacket? ReadFrame()
    {
        if (!mpc.ReadPacket(ref buffer, out int size, out long pts, out int duration))
            return null;

        long ptsTicks = mpc.SampleRate > 0
            ? pts * TimeSpan.TicksPerSecond / mpc.SampleRate
            : 0;
        long durationTicks = mpc.SampleRate > 0
            ? duration * TimeSpan.TicksPerSecond / mpc.SampleRate
            : 0;

        return new DemuxerPacket(
            0, ptsTicks, ptsTicks, durationTicks, true, buffer.AsMemory(0, size));
    }

    public void Dispose() { }
}

/// <summary>
/// Musepack SV8 frames from <see cref="Mpc8Demuxer"/>.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="CodecPrivate"/> is two bytes and is not optional: it carries the rate index, the
/// band count, the channel count and how many frames a packet holds. Unlike SV7 it is read
/// MSB-first without a byte swap.
/// </para>
/// <para>
/// Each packet is a keyframe and here that is literally true, not an approximation of where the
/// stream can be started: SV8 resets its coefficients and scale-factor flags on the first frame
/// of every packet, which is what makes a packet boundary a valid seek point at all.
/// </para>
/// </remarks>
internal sealed class Mpc8AudioSource : IElementaryAudioSource
{
    private readonly Mpc8Demuxer mpc8;

    /// <summary>Reused across packets and grown by the demuxer, never replaced.</summary>
    private byte[] buffer = [];

    public Mpc8AudioSource(Mpc8Demuxer mpc8) => this.mpc8 = mpc8;

    public string CodecId => mpc8.CodecId;

    public int SampleRate => mpc8.SampleRate;

    public int ChannelCount => mpc8.Channels;

    public int BitsPerCodedSample => mpc8.BitsPerCodedSample;

    public byte[]? CodecPrivate => mpc8.Extradata;

    public bool DeclaresSamples => true;

    public TimeSpan Duration => mpc8.SampleRate > 0 && mpc8.Duration > 0
        ? TimeSpan.FromSeconds(mpc8.Duration / (double)mpc8.SampleRate)
        : TimeSpan.Zero;

    public DemuxerPacket? ReadFrame()
    {
        if (!mpc8.ReadPacket(ref buffer, out int size, out long pts, out int duration))
            return null;

        long ptsTicks = mpc8.SampleRate > 0
            ? pts * TimeSpan.TicksPerSecond / mpc8.SampleRate
            : 0;
        long durationTicks = mpc8.SampleRate > 0
            ? duration * TimeSpan.TicksPerSecond / mpc8.SampleRate
            : 0;

        return new DemuxerPacket(
            0, ptsTicks, ptsTicks, durationTicks, true, buffer.AsMemory(0, size));
    }

    public void Dispose() { }
}

/// <summary>
/// DSD frames from <see cref="DsfDemuxer"/>.
/// </summary>
/// <remarks>
/// <para>
/// A DSD packet is undifferentiated bits - nothing in it states a rate, a channel count or a bit
/// order - so all three come from the container and reach the decoder through
/// <c>ConfigureAudio</c>. <see cref="CodecPrivate"/> is null because there genuinely is none:
/// unlike APE, where the version selects between five entropy coders, DSD's only variable is the
/// bit order, and the demuxer encodes that in the codec id it reports.
/// </para>
/// <para>
/// The sample rate here is already the OUTPUT rate: the DSF header states a DSD bit rate and the
/// demuxer divides it by eight, because one byte of the stream is eight 1-bit samples and the
/// decoder's filter downsamples by exactly that factor as it converts.
/// </para>
/// </remarks>
internal sealed class DsfAudioSource : IElementaryAudioSource
{
    private readonly DsfDemuxer dsf;

    /// <summary>
    /// Reused across packets, grown by the demuxer and never replaced. A DSD packet is one block
    /// alignment - 8,192 bytes on the files here - and a 300-second DSD64 stream is 25,799 of
    /// them, so a fresh array per packet would be 25,799 allocations for one track.
    /// </summary>
    private byte[] buffer = [];

    public DsfAudioSource(DsfDemuxer dsf) => this.dsf = dsf;

    /// <summary>Either <c>dsd_lsbf_planar</c> or <c>dsd_msbf_planar</c>, from the header.</summary>
    public string CodecId => dsf.CodecId;

    public int SampleRate => dsf.SampleRate;

    public int ChannelCount => dsf.Channels;

    /// <summary>Not meaningful: DSD is one bit per sample.</summary>
    public int BitsPerCodedSample => 1;

    /// <summary>None. The bit order is carried by the codec id instead.</summary>
    public byte[]? CodecPrivate => null;

    /// <summary>The data chunk. The ID3v2 tag is behind it, where no other format has one.</summary>
    public (long Start, long End) AudioRegion(long start, long end) => dsf.DataRegion;

    public TimeSpan Duration => dsf.SampleRate > 0 && dsf.Duration > 0
        ? TimeSpan.FromSeconds(dsf.Duration / (double)dsf.SampleRate)
        : TimeSpan.Zero;

    public bool PacketsCanBeSkipped => true;

    public DemuxerPacket? ReadFrame()
    {
        if (!dsf.ReadPacket(ref buffer, out int size, out long pts, out int duration))
            return null;

        long ptsTicks = dsf.SampleRate > 0
            ? pts * TimeSpan.TicksPerSecond / dsf.SampleRate
            : 0;
        long durationTicks = dsf.SampleRate > 0
            ? duration * TimeSpan.TicksPerSecond / dsf.SampleRate
            : 0;

        // Every packet is independently decodable in the sense that matters for seeking - there
        // is no entropy state - but the filter carries 96 taps of history, so a seek still wants
        // a Flush. The decoder provides one.
        return new DemuxerPacket(
            0, ptsTicks, ptsTicks, durationTicks, true, buffer.AsMemory(0, size));
    }

    public void Dispose() { }
}
