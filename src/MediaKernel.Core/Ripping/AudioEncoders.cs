// MediaKernel - Audio Encoders for Ripping
// FLAC, ALAC, MP3, AAC, Opus, Vorbis encoders

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using MediaKernel.Core.Codecs.Audio.Alac;
using MediaKernel.Core.Codecs.Audio.Flac;
using MediaKernel.Core.Codecs.MP3.Encoder;
using System.Buffers.Binary;
using MediaKernel.Core.Codecs.AAC.Encoder;
using MediaKernel.Core.Codecs.Opus;
using MediaKernel.Core.Muxers;

namespace MediaKernel.Core.Ripping;

/// <summary>
/// Base interface for audio encoders.
/// </summary>
/// <remarks>
/// <para>
/// <b><see cref="FinalizeAsync"/> is the only signal that an encode FINISHED.</b>
/// <see cref="IAsyncDisposable.DisposeAsync"/> releases the encoder's resources and writes
/// nothing: it does not finalize, and it neither writes to nor closes the <see cref="Stream"/>
/// it was handed. The caller opened that stream and the caller disposes it.
/// An encode that is disposed without <see cref="FinalizeAsync"/> is <b>output to discard</b>.
/// </para>
/// <para>
/// This cannot be decided inside the library. Only the caller knows what it still intended to
/// send, so only the caller can tell an encode that finished from one that was cancelled or
/// thrown out; and the encoder does not own the stream it was given, so it cannot tell a
/// temporary file it may destroy from the caller's only copy of something.
/// </para>
/// <para>
/// <b>What an abandoned encode actually leaves behind differs by format and is not a property
/// to lean on.</b> ALAC, AAC and Opus leave something no player will open, because the trailer
/// a reader needs - an MP4 <c>moov</c>, an Ogg end-of-stream page - is written by
/// <see cref="FinalizeAsync"/>. WAV, FLAC and MP3 leave a <i>playable</i> file holding whatever
/// was fed before the abandonment, with nothing in it saying it is short. The
/// <c>encode-abandoned</c> gate measures all six against a recorded table.
/// </para>
/// <para>
/// <b>The caller pattern.</b> Encode to a temporary path, set a success flag as the last
/// statement after <see cref="FinalizeAsync"/> returns, discard the temporary in a
/// <c>finally</c> when the flag is false, and rename onto the destination only on success:
/// </para>
/// <code>
/// string temp = destination + ".partial";
/// bool succeeded = false;
///
/// try
/// {
///     await using (FileStream output = File.Create(temp))
///     await using (IAudioEncoder encoder = AudioEncoderFactory.Create(format))
///     {
///         await encoder.InitializeAsync(output, settings, ct);
///         await encoder.EncodeSamplesAsync(pcm, ct);
///         await encoder.FinalizeAsync(ct);
///     }
///
///     File.Move(temp, destination, overwrite: true);
///     succeeded = true;              // last statement: nothing after it can throw
/// }
/// finally
/// {
///     if (!succeeded)
///     {
///         try { File.Delete(temp); }
///         catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
///     }
/// }
/// </code>
/// <para>
/// The flag is read in the <c>finally</c> so that an early <c>return</c> is covered as well as an
/// exception or a cancellation; a <c>catch</c> would miss it. The <c>using</c> blocks sit
/// <i>inside</i> the <c>try</c> so that the stream is closed by the time the cleanup runs: put
/// the <c>try</c>/<c>finally</c> inside them instead and the delete meets a file that is still
/// open. The delete is guarded because a scanner can hold the temporary, and an exception from
/// the <c>finally</c> would replace the one that says why the encode failed.
/// </para>
/// <para>
/// <b>Do not call <see cref="FinalizeAsync"/> from the <c>finally</c> itself.</b> That is the
/// obvious-looking shape and it is the wrong one: it runs on the failure path too, writes the
/// trailer onto a partial encode, and produces a well-formed file holding 40% of the track -
/// which is a worse outcome than either no file or a broken one, because nothing distinguishes
/// it from a good one.
/// </para>
/// </remarks>
public interface IAudioEncoder : IAsyncDisposable
{
    /// <summary>Encoder name.</summary>
    string Name { get; }
    
    /// <summary>File extension (without dot).</summary>
    string Extension { get; }
    
    /// <summary>Whether this is a lossless encoder.</summary>
    bool IsLossless { get; }
    
    /// <summary>Initialize the encoder with output stream.</summary>
    Task InitializeAsync(Stream output, AudioEncoderSettings settings, 
        CancellationToken cancellationToken = default);
    
    /// <summary>Encode audio samples.</summary>
    Task EncodeSamplesAsync(ReadOnlyMemory<byte> samples, CancellationToken cancellationToken = default);
    
    /// <summary>
    /// Finalize the encoding and write trailer. This is the only signal that the encode
    /// finished; see the remarks on <see cref="IAudioEncoder"/> for what happens when it is
    /// not called, and for the caller pattern that discards an abandoned encode.
    /// </summary>
    Task FinalizeAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Audio encoder settings.
/// </summary>
public sealed class AudioEncoderSettings
{
    public int SampleRate { get; init; } = 44100;
    public int Channels { get; init; } = 2;

    /// <summary>
    /// How the samples handed over are stored: 16, 24, or 32 for floating point from -1 to 1. FLAC
    /// and ALAC take 16 and 24, MP3, AAC and Opus 16 and 32, WAV all three.
    /// </summary>
    public int BitsPerSample { get; init; } = 16;
    
    // Lossy encoder settings
    public int Bitrate { get; init; } = 320; // kbps for lossy
    public EncoderQuality Quality { get; init; } = EncoderQuality.High;
    public bool UseVbr { get; init; } = true;
    
    // FLAC settings
    public int FlacCompressionLevel { get; init; } = 5; // 0-8

    /// <summary>
    /// Whether an MP3 begins with the frame that states its length, what to leave out at either
    /// end, and a table for seeking. Needs an output that can be gone back into; without it a song
    /// plays with a gap before and after.
    /// </summary>
    public bool Mp3InfoFrame { get; init; } = true;

    // Metadata
    public AudioMetadata? Metadata { get; init; }

    /// <summary>
    /// An MP4 <c>udta</c> payload to carry onto the output verbatim, in place of building one
    /// from <see cref="Metadata"/>. Honoured by the ALAC and AAC encoders; ignored elsewhere.
    /// </summary>
    /// <remarks>
    /// Format-specific on purpose, and named for the box it is. <see cref="AudioMetadata"/> is a
    /// model of the fields this tree understands, so rebuilding tags from it keeps those and
    /// loses every other atom the file carried. A caller that already holds the original's box —
    /// a leveller re-encoding the same audio, for one — hands it over instead and loses nothing.
    /// See <c>Mp4AudioTrack.VerbatimUdta</c> for what was measured in the user's own library.
    /// </remarks>
    public byte[]? VerbatimMp4Udta { get; init; }

    /// <summary>
    /// The Ogg logical bitstream serial number to write, or null for a random one. Honoured by the
    /// Opus encoder; ignored elsewhere.
    /// </summary>
    /// <remarks>
    /// RANDOM IS THE RIGHT DEFAULT AND REPRODUCIBLE IS SOMETIMES NECESSARY. The serial identifies a
    /// logical bitstream inside a physical one, and it is random by convention so that two streams
    /// multiplexed together cannot collide - nothing here knows what a caller will mux its output
    /// with, so nothing here may quietly pick a constant. But it is also the ONLY part of the Opus
    /// output that is not a function of the input - the vendor string is a fixed literal and
    /// OpusHead comes from the encoder's own extradata - so encoding the same PCM twice differs in
    /// those four bytes and nowhere else. A caller generating fixtures, which needs the same seed
    /// to produce the same bytes, states the number and gets exactly that.
    /// </remarks>
    public uint? OggSerialNumber { get; init; }
}

/// <summary>
/// Encoder quality preset.
/// </summary>
public enum EncoderQuality
{
    Low,      // Fast encoding, smaller file
    Medium,
    High,     // Best quality/speed balance
    Maximum   // Slowest, best quality
}

/// <summary>
/// Audio metadata for embedding in encoded files.
/// </summary>
public sealed class AudioMetadata
{
    public string? Title { get; init; }
    public string? Artist { get; init; }
    public string? Album { get; init; }
    public string? AlbumArtist { get; init; }
    public int? TrackNumber { get; init; }
    public int? TrackCount { get; init; }
    public int? DiscNumber { get; init; }
    public int? DiscCount { get; init; }
    public int? Year { get; init; }
    public string? Genre { get; init; }
    public string? Comment { get; init; }
    public string? Composer { get; init; }
    public byte[]? CoverArt { get; init; }
    public string? CoverArtMimeType { get; init; }
    
    // ReplayGain
    public double? TrackGain { get; init; } // dB
    public double? TrackPeak { get; init; }
    public double? AlbumGain { get; init; } // dB
    public double? AlbumPeak { get; init; }
}

// ============================================================================
// FLAC Encoder
// ============================================================================

/// <summary>
/// FLAC (Free Lossless Audio Codec) encoder.
/// </summary>
/// <remarks>
/// The encoder itself is <see cref="FlacEnc"/>, a translation of FFmpeg's <c>flacenc.c</c> that
/// the <c>flacenc</c> gate holds byte-identical to <c>ffmpeg -c:a flac</c> over 42 cases -
/// every compression level, 16-, 24- and 32-bit input, every stereo mode - and round-trips
/// back through ffmpeg's decoder unchanged. This class is the thin part: it writes the metadata
/// blocks, splits the caller's interleaved bytes into blocks of the encoder's frame size, and
/// rewrites STREAMINFO at the end with the real frame sizes and MD5.
///
/// Until 2026-10-19 this class wrote verbatim subframes, left STREAMINFO's sizes and MD5 at
/// zero, and threw from <c>InitializeAsync</c> rather than produce a file nobody had compared
/// against anything.
/// </remarks>
public sealed class FlacEncoder : IAudioEncoder
{
    private Stream? output;
    private AudioEncoderSettings settings = new();
    private FlacEnc? encoder;
    private long streamInfoPosition = -1;

