// MediaKernel - a single-track audio .m4a writer
//
// ALAC and AAC both live in an MP4 container, and this tree had no MP4 writer at all: the AAC
// ripping stub wrote an ftyp box and nothing else, and ALAC had nowhere to put its packets. This
// is the smallest writer that produces a file iTunes, ffmpeg and this tree's own Mp4Demuxer all
// read: ftyp, mdat, then moov.
//
// moov comes last on purpose. The sample table has to name the size of every packet and the
// duration of every frame, and neither is known until the encoder has seen the whole stream, so
// a writer that puts moov first either buffers the entire audio in memory or guesses and
// rewrites. Writing the samples straight through and the table afterwards is what a tagger does
// too; the only cost is that the file is not progressively streamable, which is not what a
// ripper produces files for.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MediaKernel.Core.Muxers;

/// <summary>
/// The <c>esds</c> box: an MPEG-4 elementary stream descriptor, which is how an AAC track says
/// how to decode itself.
/// </summary>
/// <remarks>
/// <para>
/// A translation of <c>mov_write_esds_tag</c> and <c>put_descr</c> from
/// <c>libavformat/movenc.c</c>. Four nested descriptors, each with a tag and a length: the ES
/// descriptor, the decoder configuration inside it, the codec's own configuration bytes inside
/// that, and a sync-layer descriptor beside them.
/// </para>
/// <para>
/// <b>The length encoding is the part to get right.</b> A descriptor length is a
/// variable-length quantity, seven bits per byte with the top bit marking "more to come", and
/// FFmpeg always writes it in <b>four</b> bytes - three continuation bytes then the low seven
/// bits - even for a length that would fit in one. A reader accepts either, so a shorter
/// encoding would still work and would make every descriptor's declared length different from
/// FFmpeg's. Writing four, as the C does, keeps the box byte-identical.
/// </para>
/// </remarks>
public static class Mp4Esds
{
    /// <summary><c>ff_mp4_obj_type</c>'s entry for AAC.</summary>
    private const byte ObjectTypeAac = 0x40;

    /// <summary>
    /// Six bits of stream type (5 for audio), one upstream bit, one reserved bit set - which is
    /// <c>0x15</c>, the value the C writes for any audio stream.
    /// </summary>
    private const byte AudioStreamFlags = 0x15;

    /// <summary>
    /// Builds the box, its size and <c>esds</c> type included, ready to append inside a
    /// <c>mp4a</c> sample entry.
    /// </summary>
    /// <param name="audioSpecificConfig">
    /// The AudioSpecificConfig - what the encoder produces as its extradata. Five bytes for
    /// plain AAC-LC.
    /// </param>
    /// <param name="trackId">The track's id, which is 1 for a single-track file.</param>
    /// <param name="averageBitRate">
    /// Bits per second over the whole track. FFmpeg computes this from the finished stream
    /// (<c>8 * bytes * timescale / duration</c>), not from what the caller asked for, which is
    /// why it can only be known once the track is complete.
    /// </param>
    /// <param name="maximumBitRate">
    /// <c>FFMAX(par->bit_rate, avg_bit_rate)</c>. The C's own comment calls this a FIXME,
    /// because it should be the peak over any one-second window and is not.
    /// </param>
    /// <param name="bufferSize">
    /// The decoder buffer size in bytes. FFmpeg writes zero unless the stream carries CPB
    /// properties, which a plain encode does not, so zero is the normal value.
    /// </param>
    public static byte[] Build(ReadOnlySpan<byte> audioSpecificConfig, int trackId,
                               long averageBitRate, long maximumBitRate, int bufferSize = 0)
    {
        if (audioSpecificConfig.Length == 0)
        {
            throw new ArgumentException(
                "An esds with no AudioSpecificConfig tells a decoder the stream is AAC and "
              + "nothing about its sample rate or channel configuration.",
                nameof(audioSpecificConfig));
        }

        // The C's decoder_specific_info_len INCLUDES the descriptor's own five-byte header,
        // which is why the ES descriptor's length below adds it as one quantity.
        int decoderSpecificInfoLength = 5 + audioSpecificConfig.Length;

        var payload = new MemoryStream();

        WriteUInt32(payload, 0);                       // version and flags

        // ES descriptor.
        PutDescriptor(payload, 0x03, 3 + 5 + 13 + decoderSpecificInfoLength + 5 + 1);
        WriteUInt16(payload, (ushort)trackId);
        payload.WriteByte(0x00);                       // no flags

        // DecoderConfig descriptor.
        PutDescriptor(payload, 0x04, 13 + decoderSpecificInfoLength);
        payload.WriteByte(ObjectTypeAac);
        payload.WriteByte(AudioStreamFlags);
        WriteUInt24(payload, bufferSize);
        WriteUInt32(payload, ClampToUInt32(maximumBitRate));
        WriteUInt32(payload, ClampToUInt32(averageBitRate));

        // DecoderSpecificInfo descriptor: the AudioSpecificConfig itself.
        PutDescriptor(payload, 0x05, audioSpecificConfig.Length);
        payload.Write(audioSpecificConfig);

        // SL descriptor. 0x02 is "predefined", which means the defaults for MP4.
        PutDescriptor(payload, 0x06, 1);
        payload.WriteByte(0x02);

        byte[] body = payload.ToArray();

        var box = new MemoryStream();
        WriteUInt32(box, (uint)(8 + body.Length));
        box.Write("esds"u8);
        box.Write(body);

        return box.ToArray();
    }