    // Interleaved input, buffered until a whole block of FrameSize samples is available.
    private byte[]? pending;
    private int pendingBytes;
    private short[]? block16;
    private int[]? block32;
    private byte[]? packet;

    private bool initialized;
    private bool finalized;

    public string Name => "FLAC";
    public string Extension => "flac";
    public bool IsLossless => true;

    public async Task InitializeAsync(Stream output, AudioEncoderSettings settings,
        CancellationToken cancellationToken = default)
    {
        if (settings.BitsPerSample != 16 && settings.BitsPerSample != 24)
        {
            throw new NotSupportedException(
                $"FLAC input must be 16- or 24-bit; got {settings.BitsPerSample}.");
        }

        this.output = output;
        this.settings = settings;

        encoder = new FlacEnc(new FlacCompressionOptions
        {
            CompressionLevel = Math.Clamp(settings.FlacCompressionLevel, 0, 12),
        });
        if (settings.BitsPerSample == 16)
            encoder.Init(settings.SampleRate, settings.Channels, FlacSampleFormat.S16);
        else
            encoder.Init(settings.SampleRate, settings.Channels, FlacSampleFormat.S32, 24);

        int bytesPerFrame = settings.Channels * (settings.BitsPerSample / 8);
        pending = new byte[encoder.FrameSize * bytesPerFrame];
        pendingBytes = 0;
        if (settings.BitsPerSample == 16)
            block16 = new short[encoder.FrameSize * settings.Channels];
        else
            block32 = new int[encoder.FrameSize * settings.Channels];
        packet = new byte[encoder.MaxFramesize + 64];

        await output.WriteAsync("fLaC"u8.ToArray(), cancellationToken);

        // STREAMINFO is written twice: a placeholder now, and the real thing from the encoder
        // once the stream is complete, which is where the MD5 and the frame sizes come from.
        bool haveComment = settings.Metadata != null;
        bool havePicture = settings.Metadata?.CoverArt != null;

        streamInfoPosition = output.Position;
        var header = new byte[4];
        header[0] = (byte)(haveComment || havePicture ? 0x00 : 0x80);
        header[1] = 0;
        header[2] = 0;
        header[3] = 34;
        await output.WriteAsync(header, cancellationToken);
        await output.WriteAsync(encoder.Extradata, cancellationToken);

        if (haveComment)
            await WriteVorbisCommentBlockAsync(settings.Metadata!, !havePicture, cancellationToken);
        if (havePicture)
        {
            await WritePictureBlockAsync(settings.Metadata!.CoverArt!,
                settings.Metadata.CoverArtMimeType, cancellationToken);
        }

        initialized = true;
    }

    private async Task WriteVorbisCommentBlockAsync(AudioMetadata meta, bool isLast,
        CancellationToken cancellationToken)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, true);

        // Vendor string, then the comments; both counts are little-endian, which is the one
        // place a FLAC file is not big-endian.
        byte[] vendor = Encoding.UTF8.GetBytes("MediaKernel FLAC Encoder");
        writer.Write((uint)vendor.Length);
        writer.Write(vendor);

        var comments = new List<string>();

        if (!string.IsNullOrEmpty(meta.Title))
            comments.Add($"TITLE={meta.Title}");
        if (!string.IsNullOrEmpty(meta.Artist))
            comments.Add($"ARTIST={meta.Artist}");
        if (!string.IsNullOrEmpty(meta.Album))
            comments.Add($"ALBUM={meta.Album}");
        if (!string.IsNullOrEmpty(meta.AlbumArtist))
            comments.Add($"ALBUMARTIST={meta.AlbumArtist}");
        if (meta.TrackNumber.HasValue)
            comments.Add($"TRACKNUMBER={meta.TrackNumber}");
        if (meta.TrackCount.HasValue)
            comments.Add($"TRACKTOTAL={meta.TrackCount}");
        if (meta.DiscNumber.HasValue)
            comments.Add($"DISCNUMBER={meta.DiscNumber}");
        if (meta.Year.HasValue)
            comments.Add($"DATE={meta.Year}");
        if (!string.IsNullOrEmpty(meta.Genre))
            comments.Add($"GENRE={meta.Genre}");
        if (!string.IsNullOrEmpty(meta.Comment))
            comments.Add($"COMMENT={meta.Comment}");

        if (meta.TrackGain.HasValue)
            comments.Add($"REPLAYGAIN_TRACK_GAIN={meta.TrackGain:F2} dB");
        if (meta.TrackPeak.HasValue)
            comments.Add($"REPLAYGAIN_TRACK_PEAK={meta.TrackPeak:F6}");
        if (meta.AlbumGain.HasValue)
            comments.Add($"REPLAYGAIN_ALBUM_GAIN={meta.AlbumGain:F2} dB");
        if (meta.AlbumPeak.HasValue)
            comments.Add($"REPLAYGAIN_ALBUM_PEAK={meta.AlbumPeak:F6}");

        writer.Write((uint)comments.Count);

        foreach (string comment in comments)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(comment);
            writer.Write((uint)bytes.Length);
            writer.Write(bytes);
        }

        byte[] commentData = ms.ToArray();

        byte[] header = new byte[4];
        header[0] = (byte)(isLast ? 0x84 : 0x04);   // VORBIS_COMMENT
        header[1] = (byte)(commentData.Length >> 16);
        header[2] = (byte)(commentData.Length >> 8);
        header[3] = (byte)commentData.Length;

        await output!.WriteAsync(header, cancellationToken);
        await output.WriteAsync(commentData, cancellationToken);
    }

    private async Task WritePictureBlockAsync(byte[] pictureData, string? mimeType,
        CancellationToken cancellationToken)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);

        WriteUInt32BE(ms, 3);                        // picture type: front cover

        string mime = mimeType ?? "image/jpeg";
        WriteUInt32BE(ms, (uint)mime.Length);
        writer.Write(Encoding.ASCII.GetBytes(mime));

        WriteUInt32BE(ms, 0);                        // description
        WriteUInt32BE(ms, 0);                        // width
        WriteUInt32BE(ms, 0);                        // height
        WriteUInt32BE(ms, 0);                        // colour depth
        WriteUInt32BE(ms, 0);                        // indexed colours

        WriteUInt32BE(ms, (uint)pictureData.Length);
        writer.Write(pictureData);

        byte[] blockData = ms.ToArray();

        byte[] header = new byte[4];
        header[0] = 0x86;                            // last block, PICTURE
        header[1] = (byte)(blockData.Length >> 16);
        header[2] = (byte)(blockData.Length >> 8);
        header[3] = (byte)blockData.Length;

        await output!.WriteAsync(header, cancellationToken);
        await output.WriteAsync(blockData, cancellationToken);
    }

    public async Task EncodeSamplesAsync(ReadOnlyMemory<byte> samples,
        CancellationToken cancellationToken = default)
    {
        if (!initialized || finalized || output == null || encoder == null || pending == null)
            throw new InvalidOperationException("The FLAC encoder is not initialised.");

        int offset = 0;
        while (offset < samples.Length)
        {
            int toCopy = Math.Min(samples.Length - offset, pending.Length - pendingBytes);
            samples.Slice(offset, toCopy).CopyTo(pending.AsMemory(pendingBytes));
            pendingBytes += toCopy;
            offset += toCopy;

            if (pendingBytes == pending.Length)
            {
                await EncodeBufferedAsync(encoder.FrameSize, cancellationToken);
                pendingBytes = 0;
            }
        }
    }

    /// <summary>Encodes the first <paramref name="sampleCount"/> frames of the pending buffer.</summary>
    private async Task EncodeBufferedAsync(int sampleCount, CancellationToken cancellationToken)
    {
        int values = sampleCount * settings.Channels;
        int bytes;

        if (settings.BitsPerSample == 16)
        {
            for (int i = 0; i < values; i++)
                block16![i] = (short)(pending![2 * i] | (pending[2 * i + 1] << 8));
            bytes = encoder!.EncodeFrame(block16.AsSpan(0, values), sampleCount, packet!);
        }
        else
        {
            // 24-bit little-endian in, left-aligned in 32 bits out, which is what libavcodec
            // hands flacenc and what the encoder's S32 path expects.
            for (int i = 0; i < values; i++)
            {
                block32![i] = (pending![3 * i] << 8) | (pending[3 * i + 1] << 16)
                            | (pending[3 * i + 2] << 24);
            }
            bytes = encoder!.EncodeFrame(block32.AsSpan(0, values), sampleCount, packet!);
        }

        await output!.WriteAsync(packet.AsMemory(0, bytes), cancellationToken);
    }

    public async Task FinalizeAsync(CancellationToken cancellationToken = default)
    {
        if (!initialized || finalized || output == null || encoder == null) return;

        int bytesPerFrame = settings.Channels * (settings.BitsPerSample / 8);
        int remaining = pendingBytes / bytesPerFrame;
        if (remaining > 0)
            await EncodeBufferedAsync(remaining, cancellationToken);
        pendingBytes = 0;

        encoder.Finish();

        // STREAMINFO is only right once the stream is complete: it carries the total sample
        // count, the smallest and largest frame actually written, and the MD5 of the input.
        if (output.CanSeek && streamInfoPosition >= 0)
        {
            long resume = output.Position;
            output.Position = streamInfoPosition + 4;
            await output.WriteAsync(encoder.Extradata, cancellationToken);
            output.Position = resume;
        }

        encoder.Close();
        finalized = true;
    }

    private static void WriteUInt32BE(Stream s, uint value)
    {
        s.WriteByte((byte)(value >> 24));
        s.WriteByte((byte)(value >> 16));
        s.WriteByte((byte)(value >> 8));
        s.WriteByte((byte)value);
    }

    public ValueTask DisposeAsync()
    {
        encoder?.Close();
        return ValueTask.CompletedTask;
    }
}

// ============================================================================
// ALAC Encoder
// ============================================================================

/// <summary>
/// Apple Lossless (ALAC) encoder, writing a .m4a.
/// </summary>
/// <remarks>
/// The encoder itself is <see cref="AlacEnc"/>, a translation of FFmpeg's <c>alacenc.c</c> that
/// the <c>ripping-alac</c> gate holds byte-identical to <c>ffmpeg -c:a alac</c> - 16- and 24-bit,
/// mono through 5.1, every compression level, including the magic cookie. This class is the thin
/// part: it splits the caller's interleaved PCM into frames of the encoder's size, converts them
/// to the planar ints the encoder wants, and hands the packets to <see cref="Mp4AudioWriter"/>,
/// which is also new - an .m4a had nowhere to go before, which is why
/// <see cref="AudioEncoderFactory.Create"/> threw for <see cref="AudioFormat.Alac"/>.
/// </remarks>
public sealed class AlacEncoder : IAudioEncoder
{
    private AlacEnc? encoder;
    private Mp4AudioWriter? writer;
    private AudioEncoderSettings settings = new();

    // Interleaved input, buffered until a whole frame's worth is available.
    private byte[]? pending;
    private int pendingBytes;
    private int[][]? planes;

    private bool initialized;
    private bool finalized;

    public string Name => "ALAC";
    public string Extension => "m4a";
    public bool IsLossless => true;

    public async Task InitializeAsync(Stream output, AudioEncoderSettings settings,
        CancellationToken cancellationToken = default)
    {
        if (settings.BitsPerSample != 16 && settings.BitsPerSample != 24)
        {
            // ffmpeg's own encoder takes s16p or s32p and codes 16 or 24 bits; there is no
            // 20- or 32-bit arm to mirror.
            throw new NotSupportedException(
                $"ALAC input must be 16- or 24-bit; got {settings.BitsPerSample}.");
        }
        if (settings.Channels is < 1 or > 8)
        {
            throw new NotSupportedException(
                $"ALAC carries 1 to 8 channels; got {settings.Channels}.");
        }

        this.settings = settings;

        encoder = new AlacEnc(settings.Channels, settings.SampleRate,
                              is32BitInput: settings.BitsPerSample == 24,
                              new AlacEncoderOptions());

        writer = new Mp4AudioWriter(output, new Mp4AudioTrack
        {
            SampleEntryType = "alac",
            CodecConfiguration = encoder.Extradata,
            SampleRate = settings.SampleRate,
            Channels = settings.Channels,
            Tags = Mp4TagMapping.From(settings.Metadata),
            VerbatimUdta = settings.VerbatimMp4Udta,
        });
        await writer.StartAsync(cancellationToken);

        int bytesPerFrame = settings.Channels * (settings.BitsPerSample / 8);
        pending = new byte[encoder.FrameSize * bytesPerFrame];
        pendingBytes = 0;
        planes = new int[settings.Channels][];
        for (int ch = 0; ch < settings.Channels; ch++)
            planes[ch] = new int[encoder.FrameSize];

        initialized = true;
    }

    public async Task EncodeSamplesAsync(ReadOnlyMemory<byte> samples,
        CancellationToken cancellationToken = default)
    {
        if (!initialized || finalized || encoder == null || pending == null)
            throw new InvalidOperationException("The ALAC encoder is not initialised.");

        int offset = 0;
        while (offset < samples.Length)
        {
            int toCopy = Math.Min(samples.Length - offset, pending.Length - pendingBytes);
            samples.Slice(offset, toCopy).CopyTo(pending.AsMemory(pendingBytes));
            pendingBytes += toCopy;
            offset += toCopy;

            if (pendingBytes == pending.Length)
            {
                await EncodeBufferedAsync(encoder.FrameSize, cancellationToken);
                pendingBytes = 0;
            }
        }
    }

    /// <summary>Encodes the first <paramref name="sampleCount"/> frames of the pending buffer.</summary>
    private async Task EncodeBufferedAsync(int sampleCount, CancellationToken cancellationToken)
    {
        int channels = settings.Channels;
        int bytesPerSample = settings.BitsPerSample / 8;

        for (int i = 0; i < sampleCount; i++)
        {
            int at = i * channels * bytesPerSample;
            for (int ch = 0; ch < channels; ch++)
            {
                int p = at + ch * bytesPerSample;
                // 24-bit samples reach the encoder left-aligned in 32 bits, which is what
                // libavcodec hands alacenc for an s32p frame; it shifts them back down itself.
                planes![ch][i] = bytesPerSample == 2
                    ? (short)(pending![p] | (pending[p + 1] << 8))
                    : (pending![p] << 8) | (pending[p + 1] << 16) | (pending[p + 2] << 24);
            }
        }

        ReadOnlySpan<byte> packet = encoder!.EncodeFrame(planes!, sampleCount);
        await writer!.WriteSampleAsync(packet.ToArray(), sampleCount, cancellationToken);
    }

    public async Task FinalizeAsync(CancellationToken cancellationToken = default)
    {
        if (finalized) return;
        if (!initialized || encoder == null || writer == null)
            throw new InvalidOperationException("The ALAC encoder is not initialised.");

        int bytesPerFrame = settings.Channels * (settings.BitsPerSample / 8);
        if (pendingBytes > 0)
        {
            // A partial last frame is coded at its real length, which is what makes the file's
            // sample count equal the input's rather than rounded up to a frame boundary.
            await EncodeBufferedAsync(pendingBytes / bytesPerFrame, cancellationToken);
            pendingBytes = 0;
        }

        await writer.FinishAsync(cancellationToken);
        finalized = true;
    }

    public ValueTask DisposeAsync()
    {
        encoder?.Close();
        return ValueTask.CompletedTask;
    }
}

// ============================================================================
// MP3 Encoder (using LAME-style encoding)
// ============================================================================

/// <summary>
/// MP3 encoder using LAME algorithm principles.
/// </summary>
/// <remarks>
/// The encoder itself is <see cref="LameApi"/>, a
/// translation of lame-3.100 that the <c>mp3enc-bitexact</c> gate holds to byte equality with
/// ffmpeg's libmp3lame over 54 combinations of sample rate, bitrate and channel mode. This
/// class is the thin part: it writes the ID3v2 tag, splits the caller's interleaved PCM into
/// the planar channels LAME wants, and drives the buffer and flush calls.
///
/// Until 2026-10-17 this class wrote a correct frame header and filled the frame with zeros,
/// so it produced a well-formed, correctly tagged MP3 of exactly the right duration that
/// played silence. Nothing in Ripping was gated, which is why that survived.
/// </remarks>
public sealed class Mp3Encoder : IAudioEncoder
{
    private Stream? output;
    private AudioEncoderSettings settings = new();
    private bool initialized;
    private bool finalized;

    private LameGlobalFlags? gfp;
    private int channels = 2;
    private long encodedSamples;
    private short[]? left;
    private short[]? right;
    private float[]? leftFloat;
    private float[]? rightFloat;
    private byte[]? mp3Buffer;
    private readonly byte[] carry = new byte[8];
    private int carryLength;
    private Mp3InfoFrame? info;
    private long infoPosition;

    /// <summary>How many sample frames have gone into the encoder.</summary>
    public long EncodedSamples => encodedSamples;

    public string Name => "MP3 (LAME)";
    public string Extension => "mp3";
    public bool IsLossless => false;

    public async Task InitializeAsync(Stream output, AudioEncoderSettings settings,
        CancellationToken cancellationToken = default)
    {
        if (settings.BitsPerSample is not (16 or 32))
            throw new NotSupportedException(
                $"MP3 encoder: {settings.BitsPerSample}-bit input is not supported; LAME is "
              + "handed 16-bit PCM or floats.");
        if (settings.Channels is < 1 or > 2)
            throw new NotSupportedException(
                $"MP3 encoder: {settings.Channels} channels; MP3 carries one or two.");

        this.output = output;
        this.settings = settings;
        channels = settings.Channels;

        // Write ID3v2 header if metadata present
        if (settings.Metadata != null)
        {
            await WriteId3v2HeaderAsync(settings.Metadata, cancellationToken);
        }

        gfp = LameApi.LameInit()
            ?? throw new InvalidOperationException("MP3 encoder: lame_init failed.");

        LameSetGet.SetNumChannels(gfp, channels);
        LameSetGet.SetMode(gfp, channels > 1
            ? MpegMode.JointStereo
            : MpegMode.Mono);
        LameSetGet.SetInSamplerate(gfp, settings.SampleRate);
        LameSetGet.SetOutSamplerate(gfp, settings.SampleRate);
        LameSetGet.SetBrate(gfp, settings.Bitrate);

        // The Xing tag is the muxer's business, as it is in ffmpeg: see Mp3InfoFrame.
        LameSetGet.SetWriteVbrTag(gfp, 0);
        LameSetGet.SetDisableReservoir(gfp, 0);
        LameSetGet.SetCopyright(gfp, 0);
        LameSetGet.SetOriginal(gfp, 1);

        int rc = LameApi.LameInitParams(gfp);
        if (rc < 0)
            throw new InvalidOperationException(
                $"MP3 encoder: lame_init_params rejected {settings.SampleRate} Hz, "
              + $"{channels} channel(s) at {settings.Bitrate} kbps (returned {rc}).");

        int rate = LameSetGet.GetOutSamplerate(gfp);

        if (settings.Mp3InfoFrame && output.CanSeek
            && Muxers.Mp3InfoFrame.TryCreate(rate, channels, settings.Bitrate) is { } frame)
        {
            info = frame;
            infoPosition = output.Position;
            await output.WriteAsync(frame.Bytes, cancellationToken);
        }

        initialized = true;
    }
    