    /// <summary>
    /// <c>put_descr</c>: a tag then a four-byte length, high bit set on all but the last.
    /// </summary>
    private static void PutDescriptor(Stream output, byte tag, int size)
    {
        output.WriteByte(tag);

        for (int i = 3; i > 0; i--)
            output.WriteByte((byte)((size >> (7 * i)) | 0x80));

        output.WriteByte((byte)(size & 0x7F));
    }

    /// <summary>
    /// The bitrate fields are 32 bits unsigned. A rate past that is not reachable from any
    /// audio this encoder produces, so clamping is a statement that it cannot happen rather
    /// than a behaviour.
    /// </summary>
    private static uint ClampToUInt32(long value) =>
        value <= 0 ? 0u : value >= uint.MaxValue ? uint.MaxValue : (uint)value;

    private static void WriteUInt16(Stream output, ushort value)
    {
        output.WriteByte((byte)(value >> 8));
        output.WriteByte((byte)value);
    }

    private static void WriteUInt24(Stream output, int value)
    {
        output.WriteByte((byte)(value >> 16));
        output.WriteByte((byte)(value >> 8));
        output.WriteByte((byte)value);
    }

    private static void WriteUInt32(Stream output, uint value)
    {
        output.WriteByte((byte)(value >> 24));
        output.WriteByte((byte)(value >> 16));
        output.WriteByte((byte)(value >> 8));
        output.WriteByte((byte)value);
    }
}

/// <summary>
/// What a configuration box built at finish time can be derived from: the totals the writer has
/// accumulated by the time the sample table is assembled.
/// </summary>
/// <param name="TotalBytes">Every sample's bytes, which is the mdat payload's length.</param>
/// <param name="TotalSamples">Audio samples per channel across the whole track.</param>
/// <param name="LargestSample">The biggest single packet, which a buffer size is sized from.</param>
public readonly record struct Mp4AudioStreamTotals(long TotalBytes, long TotalSamples,
                                                   int LargestSample);

/// <summary>What the sample table needs to know about the one track being written.</summary>
public sealed class Mp4AudioTrack
{
    /// <summary>The sample entry's four-character code, e.g. <c>alac</c> or <c>mp4a</c>.</summary>
    public required string SampleEntryType { get; init; }

    /// <summary>
    /// The codec's own configuration box, complete with its size and type - for ALAC this is the
    /// 36-byte magic cookie, which already starts with its own <c>00 00 00 24 'alac'</c> header.
    /// It is appended inside the sample entry verbatim.
    /// </summary>
    public required byte[] CodecConfiguration { get; init; }

    /// <summary>
    /// Builds the configuration box at FINISH time instead, from the completed stream's totals.
    /// Takes precedence over <see cref="CodecConfiguration"/> when set.
    /// </summary>
    /// <remarks>
    /// <b>AAC needs this and ALAC does not.</b> An <c>esds</c> box carries the stream's average
    /// and maximum bitrate, and FFmpeg's muxer computes the average from the finished track -
    /// 8 * bytes * timescale / duration - so it cannot be known when the writer is constructed.
    /// ALAC's magic cookie is fixed at init, which is why the fixed array stays the default.
    /// The sample table is built at finish in any case, because moov is written last, so
    /// consulting this costs nothing extra.
    /// </remarks>
    public Func<Mp4AudioStreamTotals, byte[]>? CodecConfigurationFactory { get; init; }