    private async Task WriteId3v2HeaderAsync(AudioMetadata meta, CancellationToken cancellationToken)
    {
        using var ms = new MemoryStream();
        
        // ID3v2.4 header
        ms.Write("ID3"u8);
        ms.WriteByte(4); // Version 2.4
        ms.WriteByte(0); // Revision
        ms.WriteByte(0); // Flags
        
        // Placeholder for size (syncsafe integer)
        long sizePos = ms.Position;
        ms.Write(new byte[4]);
        
        // Write frames
        void WriteTextFrame(string frameId, string? value)
        {
            if (string.IsNullOrEmpty(value)) return;
            
            byte[] text = Encoding.UTF8.GetBytes(value);
            ms.Write(Encoding.ASCII.GetBytes(frameId));
            
            // Size (syncsafe)
            int size = text.Length + 1; // +1 for encoding byte
            ms.WriteByte((byte)((size >> 21) & 0x7F));
            ms.WriteByte((byte)((size >> 14) & 0x7F));
            ms.WriteByte((byte)((size >> 7) & 0x7F));
            ms.WriteByte((byte)(size & 0x7F));
            
            ms.WriteByte(0); // Flags
            ms.WriteByte(0);
            
            ms.WriteByte(3); // UTF-8 encoding
            ms.Write(text);
        }
        
        WriteTextFrame("TIT2", meta.Title);
        WriteTextFrame("TPE1", meta.Artist);
        WriteTextFrame("TALB", meta.Album);
        WriteTextFrame("TPE2", meta.AlbumArtist);
        WriteTextFrame("TCON", meta.Genre);
        
        if (meta.TrackNumber.HasValue)
        {
            string track = meta.TrackCount.HasValue 
                ? $"{meta.TrackNumber}/{meta.TrackCount}"
                : meta.TrackNumber.ToString()!;
            WriteTextFrame("TRCK", track);
        }
        
        if (meta.Year.HasValue)
            WriteTextFrame("TYER", meta.Year.ToString());
        
        // Write cover art (APIC frame)
        if (meta.CoverArt != null)
        {
            ms.Write("APIC"u8);
            
            string mime = meta.CoverArtMimeType ?? "image/jpeg";
            byte[] mimeBytes = Encoding.ASCII.GetBytes(mime);
            int apicSize = 1 + mimeBytes.Length + 1 + 1 + 1 + meta.CoverArt.Length;
            
            ms.WriteByte((byte)((apicSize >> 21) & 0x7F));
            ms.WriteByte((byte)((apicSize >> 14) & 0x7F));
            ms.WriteByte((byte)((apicSize >> 7) & 0x7F));
            ms.WriteByte((byte)(apicSize & 0x7F));
            
            ms.WriteByte(0); // Flags
            ms.WriteByte(0);
            
            ms.WriteByte(0); // Text encoding (ISO-8859-1)
            ms.Write(mimeBytes);
            ms.WriteByte(0); // Null terminator
            ms.WriteByte(3); // Picture type (front cover)
            ms.WriteByte(0); // Empty description
            ms.Write(meta.CoverArt);
        }
        
        // Update size
        long tagSize = ms.Position - 10;
        ms.Position = sizePos;
        ms.WriteByte((byte)((tagSize >> 21) & 0x7F));
        ms.WriteByte((byte)((tagSize >> 14) & 0x7F));
        ms.WriteByte((byte)((tagSize >> 7) & 0x7F));
        ms.WriteByte((byte)(tagSize & 0x7F));
        
        await output!.WriteAsync(ms.ToArray(), cancellationToken);
    }
    
    /// <summary>
    /// Encodes interleaved 16-bit PCM through the ported LAME.
    /// </summary>
    /// <remarks>
    /// The caller hands over interleaved bytes; LAME wants planar <c>short</c> per channel,
    /// so they are split here. Whole samples only: a trailing partial sample is kept and
    /// prepended to the next call, because splitting one across two calls would shift every
    /// sample after it by a byte.
    /// </remarks>
    public async Task EncodeSamplesAsync(ReadOnlyMemory<byte> samples,
        CancellationToken cancellationToken = default)
    {
        if (!initialized || output is null || gfp is null)
            throw new InvalidOperationException(
                "MP3 encoder: EncodeSamplesAsync before InitializeAsync.");
        if (finalized)
            throw new InvalidOperationException(
                "MP3 encoder: EncodeSamplesAsync after FinalizeAsync.");

        ReadOnlyMemory<byte> input = samples;
        int bytesPerFrame = settings.BitsPerSample / 8 * channels;

        if (carryLength > 0)
        {
            int wanted = Math.Min(bytesPerFrame - carryLength, input.Length);
            input.Span[..wanted].CopyTo(carry.AsSpan(carryLength));
            carryLength += wanted;
            input = input[wanted..];
            if (carryLength < bytesPerFrame) return;
            await EncodeInterleavedAsync(carry.AsMemory(0, bytesPerFrame), cancellationToken);
            carryLength = 0;
        }

        int whole = input.Length / bytesPerFrame * bytesPerFrame;
        if (whole > 0)
            await EncodeInterleavedAsync(input[..whole], cancellationToken);

        int rest = input.Length - whole;
        if (rest > 0)
        {
            input.Span[whole..].CopyTo(carry);
            carryLength = rest;
        }
    }

    private async Task EncodeInterleavedAsync(
        ReadOnlyMemory<byte> interleavedMemory, CancellationToken cancellationToken)
    {
        bool floats = settings.BitsPerSample == 32;
        int count = interleavedMemory.Length / (settings.BitsPerSample / 8 * channels);
        if (count == 0) return;

        if (floats && (leftFloat == null || leftFloat.Length < count))
        {
            leftFloat = new float[count];
            rightFloat = new float[count];
        }
        else if (!floats && (left == null || left.Length < count))
        {
            left = new short[count];
            right = new short[count];
        }

        // LAME's own worst case: 1.25 bytes a sample plus 7200 for the reservoir and tags.
        int needed = 1 + (int)(1.25 * count) + 7200;
        if (mp3Buffer == null || mp3Buffer.Length < needed) mp3Buffer = new byte[needed];

        int written = Deinterleave(interleavedMemory.Span, count);

        if (written < 0)
            throw new InvalidOperationException(
                $"MP3 encoder: lame_encode_buffer returned {written}.");

        if (written > 0)
        {
            info?.Add(mp3Buffer.AsSpan(0, written));
            await output!.WriteAsync(mp3Buffer.AsMemory(0, written), cancellationToken);
        }

        encodedSamples += count;
    }

    /// <summary>Splits interleaved PCM into planar channels and encodes one buffer.</summary>
    /// <remarks>
    /// Separated from the async method only because a <c>Span</c> cannot cross an await.
    /// </remarks>
    private int Deinterleave(ReadOnlySpan<byte> interleaved, int count)
    {
        if (settings.BitsPerSample == 32)
        {
            ReadOnlySpan<float> samples = MemoryMarshal.Cast<byte, float>(interleaved);
            for (int i = 0; i < count; i++)
            {
                leftFloat![i] = samples[i * channels] * 32768f;
                if (channels == 2)
                    rightFloat![i] = samples[(i * 2) + 1] * 32768f;
            }

            return LameApi.LameEncodeBufferFloat(
                gfp!, leftFloat.AsSpan(0, count),
                channels == 2 ? rightFloat!.AsSpan(0, count) : default,
                count, mp3Buffer!, mp3Buffer!.Length);
        }

        for (int i = 0; i < count; i++)
        {
            int o = i * 2 * channels;
            left![i] = (short)(interleaved[o] | (interleaved[o + 1] << 8));
            if (channels == 2)
                right![i] = (short)(interleaved[o + 2] | (interleaved[o + 3] << 8));
        }

        return LameApi.LameEncodeBuffer(
            gfp!, left.AsSpan(0, count),
            channels == 2 ? right!.AsSpan(0, count) : default,
            count, mp3Buffer!, mp3Buffer!.Length);
    }

    public async Task FinalizeAsync(CancellationToken cancellationToken = default)
    {
        if (finalized) return;
        if (!initialized || gfp is null || output is null)
            throw new InvalidOperationException(
                "MP3 encoder: FinalizeAsync before InitializeAsync.");
        finalized = true;

        // A partial sample at the end cannot be encoded and would corrupt the channel
        // interleaving if it were; it is dropped, which costs at most one sample frame.
        carryLength = 0;

        mp3Buffer ??= new byte[7200];
        int written = LameApi.LameEncodeFlush(gfp, mp3Buffer, mp3Buffer.Length);
        if (written < 0)
            throw new InvalidOperationException(
                $"MP3 encoder: lame_encode_flush returned {written}.");
        if (written > 0)
        {
            info?.Add(mp3Buffer.AsSpan(0, written));
            await output.WriteAsync(mp3Buffer.AsMemory(0, written), cancellationToken);
        }

        if (info is not null)
        {
            // Counted at the rate that came out, should LAME have changed it.
            long samples = (long)Math.Round(encodedSamples * (double)LameSetGet.GetOutSamplerate(gfp) / settings.SampleRate);
            info.Finish(LameSetGet.GetEncoderDelay(gfp), samples);

            long end = output.Position;
            output.Position = infoPosition;
            await output.WriteAsync(info.Bytes, cancellationToken);
            output.Position = end;
        }

        LameApi.LameClose(gfp);
        gfp = null;
    }

    public ValueTask DisposeAsync()
    {
        if (gfp != null)
        {
            LameApi.LameClose(gfp);
            gfp = null;
        }
        return ValueTask.CompletedTask;
    }
}

// ============================================================================
// Opus Encoder
// ============================================================================

/// <summary>
/// Opus into an Ogg <c>.opus</c> file, through the port of FFmpeg's own encoder.
/// </summary>
/// <remarks>
/// <para>
/// <b>This was a stub that wrote OpusHead, OpusTags and then a hundred zero bytes per frame.</b>
/// It refused to run rather than produce a file with the right length, the right headers and the
/// right tags and no audio in it, because such a file is indistinguishable from a good one until
/// somebody listens - which is exactly how the MP3 stub survived for months.
/// </para>
/// <para>
/// The two halves are gated separately, as AAC's are. The codec is held byte-identical against
/// FFmpeg's own encoder running in process (<c>opus-enc</c>: 139 packets across 22 rows), which
/// is the only way to check the encode itself; the container is held against what FFmpeg and
/// ffprobe read back out of the file (<c>ripping-opus</c>), because a muxer's job is to be read
/// by other people's software.
/// </para>
/// <para>
/// <b>48 kHz only, and that is the codec's rule rather than a shortcut.</b> FFmpeg's encoder
/// declares <c>CODEC_SAMPLERATES(48000)</c> and nothing else; Opus always codes at 48 kHz and
/// the header's "input sample rate" field is a note to the player about where the audio came
/// from, not a rate the codec works at. Anything else throws rather than being resampled here,
/// because resampling is the caller's decision and silently doing it would change the audio.
/// </para>
/// <para>
/// <b>One packet per Ogg page.</b> FFmpeg's muxer packs several into a page, which is smaller on
/// disk by a few bytes per packet; one per page is valid Ogg and is what keeps the granule
/// bookkeeping to a single line. The last audio page carries the end-of-stream flag rather than
/// an empty page after it, because a zero-length Opus packet is not a decodable frame.
/// </para>
/// <para>
/// <b>The 120 samples of encoder delay are declared, not trimmed.</b> The transform needs the
/// previous frame's tail, so the stream begins with 120 samples of priming;
/// <c>opus_encode_init</c> sets <c>initial_padding</c> to exactly that and
/// <c>opus_write_extradata</c> writes it into OpusHead's pre-skip field, which is where a player
/// is told to discard them. That is the whole of the trimming, and it is the container's job
/// here rather than the encoder's.
/// </para>
/// </remarks>
public sealed class OpusEncoder : IAudioEncoder
{
    /// <summary>The only rate Opus codes at.</summary>
    private const int CodecSampleRate = 48000;

    /// <summary>
    /// How far the psychoacoustic model may look ahead, in milliseconds: FFmpeg's own default.
    /// </summary>
    /// <remarks>
    /// <c>OPUS_MAX_LOOKAHEAD</c> is 360 ms, or 144 steps of 2.5 ms, which is how much sound the
    /// encoder holds. See <see cref="OpusEncOptions.SubmitSteps"/> for why it is given it in steps.
    /// </remarks>
    private const float LookaheadMs = OpusEncConstants.MaxLookaheadMs;

    private Stream? output;
    private AudioEncoderSettings settings = new();
    private OpusEncContext? encoder;

    /// <summary>One plane per channel, holding up to a frame of samples not yet encoded.</summary>
    /// <remarks>
    /// <b>These are handed to the encoder and then replaced, not reused in place.</b> The
    /// encoder QUEUES the frame it is given - the psychoacoustic model looks ahead over several
    /// frames and reads them again later - so writing the next frame into the same arrays makes
    /// every queued frame alias the newest audio. The C clones each input frame
    /// (<c>av_frame_clone</c>) for exactly this reason. Nothing fails loudly when it is wrong:
    /// the file is the right length with the right headers, and the audio is uncorrelated with
    /// the input, which is only visible by measuring it.
    /// </remarks>
    private OpusInputFrame? filling;

    private float[][] planes => filling!.Data;

    /// <summary>
    /// Frames handed to the encoder, oldest first, so their buffers can be taken back once it
    /// has consumed them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The encoder pops the queue from the front, so a frame no longer in its queue has been
    /// consumed and its planes can be written again.
    /// </para>
    /// </remarks>
    private readonly Queue<OpusInputFrame> issued = new();

    /// <summary>Plane sets the encoder has finished with, ready to be filled again.</summary>
    private readonly Stack<OpusInputFrame> spare = new();

    /// <summary>The packet buffer the encoder writes into.</summary>
    private byte[] packet = [];

    /// <summary>
    /// The last packet produced, held back so it can be the page that carries end-of-stream.
    /// </summary>
    private byte[]? heldPacket;
    private ulong heldGranule;

    private int buffered;
    private long samplesIn;
    private long packetsOut;
    private ulong granulePosition;
    private uint serialNumber;
    private uint pageNumber;
    private bool initialized;
    private bool finalized;

    public string Name => "Opus";
    public string Extension => "opus";
    public bool IsLossless => false;

    /// <summary>Audio samples per channel handed to the encoder.</summary>
    public long SamplesIn => samplesIn;

    /// <summary>Packets written to the file.</summary>
    public long PacketsOut => packetsOut;

    /// <summary>
    /// The samples the stream declares, which is what the granule position counts: the audio
    /// plus the pre-skip the header tells a player to discard.
    /// </summary>
    public long SamplesOut => (long)granulePosition;

    public async Task InitializeAsync(Stream output, AudioEncoderSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(settings);

        if (initialized)
            throw new InvalidOperationException("The encoder is already initialized.");

        if (settings.SampleRate != CodecSampleRate)
        {
            throw new NotSupportedException(
                $"Opus codes at {CodecSampleRate} Hz and nothing else - FFmpeg's encoder "
              + $"declares that one rate - so {settings.SampleRate} Hz input would have to be "
              + "resampled. That is the caller's decision, and doing it here silently would "
              + "change the audio without saying so.");
        }

        if (settings.Channels is not (1 or 2))
        {
            throw new NotSupportedException(
                $"{settings.Channels} channels is beyond this encoder: FFmpeg's Opus encoder "
              + "declares mono and stereo layouts only, and a surround stream needs the channel "
              + "mapping families that neither it nor this writer implements.");
        }

        if (settings.BitsPerSample is not (16 or 32))
        {
            throw new NotSupportedException(
                $"{settings.BitsPerSample}-bit input is not converted here. The samples arrive "
              + "as bytes through this interface, as signed 16-bit or as 32-bit float, both "
              + "interleaved; anything else would be guessed at.");
        }

        this.output = output;
        this.settings = settings;

        // The bitrate on these settings is in kbps, as the other encoders in this file read it.
        // Zero means "choose one", which opus_encode_init does from the coupled-stream table.
        long bitRate = Math.Max(0, (long)settings.Bitrate * 1000);

        encoder = new OpusEncContext
        {
            Channels = settings.Channels,
            SampleRate = CodecSampleRate,
            BitRate = bitRate,
            Options = new OpusEncOptions { MaxDelayMs = LookaheadMs, ApplyPhaseInv = true, SubmitSteps = true },
        };

        OpusEnc.OpusEncodeInit(encoder);

        filling = NewFrame();
        packet = new byte[OpusEnc.MaxPacketSize];

        // THE ONE THING IN THIS ENCODER THAT IS NOT A FUNCTION OF ITS INPUT. An Ogg stream's serial
        // number identifies the logical bitstream inside the physical one, and it is random by
        // convention precisely so that two streams multiplexed together do not collide - which is
        // the right default and is why it stays the default. It also means encoding the same PCM
        // twice produces two different files, so a caller that needs byte-reproducible output -
        // a fixture generator seeding a tree, for one - can state the number instead.
        serialNumber = settings.OggSerialNumber ?? (uint)Random.Shared.Next();

        // OpusHead IS the encoder's extradata - opus_write_extradata writes exactly the
        // nineteen bytes the Ogg mapping calls for, pre-skip included - so it is written as it
        // came out rather than rebuilt here from the same fields.
        await WriteOggPageAsync(encoder.ExtraData, bos: true, eos: false, granule: 0,
                                cancellationToken);
        pageNumber++;

        await WriteOpusTagsAsync(settings.Metadata, cancellationToken);

        initialized = true;
    }