    /// <summary>
    /// Samples of encoder priming at the start of the track, which an edit list trims.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>AAC needs this and ALAC does not.</b> An AAC encoder primes its filterbank, so the
    /// first frame it emits is not the first frame of the input and the track is longer than the
    /// audio handed in - 1024 samples longer, for the one frame FFmpeg's own encoder holds back.
    /// Left unstated, every rip begins with a frame of priming and is a frame too long, which is
    /// exactly the defect that makes a ripper unfit for gapless playback.
    /// </para>
    /// <para>
    /// Zero writes <b>no</b> <c>edts</c> box at all, which is deliberate: ALAC has no priming,
    /// and an edit list that trims nothing is a box every reader has to parse to learn that it
    /// does nothing.
    /// </para>
    /// </remarks>
    public int EncoderDelaySamples { get; init; }

    /// <summary>
    /// Exactly how many samples the track should present, or null for everything after the
    /// priming.
    /// </summary>
    /// <remarks>
    /// <para>
    /// THIS IS HOW MP4 EXPRESSES AN END TRIM, and it is the same box that expresses the start
    /// one. An edit list entry is a <c>segment_duration</c> as well as a <c>media_time</c>, so a
    /// track whose last frame runs past the point the audio should stop says so by presenting
    /// for less than it holds. Nothing is re-encoded and no frame is cut in half.
    /// </para>
    /// <para>
    /// Null leaves the behaviour this writer has always had: everything the track holds minus
    /// the priming, which is what a freshly encoded file wants. A value is clamped to that same
    /// figure, because an edit list cannot present media the track does not contain - asking for
    /// more would write a duration that disagrees with the sample table, and readers resolve
    /// that disagreement differently.
    /// </para>
    /// <para>
    /// Set by <c>LosslessTrimmer</c>, which copies whole coded frames either side of the region
    /// asked for and then uses this to say where the audio really begins and ends.
    /// </para>
    /// </remarks>
    public long? PresentedSamples { get; init; }

    public required int SampleRate { get; init; }
    public required int Channels { get; init; }

    /// <summary>
    /// The sample size written into the audio sample entry. A version 0 entry cannot express
    /// anything but 8 or 16, and every reader takes the real depth from the configuration box,
    /// so 16 is what iTunes and ffmpeg write for 24-bit ALAC as well.
    /// </summary>
    public int SampleSizeInBits { get; init; } = 16;

    /// <summary>iTunes-style tags, written into <c>udta/meta/ilst</c>. Optional.</summary>
    public Mp4AudioTags? Tags { get; init; }

    /// <summary>
    /// An entire <c>udta</c> payload to write verbatim, in place of building one from
    /// <see cref="Tags"/>. Optional, and it takes precedence when both are set.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This exists because <see cref="Mp4AudioTags"/> is a model, and a real file is not.</b>
    /// Rebuilding tags from a model keeps the fields the model has and loses every other atom in
    /// the box, silently — which is the failure that makes a levelling or conversion tool
    /// untrustworthy, because the audio is visibly fine and the library is quietly poorer.
    /// </para>
    /// <para>
    /// Measured read-only across all 55 MP4-family files in the user's libraries: <b>26 distinct
    /// <c>ilst</c> atoms</b>, against the 14 fields this writer models. The ones a rebuild would
    /// drop include 147 freeform <c>----</c> atoms, <c>tmpo</c> in 46 files, <c>stik</c> in 9 —
    /// which is what marks a file as an audiobook rather than music — plus <c>cpil</c>, the sort
    /// names, <c>purd</c> and the iTunes store identifiers. That is an existence proof, not a
    /// bound: the real set of atoms a file may carry is open, which is exactly why the answer is
    /// to copy the box rather than to widen the model.
    /// </para>
    /// <para>
    /// The payload is the <c>udta</c> box's <i>contents</i>, without its own size and type header,
    /// so it carries <c>meta/ilst</c> and anything beside it — a Nero <c>chpl</c> chapter list,
    /// for one, which 8 of those 55 files have. <c>chpl</c> holds timestamps rather than byte
    /// offsets, so it survives being copied onto a re-encode of the same audio; a caller that
    /// changes the duration must not use this.
    /// </para>
    /// </remarks>
    public byte[]? VerbatimUdta { get; init; }
}

/// <summary>The tags this writer knows how to put in an <c>ilst</c> box.</summary>
public sealed class Mp4AudioTags
{
    public string? Title { get; init; }
    public string? Artist { get; init; }
    public string? Album { get; init; }
    public string? AlbumArtist { get; init; }
    public string? Composer { get; init; }
    public string? Genre { get; init; }
    public string? Comment { get; init; }
    public int? Year { get; init; }
    public int? TrackNumber { get; init; }
    public int? TrackCount { get; init; }
    public int? DiscNumber { get; init; }
    public int? DiscCount { get; init; }
    public byte[]? CoverArt { get; init; }
    public string? CoverArtMimeType { get; init; }
}