    private async Task WriteOpusTagsAsync(AudioMetadata? meta,
        CancellationToken cancellationToken)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, true);

        ms.Write("OpusTags"u8);

        // Vendor string. Counted in BYTES, not characters: a non-ASCII vendor or comment with a
        // character count in front of it is a malformed packet, and the length is what a reader
        // seeks by.
        byte[] vendor = Encoding.UTF8.GetBytes("MediaKernel Opus Encoder");
        writer.Write((uint)vendor.Length);
        writer.Write(vendor);

        var comments = new List<string>();

        if (meta != null)
        {
            if (!string.IsNullOrEmpty(meta.Title))
                comments.Add($"TITLE={meta.Title}");
            if (!string.IsNullOrEmpty(meta.Artist))
                comments.Add($"ARTIST={meta.Artist}");
            if (!string.IsNullOrEmpty(meta.Album))
                comments.Add($"ALBUM={meta.Album}");
            if (!string.IsNullOrEmpty(meta.AlbumArtist))
                comments.Add($"ALBUMARTIST={meta.AlbumArtist}");
            if (meta.TrackNumber.HasValue)
                comments.Add($"TRACKNUMBER={meta.TrackNumber}");
            if (meta.Year.HasValue)
                comments.Add($"DATE={meta.Year}");
            if (!string.IsNullOrEmpty(meta.Genre))
                comments.Add($"GENRE={meta.Genre}");
        }

        writer.Write((uint)comments.Count);
        foreach (string comment in comments)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(comment);
            writer.Write((uint)bytes.Length);
            writer.Write(bytes);
        }

        writer.Flush();

        await WriteOggPageAsync(ms.ToArray(), bos: false, eos: false, granule: 0,
                                cancellationToken);
        pageNumber++;
    }

    /// <summary>
    /// One Ogg page carrying one packet.
    /// </summary>
    /// <remarks>
    /// <b>The lacing needs a terminating segment when the length is a multiple of 255.</b> A
    /// packet is split into 255-byte segments and the first segment shorter than 255 ends it, so
    /// a packet of exactly 255 or 510 bytes needs a zero-length segment after it or a reader
    /// joins it to whatever follows. <c>(length + 254) / 255</c> segments gets that wrong in
    /// both directions - it omits the terminator and gives a zero-length packet no segment at
    /// all.
    /// </remarks>
    private async Task WriteOggPageAsync(byte[] data, bool bos, bool eos, ulong granule,
        CancellationToken cancellationToken)
    {
        using var page = new MemoryStream();

        page.Write("OggS"u8);
        page.WriteByte(0); // Version

        byte headerType = 0;
        if (bos) headerType |= 0x02;
        if (eos) headerType |= 0x04;
        page.WriteByte(headerType);

        for (int i = 0; i < 8; i++)
            page.WriteByte((byte)(granule >> (i * 8)));

        for (int i = 0; i < 4; i++)
            page.WriteByte((byte)(serialNumber >> (i * 8)));

        for (int i = 0; i < 4; i++)
            page.WriteByte((byte)(pageNumber >> (i * 8)));

        long crcPos = page.Position;
        page.Write(new byte[4]);

        int segments = (data.Length / 255) + 1;

        if (segments > 255)
        {
            throw new InvalidOperationException(
                $"A {data.Length}-byte packet needs {segments} lacing segments and a page holds "
              + "255. Opus packets cannot reach that length, so this is a corrupt length rather "
              + "than a packet to split across pages.");
        }

        page.WriteByte((byte)segments);

        int remaining = data.Length;
        for (int i = 0; i < segments; i++)
        {
            page.WriteByte((byte)Math.Min(255, remaining));
            remaining -= 255;
        }

        page.Write(data);

        byte[] pageData = page.ToArray();
        uint crc = CalculateOggCrc(pageData);
        pageData[crcPos] = (byte)crc;
        pageData[crcPos + 1] = (byte)(crc >> 8);
        pageData[crcPos + 2] = (byte)(crc >> 16);
        pageData[crcPos + 3] = (byte)(crc >> 24);

        await output!.WriteAsync(pageData, cancellationToken);
    }

    private static uint CalculateOggCrc(byte[] data)
    {
        uint crc = 0;
        foreach (byte b in data)
            crc = (crc << 8) ^ OggCrcTable[(crc >> 24) ^ b];
        return crc;
    }

    private static readonly uint[] OggCrcTable = GenerateOggCrcTable();

    private static uint[] GenerateOggCrcTable()
    {
        uint[] table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint crc = i << 24;
            for (int j = 0; j < 8; j++)
                crc = (crc << 1) ^ ((crc & 0x80000000) != 0 ? 0x04C11DB7u : 0);
            table[i] = crc;
        }
        return table;
    }

    public async Task EncodeSamplesAsync(ReadOnlyMemory<byte> samples,
        CancellationToken cancellationToken = default)
    {
        if (!initialized)
            throw new InvalidOperationException("The encoder was never initialized.");
        if (finalized)
            throw new InvalidOperationException("The encoder has already been finalized.");

        int channels = settings.Channels;
        int frameBytes = settings.BitsPerSample / 8 * channels;

        if (samples.Length % frameBytes != 0)
        {
            throw new ArgumentException(
                $"{samples.Length} bytes is not a whole number of {channels}-channel {settings.BitsPerSample}-bit "
              + "frames. Truncating the remainder would lose a sample per call and drift the "
              + "stream against its timestamps.", nameof(samples));
        }

        int frameSize = encoder!.FrameSize;
        int frames = samples.Length / frameBytes;
        int done = 0;

        while (done < frames)
        {
            int take = Math.Min(frameSize - buffered, frames - done);

            Deinterleave(samples.Span.Slice(done * frameBytes, take * frameBytes), take);

            done += take;
            buffered += take;
            samplesIn += take;

            if (buffered == frameSize)
                await EncodeBufferedAsync(frameSize, cancellationToken);
        }
    }

    /// <summary>
    /// Interleaved 16-bit or float in, one float plane per channel out.
    /// </summary>
    /// <remarks>
    /// Divided by 32,768, which is what swresample does for s16 to float, and the same constant
    /// <see cref="AacEncoder.SampleToFloat"/> is pinned to. Dividing by 32,767 instead - the
    /// other plausible constant - makes full scale read as slightly above one, and here that
    /// reaches the band energies and the allocation.
    /// </remarks>
    private void Deinterleave(ReadOnlySpan<byte> input, int frames)
    {
        int channels = settings.Channels;

        if (settings.BitsPerSample == 32)
        {
            ReadOnlySpan<float> samples = MemoryMarshal.Cast<byte, float>(input);
            for (int f = 0; f < frames; f++)
            {
                for (int ch = 0; ch < channels; ch++)
                    planes[ch][buffered + f] = samples[(f * channels) + ch];
            }
            return;
        }

        for (int f = 0; f < frames; f++)
        {
            for (int ch = 0; ch < channels; ch++)
            {
                short value = BinaryPrimitives.ReadInt16LittleEndian(
                    input.Slice((f * channels + ch) * 2, 2));

                planes[ch][buffered + f] = AacEncoder.SampleToFloat(value);
            }
        }
    }

    /// <summary>
    /// Encodes what is buffered and writes the packet, if the model produced one.
    /// </summary>
    /// <remarks>
    /// The psychoacoustic model buffers several frames before it groups a packet, so most calls
    /// produce nothing - that is <c>*got_packet_ptr</c> left at zero, not an error.
    /// </remarks>
    private async Task EncodeBufferedAsync(int count, CancellationToken cancellationToken)
    {
        int frameSize = encoder!.FrameSize;

        if (count < frameSize)
        {
            // A short last frame, whose tail is cleared because the buffer has held an earlier one.
            // It is submitted as a full one: the encoder clears the wrong end of its block for a
            // short frame that is not the block's first, as FFmpeg's does. Where the sound ends is
            // for the last page to say.
            for (int ch = 0; ch < settings.Channels; ch++)
                Array.Clear(planes[ch], count, frameSize - count);
        }

        issued.Enqueue(filling!);

        int size = OpusEnc.OpusEncodeFrame(encoder, filling, packet);
        buffered = 0;

        ReclaimConsumedFrames();
        filling = spare.Count > 0 ? spare.Pop() : NewFrame();

        if (size > 0)
            await WritePacketAsync(size, cancellationToken);
    }

    private OpusInputFrame NewFrame()
    {
        var fresh = new float[settings.Channels][];

        for (int ch = 0; ch < settings.Channels; ch++)
            fresh[ch] = new float[encoder!.FrameSize];

        return new OpusInputFrame { Data = fresh, SampleCount = encoder!.FrameSize };
    }

    /// <summary>
    /// Takes back the planes of every frame the encoder has popped off its queue.
    /// </summary>
    /// <remarks>
    /// Both queues are first-in first-out, and the encoder's holds what was issued last, after a
    /// frame of silence of its own at the very beginning. So whatever it has fewer of has been
    /// consumed, from the front. Its last frame stays in the queue until the next one is encoded,
    /// being that one's overlap.
    /// </remarks>
    private void ReclaimConsumedFrames()
    {
        while (issued.Count > encoder!.PsyCtx.InputQueue.Count)
            spare.Push(issued.Dequeue());
    }

    /// <summary>
    /// Holds the packet back a page, so that the last one can carry end-of-stream.
    /// </summary>
    private async Task WritePacketAsync(int size, CancellationToken cancellationToken)
    {
        int packetSamples = OpusEncConstants.BlockSize((CeltBlockSize)encoder!.Packet.FrameSize)
                            * encoder.Packet.Frames;

        granulePosition += (ulong)packetSamples;

        if (heldPacket != null)
        {
            await WriteOggPageAsync(heldPacket, bos: false, eos: false, heldGranule,
                                    cancellationToken);
            pageNumber++;
        }

        heldPacket = packet[..size];
        heldGranule = granulePosition;
        packetsOut++;
    }

    public async Task FinalizeAsync(CancellationToken cancellationToken = default)
    {
        if (!initialized)
            throw new InvalidOperationException("The encoder was never initialized.");
        if (finalized)
            return;

        finalized = true;

        if (buffered > 0)
            await EncodeBufferedAsync(buffered, cancellationToken);

        // DRAIN IN A LOOP, not one flush. The model holds up to max_steps frames, so the last
        // several packets only come out once it is told the input has ended - and each flush
        // call produces at most one packet. That is 18 packets of 20 ms. Many more mean that sound
        // piled up on the way, which once went unnoticed up to the 4096 that stood here.
        const int drainLimit = 32;
        int drained = 0;

        while (drained < drainLimit)
        {
            int size = OpusEnc.OpusEncodeFrame(encoder!, null, packet);

            if (size <= 0)
                break;

            await WritePacketAsync(size, cancellationToken);
            drained++;
        }

        if (drained >= drainLimit)
        {
            throw new InvalidOperationException(
                $"The encoder produced {drained} packets after its input ended, which is more "
              + "than the model can hold. Something is feeding it rather than draining it.");
        }

        if (heldPacket != null)
        {
            // Counted to where the sound ends, which is how a player knows to stop there.
            heldGranule = Math.Min(heldGranule, (ulong)(samplesIn + encoder!.InitialPadding));
            granulePosition = heldGranule;

            await WriteOggPageAsync(heldPacket, bos: false, eos: true, heldGranule,
                                    cancellationToken);
            pageNumber++;
            heldPacket = null;
        }
        else
        {
            // Nothing was ever encoded. The stream still needs an end, and a page with one
            // zero-length segment is how Ogg says "no data here" - a reader that stopped at the
            // header pages would otherwise report a truncated file.
            await WriteOggPageAsync([], bos: false, eos: true, granulePosition,
                                    cancellationToken);
            pageNumber++;
        }
    }

    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }
}

// ============================================================================
// AAC Encoder
// ============================================================================

/// <summary>
/// The ripper's metadata model, in the shape <see cref="Mp4AudioWriter"/> wants it.
/// </summary>
/// <remarks>
/// Shared by the two encoders that write MP4 - ALAC and AAC - because a second copy of a
/// fifteen-field mapping is a second place for a field to go missing, and a tag silently absent
/// from an output is the kind of fault that makes a conversion tool untrustworthy while the
/// audio is visibly fine.
/// </remarks>
internal static class Mp4TagMapping
{
    public static Mp4AudioTags? From(AudioMetadata? meta) => meta == null ? null : new Mp4AudioTags
    {
        Title = meta.Title,
        Artist = meta.Artist,
        Album = meta.Album,
        AlbumArtist = meta.AlbumArtist,
        Composer = meta.Composer,
        Genre = meta.Genre,
        Comment = meta.Comment,
        Year = meta.Year,
        TrackNumber = meta.TrackNumber,
        TrackCount = meta.TrackCount,
        DiscNumber = meta.DiscNumber,
        DiscCount = meta.DiscCount,
        CoverArt = meta.CoverArt,
        CoverArtMimeType = meta.CoverArtMimeType,
    };
}

/// <summary>
/// AAC-LC into an <c>.m4a</c>, through the port of FFmpeg's own encoder.
/// </summary>
/// <remarks>
/// <para>
/// <b>This was a stub that wrote an <c>ftyp</c> box and discarded every sample.</b> It refused to
/// run rather than produce a file that had the right length, the right header and the right tags
/// and the wrong audio, because such a file is indistinguishable from a good one until somebody
/// listens - which is exactly how the MP3 stub survived for months.
/// </para>
/// <para>
/// The two halves are gated separately and that is deliberate. The codec is held byte-identical
/// against FFmpeg's own encoder running in process (<c>aacenc-object</c>), which is the only way
/// to check the encode itself; the container is held against what FFmpeg and ffprobe read back
/// out of the file (<c>ripping-aac</c>), because a muxer's job is to be read by other people's
/// software. Comparing the whole file against one produced by <c>ffmpeg.exe</c> would not be
/// sound: that binary imports msvcrt, whose <c>cbrtf</c> and <c>log2f</c> differ from the UCRT
/// .NET links against, so its packets are not required to be ours bit for bit.
/// </para>
/// <para>
/// <b>There is one frame of encoder delay and this writer does not trim it.</b> AAC's filterbank
/// needs the previous frame's samples, so the first packet carries 1,024 samples of priming and
/// the track is 1,024 samples longer than the audio handed in. FFmpeg's muxer hides this with an
/// edit list; <c>Mp4AudioWriter</c> writes no <c>elst</c>, so the extra frame is audible as a
/// moment of near-silence at the start and the duration is 1,024 samples long. That is recorded
/// rather than hidden, and it is why this encoder is not yet what a gapless ripper should use.
/// </para>
/// </remarks>
public sealed class AacEncoder : IAudioEncoder
{
    private const int SamplesPerFrame = 1024;

    private AacEncContext? encoder;
    private Mp4AudioWriter? writer;
    private AudioEncoderSettings settings = new();

    /// <summary>One plane per channel, holding up to a frame of samples not yet encoded.</summary>
    private float[][] planes = [];

    /// <summary>The packet buffer the encoder writes into; 8,192 bytes per channel.</summary>
    private byte[] packet = [];

    private int buffered;
    private long samplesIn;
    private long packetsOut;
    private bool initialized;
    private bool finalized;

    public string Name => "AAC";
    public string Extension => "m4a";
    public bool IsLossless => false;

    /// <summary>Audio samples per channel handed to the encoder.</summary>
    public long SamplesIn => samplesIn;

    /// <summary>Packets written to the file.</summary>
    public long PacketsOut => packetsOut;

    public async Task InitializeAsync(Stream output, AudioEncoderSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(settings);

        if (initialized)
            throw new InvalidOperationException("The encoder is already initialized.");

        if (settings.BitsPerSample is not (16 or 32))
        {
            throw new NotSupportedException(
                $"{settings.BitsPerSample}-bit input is not converted here. The samples arrive "
              + "as bytes through this interface, as signed 16-bit or as 32-bit float, both "
              + "interleaved; anything else would be guessed at.");
        }

        this.settings = settings;

        // The bitrate on these settings is in kbps, as the other encoders in this file read it.
        long bitRate = Math.Max(0, (long)settings.Bitrate * 1000);

        encoder = AacEnc.Init(new AacEncoderSettings
        {
            SampleRate = settings.SampleRate,
            BitRate = bitRate,
            Channels = settings.Channels,
            Cutoff = 0,
            QScale = false,
            GlobalQuality = 0,
            MidSide = true,
            MidSideSearch = true,
            IntensityStereo = true,
            Pns = true,
            Tns = true,
            ForcePce = false,
            Coder = AacCoderKind.Twoloop,
        });

        byte[] audioSpecificConfig = encoder.Extradata;

        writer = new Mp4AudioWriter(output, new Mp4AudioTrack
        {
            SampleEntryType = "mp4a",
            CodecConfiguration = [],

            // Built at finish, because an esds carries the average bitrate over the whole track
            // and FFmpeg computes that from the finished stream rather than from the request.
            CodecConfigurationFactory = totals =>
            {
                long average = totals.TotalSamples > 0
                    ? 8L * totals.TotalBytes * settings.SampleRate / totals.TotalSamples
                    : 0;

                return Mp4Esds.Build(audioSpecificConfig, trackId: 1,
                                     averageBitRate: average,
                                     maximumBitRate: Math.Max(bitRate, average));
            },

            // ONE FRAME OF PRIMING, which the edit list trims. The encoder filterbank is primed
            // with a frame before it emits anything useful, so the track holds 1024 samples more
            // than the input and begins with them. ff_af_queue_init starts its queue at
            // avctx->initial_padding for the same reason, and 1024 is what aac_encode_init sets
            // that to. ALAC does not get this: it has no priming, and its track above says so by
            // leaving EncoderDelaySamples at zero, which writes no edts at all.
            EncoderDelaySamples = SamplesPerFrame,

            SampleRate = settings.SampleRate,
            Channels = settings.Channels,
            Tags = Mp4TagMapping.From(settings.Metadata),
            VerbatimUdta = settings.VerbatimMp4Udta,
        });

        planes = new float[settings.Channels][];

        for (int ch = 0; ch < settings.Channels; ch++)
            planes[ch] = new float[SamplesPerFrame];

        packet = new byte[8192 * settings.Channels];

        await writer.StartAsync(cancellationToken);

        initialized = true;
    }

    public async Task EncodeSamplesAsync(ReadOnlyMemory<byte> samples,
        CancellationToken cancellationToken = default)
    {
        if (!initialized)
            throw new InvalidOperationException("The encoder was never initialized.");
        if (finalized)
            throw new InvalidOperationException("The encoder has already been finalized.");

        int channels = settings.Channels;
        int frameBytes = settings.BitsPerSample / 8 * channels;

        if (samples.Length % frameBytes != 0)
        {
            throw new ArgumentException(
                $"{samples.Length} bytes is not a whole number of {channels}-channel {settings.BitsPerSample}-bit "
              + "frames. Truncating the remainder would lose a sample per call and drift the "
              + "stream against its timestamps.", nameof(samples));
        }

        int frames = samples.Length / frameBytes;
        int done = 0;

        // The copy runs in a helper and the encode awaits outside it, because a ReadOnlySpan
        // cannot be held across an await - and taking the span per frame instead would reread
        // the memory handle 1,024 times for no reason.
        while (done < frames)
        {
            int take = Math.Min(SamplesPerFrame - buffered, frames - done);

            Deinterleave(samples.Span.Slice(done * frameBytes, take * frameBytes), take);

            done += take;
            buffered += take;
            samplesIn += take;

            if (buffered == SamplesPerFrame)
                await EncodeBufferedAsync(SamplesPerFrame, cancellationToken);
        }
    }

    /// <summary>
    /// One signed 16-bit sample as the float the encoder works in.
    /// </summary>
    /// <remarks>
    /// <b>32,768 and not 32,767</b>, which is what swresample uses for s16 to float. The
    /// difference is one part in 32,768 and it is not cosmetic: dividing by 32,767 makes full
    /// scale read as slightly ABOVE 1.0, which crosses CLIP_AVOIDANCE_FACTOR and changes the
    /// clip-avoidance decision on exactly the loudest material. It is its own method so the
    /// constant can be pinned by a gate: nothing about the file's length or its headers would
    /// show the wrong one.
    /// </remarks>
    internal static float SampleToFloat(short value) => value / 32768.0f;

    /// <summary>
    /// Interleaved 16-bit or float in, one float plane per channel out.
    /// </summary>
    /// <remarks>
    /// Divided by 32,768, which is what swresample does for s16 to float: the encoder works in a
    /// -1 to 1 range and multiplies by 32,768 again at the transform. Dividing by 32,767
    /// instead - the other plausible constant - would make full scale read as slightly over one
    /// and change the clip-avoidance decision.
    /// </remarks>
    private void Deinterleave(ReadOnlySpan<byte> input, int frames)
    {
        int channels = settings.Channels;

        if (settings.BitsPerSample == 32)
        {
            ReadOnlySpan<float> samples = MemoryMarshal.Cast<byte, float>(input);
            for (int f = 0; f < frames; f++)
            {
                for (int ch = 0; ch < channels; ch++)
                    planes[ch][buffered + f] = samples[(f * channels) + ch];
            }
            return;
        }

        for (int f = 0; f < frames; f++)
        {
            for (int ch = 0; ch < channels; ch++)
            {
                short value = BinaryPrimitives.ReadInt16LittleEndian(
                    input.Slice((f * channels + ch) * 2, 2));

                planes[ch][buffered + f] = SampleToFloat(value);
            }
        }
    }