/// <summary>
/// Writes one audio track into a .m4a file: <c>ftyp</c>, the packets in a single <c>mdat</c>,
/// then <c>moov</c> with the sample table the packets produced.
/// </summary>
/// <remarks>
/// The output stream must be seekable, because <c>mdat</c>'s size is only known once the last
/// packet has been written and is patched in at the end.
/// </remarks>
public sealed class Mp4AudioWriter
{
    private readonly Stream output;
    private readonly Mp4AudioTrack track;

    // One entry per packet, which is what stsz carries, and the frame lengths that stts groups.
    private readonly List<int> sampleSizes = [];
    private readonly List<int> sampleDurations = [];

    private long mdatHeaderPosition = -1;
    private long mdatDataPosition = -1;
    private long totalSamples;
    private bool started;
    private bool finished;

    public Mp4AudioWriter(Stream output, Mp4AudioTrack track)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(track);

        if (!output.CanSeek)
        {
            throw new ArgumentException(
                "An .m4a is written with its sample table at the end, so the stream must be "
              + "seekable to patch the mdat size.", nameof(output));
        }
        if (track.CodecConfiguration.Length == 0 && track.CodecConfigurationFactory is null)
        {
            throw new ArgumentException(
                "The codec configuration box is empty and no factory was given to build one at "
              + "finish. A sample entry without it names a codec and says nothing about how to "
              + "decode it, which every reader treats as a broken file.", nameof(track));
        }
        if (track.SampleEntryType.Length != 4)
            throw new ArgumentException("A sample entry type is four characters.", nameof(track));