    public async Task FinalizeAsync(CancellationToken cancellationToken = default)
    {
        if (!initialized)
            throw new InvalidOperationException("The encoder was never initialized.");
        if (finalized)
            return;

        finalized = true;

        if (buffered > 0)
        {
            // A short last frame, which the encoder accepts - the C declares
            // AV_CODEC_CAP_SMALL_LAST_FRAME. The tail of each plane is left as whatever the
            // previous frame put there, so it is cleared first: feeding stale samples would
            // encode audio that was never handed in.
            for (int ch = 0; ch < settings.Channels; ch++)
                Array.Clear(planes[ch], buffered, SamplesPerFrame - buffered);

            await EncodeBufferedAsync(buffered, cancellationToken);
        }

        // DRAIN IN A LOOP, not one flush. The encoder holds more than one frame once the
        // first call is counted correctly: that call fills the overlap buffer and emits
        // nothing, so at the end the queue owes two frames and FFmpeg's own drain loop keeps
        // calling the codec until it stops producing. One flush call left the last frame of
        // input unencoded - a silent frame appeared at the front and a real one fell off the
        // end, which is what the rip-alignment row now catches.
        //
        // The bound exists because a codec that always returns a packet would hang here. It
        // is generous rather than tight: the real count is two, and anything approaching the
        // bound is a bug that should say so rather than loop.
        int drained = 0;

        while (true)
        {
            int flushed = AacEnc.EncodeFrame(encoder!, null, 0, packet);

            if (flushed <= 0)
                break;

            await writer!.WriteSampleAsync(packet.AsMemory(0, flushed), SamplesPerFrame,
                                           cancellationToken);
            packetsOut++;

            if (++drained > 64)
            {
                throw new InvalidOperationException(
                    "The AAC encoder produced more than 64 packets while draining, which it "
                  + "cannot legitimately do - it owes at most the frames still in its queue.");
            }
        }

        // The last frame is full whatever was handed in, so the file has to say where to stop.
        writer!.PresentedSamples = samplesIn;

        await writer!.FinishAsync(cancellationToken);
    }

    private async Task EncodeBufferedAsync(int count, CancellationToken cancellationToken)
    {
        int size = AacEnc.EncodeFrame(encoder!, planes, count, packet);

        buffered = 0;

        if (size <= 0)
            return;

        // Every packet is a frame of 1,024 samples in the sample table, including the last:
        // the decoder trims the tail from the track duration, not from the packet.
        await writer!.WriteSampleAsync(packet.AsMemory(0, size), SamplesPerFrame,
                                       cancellationToken);
        packetsOut++;
    }

    /// <summary>
    /// Releases the encoder. It does <b>not</b> finalize: see the remarks on
    /// <see cref="IAudioEncoder"/>.
    /// </summary>
    /// <remarks>
    /// UNTIL 2026-12-17 THIS CALLED <c>FinalizeAsync</c> when the encoder was initialised and
    /// not finalised, and no other encoder here does - the other five release their resources
    /// and nothing else. So AAC alone COMPLETED AN ENCODE THAT HAD BEEN ABANDONED: a conversion
    /// cancelled or thrown out at 40% was given its <c>moov</c> and became a well-formed .m4a
    /// holding 40% of the track, with nothing to distinguish it from a good one. That is the
    /// worst outcome available here - worse than no file, worse than a broken file - and it was
    /// produced by the exact path a caller takes when something has already gone wrong.
    /// <para>
    /// The alternative, aligning the other five to finalize on dispose, was proposed first and
    /// is wrong for the same reason read the other way round: it turns every cancelled
    /// conversion into a plausible partial file.
    /// </para>
    /// Gate: <c>encode-abandoned</c>.
    /// </remarks>
    public ValueTask DisposeAsync()
    {
        if (encoder is not null)
        {
            AacEnc.End(encoder);
            encoder = null;
        }

        return ValueTask.CompletedTask;
    }
}

// ============================================================================
// Encoder Factory
// ============================================================================

// ============================================================================
// WAV (PCM) Encoder
// ============================================================================

/// <summary>
/// WAV output. There is no encoder here and that is the point: WAV carries the samples as they
/// are, so this is the one audio output that needs nothing but a header and a correct
/// float-to-integer conversion from the caller.
/// </summary>
/// <remarks>
/// <see cref="AudioFormat.Wav"/> was in the enum and in
/// <see cref="AudioEncoderFactory.GetExtension"/> from the start, and
/// <see cref="AudioEncoderFactory.Create"/> threw for it, so nothing could write one.
/// <para>
/// Sixteen-bit input is written as <c>pcm_s16le</c> and 32-bit as <c>pcm_f32le</c>, which is
/// what <see cref="WavMuxer"/> describes in the <c>fmt </c> chunk (it picks format tag 3 for
/// 32-bit). Eight and 24 bits are refused rather than written on the strength of the muxer
/// alone: both are legal WAV, nothing in this tree produces those bytes, and a file that is
/// well-formed and wrong is worse than a refusal.
/// </para>
/// Unlike ffmpeg's wav muxer this writes no LIST/INFO chunk, so a file from here and a file
/// from ffmpeg agree on their PCM and not on their length.
/// </remarks>
public sealed class WavEncoder : IAudioEncoder
{
    private WavMuxer? muxer;
    private int trackId = -1;
    private bool initialized;
    private bool finalized;
    private long pcmBytesWritten;

    /// <summary>Bytes of PCM handed to the muxer, header excluded.</summary>
    public long PcmBytesWritten => pcmBytesWritten;

    public string Name => "PCM (WAV)";
    public string Extension => "wav";
    public bool IsLossless => true;

    public async Task InitializeAsync(Stream output, AudioEncoderSettings settings,
        CancellationToken cancellationToken = default)
    {
        if (settings.BitsPerSample is not (16 or 24 or 32))
        {
            throw new NotSupportedException(
                $"WAV output here is {settings.BitsPerSample}-bit; this writes 16-bit PCM "
              + "(pcm_s16le), 24-bit PCM (pcm_s24le) or 32-bit float (pcm_f32le).");
        }
        if (settings.Channels < 1)
            throw new NotSupportedException($"WAV output: {settings.Channels} channels.");
        if (settings.SampleRate < 1)
            throw new NotSupportedException($"WAV output: {settings.SampleRate} Hz.");

        muxer = new WavMuxer(output, new MuxerConfiguration
        {
            Format = MuxerFormat.Wav,
            Title = settings.Metadata?.Title,
            Author = settings.Metadata?.Artist,
        });

        trackId = muxer.AddTrack(new MuxerTrackInfo
        {
            TrackType = MuxerTrackType.Audio,
            Codec = settings.BitsPerSample switch { 16 => "pcm_s16le", 24 => "pcm_s24le", _ => "pcm_f32le" },
            SampleRate = settings.SampleRate,
            ChannelCount = settings.Channels,
            BitsPerSample = settings.BitsPerSample,
        });

        await muxer.WriteHeaderAsync(cancellationToken);
        initialized = true;
    }

    public async Task EncodeSamplesAsync(ReadOnlyMemory<byte> samples,
        CancellationToken cancellationToken = default)
    {
        if (!initialized || muxer is null)
            throw new InvalidOperationException("WAV output: InitializeAsync was not called.");
        if (finalized)
            throw new InvalidOperationException("WAV output: already finalized.");
        if (samples.IsEmpty)
            return;

        await muxer.WriteSampleAsync(
            MuxerSample.Create(trackId, samples, pts: 0, isKeyframe: true),
            cancellationToken);
        pcmBytesWritten += samples.Length;
    }

    public async Task FinalizeAsync(CancellationToken cancellationToken = default)
    {
        if (!initialized || muxer is null || finalized)
            return;

        // The RIFF and data chunk sizes are placeholders until this runs. A file that never
        // reaches here claims a length of zero, which ffmpeg reads anyway as "to the end".
        await muxer.WriteTrailerAsync(cancellationToken);
        finalized = true;
    }

    public ValueTask DisposeAsync()
    {
        // Dropped, not disposed: Muxer.Dispose closes the output stream, which belongs to the
        // caller, and the muxer holds nothing else. No other encoder here closes it either.
        muxer = null;
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Factory for creating audio encoders.
/// </summary>
public static class AudioEncoderFactory
{
    /// <summary>
    /// Create an encoder for the specified format.
    /// </summary>
    public static IAudioEncoder Create(AudioFormat format)
    {
        return format switch
        {
            AudioFormat.Wav => new WavEncoder(),
            AudioFormat.Flac => new FlacEncoder(),
            AudioFormat.Alac => new AlacEncoder(),
            AudioFormat.Mp3 => new Mp3Encoder(),
            AudioFormat.Opus => new OpusEncoder(),
            AudioFormat.Aac => new AacEncoder(),
            _ => throw new ArgumentException($"Unsupported format: {format}")
        };
    }
    
    /// <summary>
    /// Get the file extension for a format.
    /// </summary>
    public static string GetExtension(AudioFormat format)
    {
        return format switch
        {
            AudioFormat.Flac => "flac",
            AudioFormat.Alac => "m4a",
            AudioFormat.Mp3 => "mp3",
            AudioFormat.Aac => "m4a",
            AudioFormat.Opus => "opus",
            AudioFormat.Vorbis => "ogg",
            AudioFormat.Wav => "wav",
            _ => "bin"
        };
    }
}

/// <summary>
/// Audio encoding format.
/// </summary>
public enum AudioFormat
{
    Flac,   // Lossless
    Alac,   // Lossless
    Mp3,    // Lossy
    Aac,    // Lossy
    Opus,   // Lossy (best quality/size)
    Vorbis, // Lossy
    Wav     // Uncompressed
}