        this.output = output;
        this.track = track;
    }

    /// <summary>Total audio samples (per channel) written so far.</summary>
    public long TotalSamples => totalSamples;

    /// <summary>
    /// The same as <see cref="Mp4AudioTrack.PresentedSamples"/>, for a caller that knows only when
    /// everything is encoded. It counts over the track's.
    /// </summary>
    public long? PresentedSamples { get; set; }

    /// <summary>Writes <c>ftyp</c> and opens <c>mdat</c>.</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (started) throw new InvalidOperationException("The writer has already been started.");

        var ftyp = new MemoryStream();
        WriteFourCc(ftyp, "M4A ");               // major brand
        WriteUInt32(ftyp, 0x200);                // minor version, as iTunes writes it
        WriteFourCc(ftyp, "M4A ");
        WriteFourCc(ftyp, "mp42");
        WriteFourCc(ftyp, "isom");
        await WriteBoxAsync("ftyp", ftyp.ToArray(), cancellationToken);

        mdatHeaderPosition = output.Position;
        var placeholder = new byte[8];
        WriteFourCcAt(placeholder, 4, "mdat");   // size stays zero until FinishAsync patches it
        await output.WriteAsync(placeholder, cancellationToken);
        mdatDataPosition = output.Position;

        started = true;
    }

    /// <summary>
    /// Appends one coded packet and records its size and the number of audio samples it carries.
    /// </summary>
    public async Task WriteSampleAsync(ReadOnlyMemory<byte> packet, int sampleCount,
        CancellationToken cancellationToken = default)
    {
        if (!started || finished)
            throw new InvalidOperationException("The writer is not open for samples.");
        if (packet.Length == 0)
            throw new ArgumentException("An empty packet has no place in a sample table.", nameof(packet));
        if (sampleCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleCount), sampleCount,
                "A packet carries at least one audio sample.");

        await output.WriteAsync(packet, cancellationToken);
        sampleSizes.Add(packet.Length);
        sampleDurations.Add(sampleCount);
        totalSamples += sampleCount;
    }

    /// <summary>Patches <c>mdat</c>'s size and writes <c>moov</c>.</summary>
    public async Task FinishAsync(CancellationToken cancellationToken = default)
    {
        if (!started) throw new InvalidOperationException("The writer was never started.");
        if (finished) return;
        finished = true;

        long mdatBytes = output.Position - mdatHeaderPosition;
        if (mdatBytes > uint.MaxValue)
        {
            throw new NotSupportedException(
                "The audio exceeds 4 GB, which needs a 64-bit mdat this writer does not emit.");
        }

        long end = output.Position;
        output.Position = mdatHeaderPosition;
        var size = new byte[4];
        WriteUInt32At(size, 0, (uint)mdatBytes);
        await output.WriteAsync(size, cancellationToken);
        output.Position = end;

        await WriteBoxAsync("moov", BuildMoov(), cancellationToken);
        await output.FlushAsync(cancellationToken);
    }

    // ── moov ────────────────────────────────────────────────────────────────────

    private byte[] BuildMoov()
    {
        var moov = new MemoryStream();
        WriteBox(moov, "mvhd", BuildMvhd());
        WriteBox(moov, "trak", BuildTrak());
        // A verbatim box wins over the model, because a caller that supplies one is carrying
        // atoms this writer cannot name and would otherwise lose. See Mp4AudioTrack.VerbatimUdta.
        if (track.VerbatimUdta is { Length: > 0 })
        {
            WriteBox(moov, "udta", track.VerbatimUdta);
        }
        else if (track.Tags != null)
        {
            byte[] udta = BuildUdta(track.Tags);
            if (udta.Length > 0) WriteBox(moov, "udta", udta);
        }
        return moov.ToArray();
    }

    private byte[] BuildMvhd()
    {
        var b = new MemoryStream();
        WriteUInt32(b, 0);                                  // version 0, no flags
        WriteUInt32(b, 0);                                  // creation time
        WriteUInt32(b, 0);                                  // modification time
        WriteUInt32(b, (uint)track.SampleRate);             // timescale: one tick per sample
        WriteUInt32(b, (uint)PresentationSamples);          // duration AFTER the edit list
        WriteUInt32(b, 0x00010000);                         // rate 1.0
        WriteUInt16(b, 0x0100);                             // volume 1.0
        WriteUInt16(b, 0);                                  // reserved
        WriteUInt32(b, 0);
        WriteUInt32(b, 0);
        WriteUnityMatrix(b);
        for (int i = 0; i < 6; i++) WriteUInt32(b, 0);      // predefined
        WriteUInt32(b, 2);                                  // next track id
        return b.ToArray();
    }

    private byte[] BuildTrak()
    {
        var trak = new MemoryStream();
        WriteBox(trak, "tkhd", BuildTkhd());

        // BETWEEN tkhd AND mdia, which is where FFmpeg's mov_write_track_tag puts it and where
        // a reference .m4a has it. Only when there is priming to trim - see EncoderDelaySamples.
        // AN EDIT LIST IS NEEDED FOR EITHER TRIM, not only for priming. The condition used to be
        // the delay alone, which was right while the only caller was an encoder; a trimmed track
        // can have no priming at all and still need to stop before its last frame ends, and
        // without the box that end trim simply would not be written.
        if (track.EncoderDelaySamples > 0 || PresentationSamples < totalSamples)
            WriteBox(trak, "edts", BuildEdts());

        WriteBox(trak, "mdia", BuildMdia());
        return trak.ToArray();
    }

    private byte[] BuildTkhd()
    {
        var b = new MemoryStream();
        WriteUInt32(b, 0x0000_0007);                        // version 0; enabled, in movie, in preview
        WriteUInt32(b, 0);                                  // creation time
        WriteUInt32(b, 0);                                  // modification time
        WriteUInt32(b, 1);                                  // track id
        WriteUInt32(b, 0);                                  // reserved
        WriteUInt32(b, (uint)PresentationSamples);          // duration, in the movie timescale
        WriteUInt32(b, 0);
        WriteUInt32(b, 0);
        WriteUInt16(b, 0);                                  // layer
        WriteUInt16(b, 0);                                  // alternate group
        WriteUInt16(b, 0x0100);                             // volume 1.0
        WriteUInt16(b, 0);                                  // reserved
        WriteUnityMatrix(b);
        WriteUInt32(b, 0);                                  // width
        WriteUInt32(b, 0);                                  // height
        return b.ToArray();
    }

    /// <summary>
    /// How long the track presents for, which is what it holds minus the priming an edit list
    /// trims away.
    /// </summary>
    /// <remarks>
    /// <c>mdhd</c> keeps the UNTRIMMED count, because the media really does contain those
    /// samples and a decoder has to decode them; <c>mvhd</c> and <c>tkhd</c> take this one,
    /// because that is what the track plays for. FFmpeg's reference file says the same thing in
    /// its own timescales: <c>mdhd</c> duration 89,224 for a 2-second 44.1 kHz input, against
    /// <c>mvhd</c> and <c>tkhd</c> durations of exactly 2,000 at its 1,000-tick movie timescale.
    /// 89,224 is 88,200 plus 1,024.
    /// </remarks>
    private long PresentationSamples
    {
        get
        {
            long afterPriming = Math.Max(0, totalSamples - track.EncoderDelaySamples);

            return (PresentedSamples ?? track.PresentedSamples) is long stated
                ? Math.Clamp(stated, 0, afterPriming)
                : afterPriming;
        }
    }

    /// <summary>
    /// <c>mov_write_edts_tag</c>: one edit that starts the presentation past the priming.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Version 0, no flags, exactly one entry, verified field for field against what
    /// <c>ffmpeg -c:a aac</c> writes: <c>segment_duration</c> in the MOVIE timescale,
    /// <c>media_time</c> in the MEDIA timescale, and a fixed-point <c>media_rate</c> of
    /// <c>0x00010000</c>, which is 1.0.
    /// </para>
    /// <para>
    /// <b>The two timescales are genuinely different fields even though they are equal here.</b>
    /// This writer uses the sample rate for both, so one number serves; FFmpeg's muxer uses 1,000
    /// for the movie and the sample rate for the media, which is what lets its reference file
    /// show the distinction (2,000 against 1,024). Writing <c>media_time</c> in the movie
    /// timescale would be right by accident here and wrong the moment the movie timescale
    /// changes, so the two are commented rather than merged.
    /// </para>
    /// <para>
    /// FFmpeg's second, empty edit - <c>media_time</c> of -1 - is for a POSITIVE presentation
    /// delay, where playback starts late. Encoder priming is the opposite case: it discards from
    /// the front, so there is one entry and never two.
    /// </para>
    /// </remarks>
    private byte[] BuildEdts()
    {
        var elst = new MemoryStream();
        WriteUInt32(elst, 0);                               // version 0, no flags
        WriteUInt32(elst, 1);                               // entry count
        WriteUInt32(elst, (uint)PresentationSamples);       // segment_duration, movie timescale
        WriteUInt32(elst, (uint)track.EncoderDelaySamples); // media_time, MEDIA timescale
        WriteUInt32(elst, 0x00010000);                      // media_rate 1.0, 16.16 fixed point

        var edts = new MemoryStream();
        WriteBox(edts, "elst", elst.ToArray());
        return edts.ToArray();
    }

    private byte[] BuildMdia()
    {
        var mdia = new MemoryStream();

        var mdhd = new MemoryStream();
        WriteUInt32(mdhd, 0);                               // version 0, no flags
        WriteUInt32(mdhd, 0);                               // creation time
        WriteUInt32(mdhd, 0);                               // modification time
        WriteUInt32(mdhd, (uint)track.SampleRate);          // timescale
        WriteUInt32(mdhd, (uint)totalSamples);              // duration
        WriteUInt16(mdhd, 0x55C4);                          // language: packed "und"
        WriteUInt16(mdhd, 0);                               // predefined
        WriteBox(mdia, "mdhd", mdhd.ToArray());

        var hdlr = new MemoryStream();
        WriteUInt32(hdlr, 0);                               // version 0, no flags
        WriteUInt32(hdlr, 0);                               // predefined
        WriteFourCc(hdlr, "soun");                          // handler type
        WriteUInt32(hdlr, 0);
        WriteUInt32(hdlr, 0);
        WriteUInt32(hdlr, 0);                               // reserved
        WriteNullTerminated(hdlr, "SoundHandler");
        WriteBox(mdia, "hdlr", hdlr.ToArray());

        WriteBox(mdia, "minf", BuildMinf());
        return mdia.ToArray();
    }

    private byte[] BuildMinf()
    {
        var minf = new MemoryStream();

        var smhd = new MemoryStream();
        WriteUInt32(smhd, 0);                               // version 0, no flags
        WriteUInt16(smhd, 0);                               // balance
        WriteUInt16(smhd, 0);                               // reserved
        WriteBox(minf, "smhd", smhd.ToArray());

        // The media is in this file, which a self-contained 'url ' entry says by its flags.
        var url = new MemoryStream();
        WriteUInt32(url, 0x0000_0001);
        var dref = new MemoryStream();
        WriteUInt32(dref, 0);                               // version 0, no flags
        WriteUInt32(dref, 1);                               // one entry
        WriteBox(dref, "url ", url.ToArray());
        var dinf = new MemoryStream();
        WriteBox(dinf, "dref", dref.ToArray());
        WriteBox(minf, "dinf", dinf.ToArray());

        WriteBox(minf, "stbl", BuildStbl());
        return minf.ToArray();
    }

    private byte[] BuildStbl()
    {
        var stbl = new MemoryStream();

        // stsd: one version 0 audio sample entry, with the codec's configuration box inside it.
        var entry = new MemoryStream();
        for (int i = 0; i < 6; i++) entry.WriteByte(0);     // reserved
        WriteUInt16(entry, 1);                              // data reference index
        WriteUInt16(entry, 0);                              // version
        WriteUInt16(entry, 0);                              // revision
        WriteUInt32(entry, 0);                              // vendor
        WriteUInt16(entry, (ushort)track.Channels);
        WriteUInt16(entry, (ushort)track.SampleSizeInBits);
        WriteUInt16(entry, 0);                              // compression id
        WriteUInt16(entry, 0);                              // packet size
        // 16.16 fixed point, so a rate above 65535 cannot be expressed here. Every reader takes
        // the real rate from the configuration box; this field only has to be consistent.
        WriteUInt32(entry, (uint)(Math.Min(track.SampleRate, 65535) << 16));
        byte[] codecConfiguration = track.CodecConfigurationFactory is null
            ? track.CodecConfiguration
            : track.CodecConfigurationFactory(
                new Mp4AudioStreamTotals(
                    TotalBytes: sampleSizes.Count == 0 ? 0 : sampleSizes.Sum(s => (long)s),
                    TotalSamples: totalSamples,
                    LargestSample: sampleSizes.Count == 0 ? 0 : sampleSizes.Max()));

        if (codecConfiguration.Length == 0)
        {
            throw new InvalidOperationException(
                "The codec configuration factory returned an empty box, so the sample entry "
              + "would name a codec and say nothing about how to decode it.");
        }

        entry.Write(codecConfiguration);

        var stsd = new MemoryStream();
        WriteUInt32(stsd, 0);                               // version 0, no flags
        WriteUInt32(stsd, 1);                               // one entry
        WriteBox(stsd, track.SampleEntryType, entry.ToArray());
        WriteBox(stbl, "stsd", stsd.ToArray());

        // stts: runs of equal frame length. A ripped track is one run plus a shorter last frame.
        var runs = new List<(int Count, int Duration)>();
        foreach (int d in sampleDurations)
        {
            if (runs.Count > 0 && runs[^1].Duration == d)
                runs[^1] = (runs[^1].Count + 1, d);
            else
                runs.Add((1, d));
        }
        var stts = new MemoryStream();
        WriteUInt32(stts, 0);
        WriteUInt32(stts, (uint)runs.Count);
        foreach ((int count, int duration) in runs)
        {
            WriteUInt32(stts, (uint)count);
            WriteUInt32(stts, (uint)duration);
        }
        WriteBox(stbl, "stts", stts.ToArray());

        // One chunk holding every packet, which is what a single contiguous mdat is.
        var stsc = new MemoryStream();
        WriteUInt32(stsc, 0);
        WriteUInt32(stsc, 1);                               // one entry
        WriteUInt32(stsc, 1);                               // first chunk
        WriteUInt32(stsc, (uint)Math.Max(sampleSizes.Count, 1));
        WriteUInt32(stsc, 1);                               // sample description index
        WriteBox(stbl, "stsc", stsc.ToArray());

        var stsz = new MemoryStream();
        WriteUInt32(stsz, 0);
        WriteUInt32(stsz, 0);                               // sizes vary, so they are listed
        WriteUInt32(stsz, (uint)sampleSizes.Count);
        foreach (int s in sampleSizes) WriteUInt32(stsz, (uint)s);
        WriteBox(stbl, "stsz", stsz.ToArray());

        var stco = new MemoryStream();
        WriteUInt32(stco, 0);
        WriteUInt32(stco, 1);                               // one chunk
        WriteUInt32(stco, (uint)mdatDataPosition);
        WriteBox(stbl, "stco", stco.ToArray());

        return stbl.ToArray();
    }

    // ── tags ────────────────────────────────────────────────────────────────────

    private static byte[] BuildUdta(Mp4AudioTags tags)
    {
        var ilst = new MemoryStream();

        AddText(ilst, "©nam", tags.Title);
        AddText(ilst, "©ART", tags.Artist);
        AddText(ilst, "©alb", tags.Album);
        AddText(ilst, "aART", tags.AlbumArtist);
        AddText(ilst, "©wrt", tags.Composer);
        AddText(ilst, "©gen", tags.Genre);
        AddText(ilst, "©cmt", tags.Comment);
        AddText(ilst, "©day", tags.Year?.ToString());

        if (tags.TrackNumber.HasValue)
            AddPair(ilst, "trkn", tags.TrackNumber.Value, tags.TrackCount ?? 0);
        if (tags.DiscNumber.HasValue)
            AddPair(ilst, "disk", tags.DiscNumber.Value, tags.DiscCount ?? 0);

        if (tags.CoverArt is { Length: > 0 })
        {
            // 13 is JPEG and 14 is PNG, which are the only two iTunes recognises.
            int flag = (tags.CoverArtMimeType ?? "image/jpeg").Contains("png",
                StringComparison.OrdinalIgnoreCase) ? 14 : 13;
            AddData(ilst, "covr", flag, tags.CoverArt);
        }

        if (ilst.Length == 0) return [];

        var meta = new MemoryStream();
        WriteUInt32(meta, 0);                               // version 0, no flags
        // The metadata handler, byte for byte as ffmpeg's mov muxer writes it.
        WriteUInt32(meta, 33);
        WriteFourCc(meta, "hdlr");
        WriteUInt32(meta, 0);                               // version 0, no flags
        WriteUInt32(meta, 0);                               // predefined
        WriteFourCc(meta, "mdir");
        WriteFourCc(meta, "appl");
        WriteUInt32(meta, 0);
        WriteUInt32(meta, 0);
        meta.WriteByte(0);
        WriteBox(meta, "ilst", ilst.ToArray());

        var udta = new MemoryStream();
        WriteBox(udta, "meta", meta.ToArray());
        return udta.ToArray();
    }

    private static void AddText(Stream ilst, string type, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        AddData(ilst, type, 1, Encoding.UTF8.GetBytes(value));   // 1: UTF-8 text
    }

    private static void AddPair(Stream ilst, string type, int number, int total)
    {
        var payload = new byte[8];
        payload[2] = (byte)(number >> 8);
        payload[3] = (byte)number;
        payload[4] = (byte)(total >> 8);
        payload[5] = (byte)total;
        AddData(ilst, type, 0, payload);                         // 0: implicit, a binary pair
    }

    private static void AddData(Stream ilst, string type, int typeFlag, byte[] payload)
    {
        var data = new MemoryStream();
        data.WriteByte(0);                                       // version
        data.WriteByte((byte)(typeFlag >> 16));
        data.WriteByte((byte)(typeFlag >> 8));
        data.WriteByte((byte)typeFlag);
        WriteUInt32(data, 0);                                    // locale
        data.Write(payload);

        var item = new MemoryStream();
        WriteBox(item, "data", data.ToArray());
        WriteBox(ilst, type, item.ToArray());
    }

    // ── box plumbing ────────────────────────────────────────────────────────────

    private async Task WriteBoxAsync(string type, byte[] content, CancellationToken cancellationToken)
    {
        var header = new byte[8];
        WriteUInt32At(header, 0, (uint)(8 + content.Length));
        WriteFourCcAt(header, 4, type);
        await output.WriteAsync(header, cancellationToken);
        await output.WriteAsync(content, cancellationToken);
    }

    private static void WriteBox(Stream s, string type, byte[] content)
    {
        WriteUInt32(s, (uint)(8 + content.Length));
        WriteFourCc(s, type);
        s.Write(content);
    }

    private static void WriteUInt32(Stream s, uint v)
    {
        s.WriteByte((byte)(v >> 24));
        s.WriteByte((byte)(v >> 16));
        s.WriteByte((byte)(v >> 8));
        s.WriteByte((byte)v);
    }

    private static void WriteUInt16(Stream s, ushort v)
    {
        s.WriteByte((byte)(v >> 8));
        s.WriteByte((byte)v);
    }

    private static void WriteUInt32At(byte[] a, int at, uint v)
    {
        a[at] = (byte)(v >> 24);
        a[at + 1] = (byte)(v >> 16);
        a[at + 2] = (byte)(v >> 8);
        a[at + 3] = (byte)v;
    }

    /// <summary>
    /// A four-character code is four BYTES, which is why the box types here are written through
    /// Latin-1 rather than UTF-8: the iTunes tag types begin with the copyright sign, and UTF-8
    /// would spend two bytes on it and shift the whole box.
    /// </summary>
    private static void WriteFourCc(Stream s, string type)
    {
        foreach (char c in type) s.WriteByte((byte)c);
    }

    private static void WriteFourCcAt(byte[] a, int at, string type)
    {
        for (int i = 0; i < type.Length; i++) a[at + i] = (byte)type[i];
    }

    private static void WriteNullTerminated(Stream s, string value)
    {
        foreach (byte b in Encoding.UTF8.GetBytes(value)) s.WriteByte(b);
        s.WriteByte(0);
    }

    private static void WriteUnityMatrix(Stream s)
    {
        WriteUInt32(s, 0x00010000); WriteUInt32(s, 0); WriteUInt32(s, 0);
        WriteUInt32(s, 0); WriteUInt32(s, 0x00010000); WriteUInt32(s, 0);
        WriteUInt32(s, 0); WriteUInt32(s, 0); WriteUInt32(s, 0x40000000);
    }
}
