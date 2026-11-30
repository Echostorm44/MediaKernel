// MediaKernel - MP4/iTunes Atoms Metadata Parser
// Parses metadata from MP4, M4A, M4V, MOV files (iTunes-style atoms)

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using MediaKernel.Core.Demuxers;

namespace MediaKernel.Core.Metadata;

// THE TWO PARSERS THAT USED TO LIVE HERE ARE GONE. Mp4MetadataParser and AsfMetadataParser
// were written from the format documentation rather than from FFmpeg, and the translations in
// MovMetadata.cs and AsfMetadata.cs replaced them. The MP4 one held the 0xA9 bug: it compared
// atom types as ASCII strings, which maps the copyright sign to '?', so none of the iTunes
// atoms could ever match and 54 real audiobooks read with no title and no author.
//
// They are deleted rather than left in place because nothing called either of them once the
// unknown-extension fallback below was moved onto the translations - and an unreachable rival
// mapping is the thing most likely to be picked up again by mistake. The two tests that
// covered them asserted only that parsing nothing returns a non-null object, which any method
// returning an empty object satisfies, so they went with them.

/// <summary>
/// Unified metadata reader that detects file format and uses appropriate parser.
/// </summary>
public sealed class MetadataReader
{
    private readonly Id3TagParser id3Parser = new();

    /// <summary>
    /// Read metadata from a file.
    /// </summary>
    public MediaMetadata ReadFromFile(string filePath)
    {
        string extension = Path.GetExtension(filePath).ToLowerInvariant();

        using var stream = File.OpenRead(filePath);
        return ReadFromStream(stream, extension);
    }

    /// <summary>
    /// Read metadata from a stream with format hint.
    /// </summary>
    public MediaMetadata ReadFromStream(Stream stream, string extension)
    {
        return extension switch
        {
            ".mp3" => ParseMp3(stream),
            ".flac" => ParseFlac(stream),
            ".ogg" or ".oga" => ParseOgg(stream),
            ".opus" => ParseOpus(stream),
            ".m4a" or ".m4b" or ".m4p" or ".mp4" or ".m4v" or ".mov" => ParseMov(stream),
            ".wma" or ".wmv" or ".asf" => ParseAsf(stream),
            ".mka" or ".mkv" or ".webm" or ".mk3d" => ParseMatroska(stream),
            ".wav" or ".wave" or ".aif" or ".aiff" or ".aifc" => ParseRiffAiff(stream),

            // The APE-tagged formats, and they do NOT share an ordering - see the table at the top
            // of ApeTag.cs. ape.c reads no ID3v1 at all; wvdec.c and mpc.c read it only if the APE
            // tag left the dictionary empty; tta.c reads ID3v1 first and then lets APE overwrite
            // it. One method per ordering rather than one method with a flag, because the orderings
            // are the behaviour being ported.
            ".ape" => ParseApeOnly(stream),
            ".wv" or ".mpc" or ".mp+" or ".mpp" => ParseApeThenId3v1(stream),
            ".tta" => ParseId3v1ThenApe(stream),
            ".aac" or ".adts" => ParseAdtsAac(stream),

            // DSF. The tag is an ordinary ID3v2 block, but it is NOT at the start of the file and
            // not at the end either: the DSD header carries an absolute offset to it, so it
            // cannot be found by either of the usual means.
            ".dsf" => ParseDsf(stream),

            // SHORTEN HAS NO TAG MECHANISM AT ALL, and saying so explicitly is the point.
            // `ff_shorten_demuxer` sets no FF_INFMT_FLAG_ID3V2_AUTO, calls neither
            // `ff_id3v1_read` nor `ff_ape_parse_tag`, and reads its header through
            // `ff_raw_audio_read_header` - so ffprobe reports nothing for a .shn whatever is
            // appended to it, which TestMedia/luckynight.shn confirms. Without this case the
            // file fell through to TryAllParsers, which tries ID3v1 among others and would
            // report a tag the oracle says is not there. Inventing metadata is the same defect
            // as losing it, and it is the one the MP3-plus-APE correction was about.
            ".shn" => new MediaMetadata(),

            _ => TryAllParsers(stream)
        };
    }

    /// <summary>
    /// MP4 and friends, through the translation of libavformat/mov.c's metadata half.
    /// </summary>
    /// <remarks>
    /// Mp4MetadataParser - the earlier parser - is no longer on this path. It compared atom types
    /// as ASCII strings, which maps the copyright sign to '?', so none of the iTunes atoms could
    /// ever match and every title, artist, album, composer, genre and date in an iTunes-written
    /// file read back as null.
    /// </remarks>
    private MediaMetadata ParseMov(Stream stream)
    {
        var metadata = new MediaMetadata();

        if (!MovMetadata.TryRead(stream, out MovMetadata.MovTags tags))
            return metadata;

        CanonicalTags.Apply(tags.Tags, metadata);
        metadata.AlbumArt ??= tags.AttachedPicture;
        metadata.AlbumArtMimeType ??= tags.AttachedPictureMimeType;

        return metadata;
    }

    /// <summary>
    /// MP3, in the order mp3dec.c reads tags: ID3v2, and ID3v1 only if that found nothing at all.
    /// </summary>
    /// <remarks>
    /// TWO CORRECTIONS TO WHAT THIS USED TO DO, both of them about precedence rather than parsing.
    ///
    /// It read NO ID3v1 at all, so a file whose only tag is the 128-byte trailing block read back
    /// empty - and "zero output is a failure, never a pass". Now it reads one, under ffmpeg's own
    /// condition: `mp3dec.c:401` is `if (!av_dict_count(s->metadata)) ff_id3v1_read(s)`, so the
    /// trailing tag is consulted only when nothing was found above it. Not merged field by field -
    /// an ID3v2 tag carrying nothing but an encoder name suppresses a fully populated ID3v1 tag,
    /// and that is ffmpeg's behaviour, not an accident of ordering.
    ///
    /// It also read APE tags and merged them in, which ffmpeg's MP3 demuxer does not do at all:
    /// `ff_ape_parse_tag` is called from ape.c, mpc.c, mpc8.c, tta.c, wvdec.c, rka.c, takdec.c and
    /// aacdec.c, and mp3dec.c never mentions it. Measured rather than argued: an MP3 with a valid
    /// APE tag appended reports NO tags whatsoever through ffprobe, so reading one made us invent
    /// metadata the oracle says is not there. The row `mp3-ape-ignored` holds this, and its
    /// expectation is an absence.
    ///
    /// The cost of that second correction is real and worth stating: foobar2000 and friends do
    /// write APE tags onto MP3s, and such a file now reads as untagged here exactly as it does in
    /// ffmpeg. If Sweet ever wants them, it should be an explicit opt-in that says it is going
    /// beyond ffmpeg, not a silent merge that makes the gate unanswerable.
    /// </remarks>
    private MediaMetadata ParseMp3(Stream stream)
    {
        var metadata = new MediaMetadata();

        stream.Position = 0;
        if (Id3v2Metadata.TryRead(stream, out Id3v2Metadata.Id3Tags id3))
        {
            CanonicalTags.Apply(id3.Tags, metadata);
            metadata.AlbumArt ??= id3.AttachedPicture;
            metadata.AlbumArtMimeType ??= id3.AttachedPictureMimeType;
        }

        if (!FoundAnything(metadata) && Id3v1.TryRead(stream, out Id3v1Tags id3v1))
            CanonicalTags.Apply(id3v1.Tags, metadata);

        return metadata;
    }

    /// <summary>
    /// DSF: an ID3v2 tag at the absolute offset the DSD header names.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The offset is the whole difference from <see cref="ParseMp3"/>.</b> A DSF has no
    /// metadata chunk of its own, and its ID3v2 block is neither at the start of the file nor at
    /// the end — it is wherever the header's pointer says, after the audio. So neither of the two
    /// usual searches finds it, which is why a <c>.dsf</c> read nothing at all before this case
    /// existed: it fell through to the try-everything path, which looks in both of the places the
    /// tag is not.
    /// </para>
    /// <para>
    /// Worth having rather than cosmetic: the sample files here carry title, artist, album, album
    /// artist, genre, composer and a comment, plus cover art, and a DSD library with no tags is
    /// not a library.
    /// </para>
    /// <para>
    /// The offset is read directly rather than through <c>DsfDemuxer</c>, because this assembly's
    /// metadata layer does not depend on the demuxers and a sixteen-byte header read is not worth
    /// inverting that for. The two must agree about the field, which is why both name it.
    /// </para>
    /// </remarks>
    private MediaMetadata ParseDsf(Stream stream)
    {
        var metadata = new MediaMetadata();

        // DSD chunk: "DSD " (4), chunk size (8), total file size (8), then the ID3 offset (8).
        Span<byte> header = stackalloc byte[28];

        stream.Position = 0;
        if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length)
            return metadata;

        if (header[0] != (byte)'D' || header[1] != (byte)'S'
            || header[2] != (byte)'D' || header[3] != (byte)' ')
        {
            return metadata;
        }

        long id3Position = BinaryPrimitives.ReadInt64LittleEndian(header[20..]);

        // Zero means the file names no tag, which is legal and common.
        if (id3Position <= 0 || !stream.CanSeek || id3Position >= stream.Length)
            return metadata;

        stream.Position = id3Position;

        if (Id3v2Metadata.TryRead(stream, out Id3v2Metadata.Id3Tags id3))
        {
            CanonicalTags.Apply(id3.Tags, metadata);
            metadata.AlbumArt ??= id3.AttachedPicture;
            metadata.AlbumArtMimeType ??= id3.AttachedPictureMimeType;
        }

        return metadata;
    }

    /// <summary>
    /// Matroska, through the demuxer's own header walk.
    /// </summary>
    /// <remarks>
    /// THE ONE FORMAT HERE WHOSE TAGS LIVE IN THE DEMUXER rather than in a parser of their own,
    /// and it is the demuxer's for a reason: Matroska's Tags element is one child of a Segment
    /// among a dozen, found by the same EBML walk that finds Tracks and Chapters, and
    /// <see cref="ChapterReader"/> already reaches Matroska's chapters the same way. A second
    /// EBML walk written here would be a second place to get the variable-length element sizes
    /// wrong.
    ///
    /// The cost is that this constructs a demuxer where every other branch parses bytes, which
    /// means it parses Tracks and Cues it has no use for. That is what the real
    /// <see cref="MediaScanner"/> path does anyway - it opens the container to get a duration -
    /// so a library scan pays for it once, not twice.
    /// </remarks>
    private static MediaMetadata ParseMatroska(Stream stream)
    {
        var metadata = new MediaMetadata();

        stream.Position = 0;
        var demuxer = new MatroskaDemuxer(stream);
        if (!demuxer.Initialize())
            return metadata;

        CanonicalTags.Apply(demuxer.FileTags, metadata);
        return metadata;
    }

    /// <summary>
    /// Whether a reader found anything at all, standing in for <c>av_dict_count(s->metadata)</c>.
    /// </summary>
    /// <remarks>
    /// ffmpeg's test is on the dictionary's ENTRY COUNT, not on any particular field, so a tag
    /// with only an obscure key in it still counts. The nearest thing here is "any field set or
    /// any custom tag kept", which is why this asks about the whole object rather than the title.
    /// Art alone counts too: an ID3v2 tag containing nothing but an APIC frame is a non-empty
    /// dictionary in ffmpeg and must suppress the trailing tag here as well.
    /// </remarks>
    private static bool FoundAnything(MediaMetadata m) =>
        m.Title is not null || m.Artist is not null || m.Album is not null ||
        m.AlbumArtist is not null || m.Composer is not null || m.Genre is not null ||
        m.Year is not null || m.Comment is not null || m.Lyrics is not null ||
        m.Copyright is not null || m.Encoder is not null || m.AlbumArt is not null ||
        m.ReplayGainTrack is not null || m.ReplayGainAlbum is not null ||
        m.TrackNumber != 0 || m.TrackTotal != 0 || m.DiscNumber != 0 || m.DiscTotal != 0 ||
        m.CustomTags.Count > 0;

    /// <summary>
    /// How long a leading ID3v2 tag is, or zero when the file does not start with one.
    /// </summary>
    /// <remarks>
    /// FIVE DEMUXERS READ A TAG THEY HAVE NO CHUNK OR BLOCK FOR. `avformat_open_input` calls
    /// `ff_id3v2_read_dict` before `read_header` for every format carrying
    /// <c>FF_INFMT_FLAG_ID3V2_AUTO</c> - aacdec.c, flacdec.c, mp3dec.c, tta.c and wavdec.c - so an
    /// ID3v2 tag glued onto the front of a FLAC or a TTA is read even though neither format has
    /// anywhere to put one. Two consequences, and both are ffmpeg's behaviour rather than a
    /// choice made here:
    ///
    /// <list type="number">
    /// <item>The tag has to be SKIPPED to find the format's own header. A FLAC whose <c>fLaC</c>
    /// signature is 154 bytes in read back as untagged before this existed, because the signature
    /// check at offset zero failed and the parser returned an empty object.</item>
    /// <item>Its tags are used ONLY IF the container's own are empty. `demux.c:329` is
    /// `if (!s->metadata) s->metadata = si->id3v2_meta;` with an `else` that frees them and logs
    /// "Discarding ID3 tags because more suitable tags were found" - so a FLAC carrying both a
    /// Vorbis comment and a leading ID3v2 reports the Vorbis comment alone, even for fields only
    /// the ID3v2 has. Measured, not read: ffmpeg's own FLAC muxer writes an ENCODER comment, so
    /// an ordinary ffmpeg-written FLAC with a tag prepended reports nothing from that tag, and it
    /// takes a `-fflags +bitexact` FLAC - no Vorbis comment at all - to see the other branch.</item>
    /// </list>
    ///
    /// WAV is in that list and is nonetheless NOT handled here, because the format refuses the
    /// file first: `wav_read_header` rejects anything whose RIFF chunk does not start at zero with
    /// "invalid start code ID3[3] in RIFF header", so a WAV with a prepended tag does not open in
    /// ffmpeg at all and has no tags to agree about. A WAV's ID3v2 lives in an <c>id3 </c> chunk
    /// instead, which <see cref="RiffAiffMetadata"/> reads.
    /// </remarks>
    private static int LeadingId3v2Length(Stream stream)
    {
        stream.Position = 0;

        Span<byte> header = stackalloc byte[Demuxers.Id3v2.HeaderSize];
        if (stream.Read(header) < header.Length || !Demuxers.Id3v2.Match(header))
            return 0;

        int length = Demuxers.Id3v2.TagLen(header);
        return length > 0 && length < stream.Length ? length : 0;
    }

    /// <summary>
    /// Applies a leading ID3v2 tag's contents, under ffmpeg's condition: only if nothing else was
    /// found. See <see cref="LeadingId3v2Length"/>.
    /// </summary>
    private static void ApplyLeadingId3v2(Stream stream, MediaMetadata metadata)
    {
        if (FoundAnything(metadata))
            return;

        stream.Position = 0;
        if (!Id3v2Metadata.TryRead(stream, out Id3v2Metadata.Id3Tags id3))
            return;

        CanonicalTags.Apply(id3.Tags, metadata);
        metadata.AlbumArt ??= id3.AttachedPicture;
        metadata.AlbumArtMimeType ??= id3.AttachedPictureMimeType;
    }

    private MediaMetadata ParseFlac(Stream stream)
    {
        var metadata = new MediaMetadata();

        if (!stream.CanSeek)
            return metadata;

        int id3Length = LeadingId3v2Length(stream);

        stream.Position = id3Length;
        Span<byte> header = stackalloc byte[4];
        if (stream.Read(header) < 4)
            return metadata;

        // Check FLAC signature
        if (header[0] != 'f' || header[1] != 'L' || header[2] != 'a' || header[3] != 'C')
            return metadata;

        // Parse metadata blocks
        while (stream.Position + 4 <= stream.Length)
        {
            Span<byte> blockHeader = stackalloc byte[4];
            if (stream.Read(blockHeader) < 4)
                break;

            bool isLast = (blockHeader[0] & 0x80) != 0;
            int blockType = blockHeader[0] & 0x7F;
            int blockSize = (blockHeader[1] << 16) | (blockHeader[2] << 8) | blockHeader[3];

            if (blockSize <= 0 || stream.Position + blockSize > stream.Length)
                break;

            if (blockType == 4) // Vorbis comment
            {
                // The SAME function an Ogg or Opus file goes through, which is the point: ffmpeg
                // calls ff_vorbis_comment from flacdec.c as well as from oggparsevorbis.c, and a
                // separate FLAC implementation is a second chance to disagree about what a
                // duplicated field means. The design-era parser here kept the first value, so a
                // FLAC naming ARTIST twice read "One" where ffprobe reads "One;Two" - found by a
                // fixture written for exactly that, after the rest of the matrix was green.
                byte[] blockData = new byte[blockSize];
                stream.ReadExactly(blockData);

                var tags = new VorbisComment.VorbisTags();
                VorbisComment.FfVorbisComment(blockData, tags, parsePicture: true);
                VorbisComment.ApplyMetadataConv(tags);

                CanonicalTags.Apply(tags.Tags, metadata);
                metadata.AlbumArt ??= tags.AttachedPicture;
                metadata.AlbumArtMimeType ??= tags.AttachedPictureMimeType;
            }
            else if (blockType == 6) // Picture
            {
                byte[] blockData = new byte[blockSize];
                stream.ReadExactly(blockData);

                var tags = new VorbisComment.VorbisTags();
                VorbisComment.FfFlacParsePicture(blockData, tags);
                metadata.AlbumArt ??= tags.AttachedPicture;
                metadata.AlbumArtMimeType ??= tags.AttachedPictureMimeType;
            }
            else
            {
                stream.Position += blockSize;
            }

            if (isLast)
                break;
        }

        if (id3Length > 0)
            ApplyLeadingId3v2(stream, metadata);

        return metadata;
    }

    // ParseFlacPicture IS GONE, and it is deleted rather than left unreachable. It was a
    // hand-written FLAC PICTURE parser that nothing called: VorbisComment.FfFlacParsePicture -
    // the translation of flac_picture.c - is what ParseFlac uses, and has been for as long as
    // the comment at the top of this file has recorded the deletion of Mp4MetadataParser and
    // AsfMetadataParser for the same reason. It carried the same defect those two did, in the
    // same place: Encoding.ASCII over the MIME type. An unreachable rival mapping is the thing
    // most likely to be picked up again by mistake, and this one read a field the real path
    // does not, so anybody comparing them would have concluded the real one was missing a case.

    /// <summary>
    /// Ogg, whatever codec is inside it: the comment header is found by its signature and read by
    /// the translation of ff_vorbis_comment.
    /// </summary>
    /// <remarks>
    /// Both of these used to hand the Vorbis parser <c>ReadOnlySpan&lt;byte&gt;.Empty</c> under a
    /// comment reading "Simplified OGG parsing - would need full OGG demuxer for complete
    /// support". The demuxer had in fact existed for some time and already collected the header
    /// packets; nothing failed, because an empty span parses successfully into no tags, and no
    /// test fed either path a real file. Zero output is a failure, never a pass - and this is what
    /// that rule looks like when it is broken quietly.
    /// </remarks>
    private static MediaMetadata ParseOgg(Stream stream)
    {
        var metadata = new MediaMetadata();

        using var demuxer = new OggDemuxer(stream);
        if (!demuxer.Initialize())
            return metadata;

        var tags = new VorbisComment.VorbisTags();
        bool found = false;

        foreach (OggStream oggStream in demuxer.Streams)
        {
            foreach (byte[] packet in oggStream.HeaderPackets)
            {
                ReadOnlySpan<byte> payload = VorbisComment.CommentPayload(packet);
                if (payload.IsEmpty)
                    continue;

                VorbisComment.FfVorbisComment(payload, tags, parsePicture: true);
                found = true;
            }
        }

        if (!found)
            return metadata;

        VorbisComment.ApplyMetadataConv(tags);
        CanonicalTags.Apply(tags.Tags, metadata);
        metadata.AlbumArt ??= tags.AttachedPicture;
        metadata.AlbumArtMimeType ??= tags.AttachedPictureMimeType;

        return metadata;
    }

    /// <summary>Opus is Ogg, and the comment header carries "OpusTags" instead of "vorbis".</summary>
    private static MediaMetadata ParseOpus(Stream stream) => ParseOgg(stream);

    /// <summary>
    /// RIFF/WAVE and AIFF, which had no case in this switch at all and so fell through to
    /// TryAllParsers - and got nothing, because neither LIST/INFO nor an AIFF chunk is a shape any
    /// of those parsers knows.
    /// </summary>
    private static MediaMetadata ParseRiffAiff(Stream stream)
    {
        var metadata = new MediaMetadata();

        if (!RiffAiffMetadata.TryRead(stream, out RiffAiffMetadata.RiffTags tags))
            return metadata;

        CanonicalTags.Apply(tags.Tags, metadata);
        metadata.AlbumArt ??= tags.AttachedPicture;
        metadata.AlbumArtMimeType ??= tags.AttachedPictureMimeType;

        return metadata;
    }

    /// <summary>ASF, through the translation of asfdec_f.c's metadata half.</summary>
    private static MediaMetadata ParseAsf(Stream stream)
    {
        var metadata = new MediaMetadata();

        if (!AsfMetadata.TryRead(stream, out AsfMetadata.AsfTags tags))
            return metadata;

        CanonicalTags.Apply(tags.Tags, metadata);
        metadata.AlbumArt ??= tags.AttachedPicture;
        metadata.AlbumArtMimeType ??= tags.AttachedPictureMimeType;
        return metadata;
    }

    /// <summary>Applies an APE tag, including its cover art if it carried a binary field.</summary>
    private static void ApplyApe(ApeTags ape, MediaMetadata metadata)
    {
        CanonicalTags.Apply(ape.Tags, metadata);
        metadata.AlbumArt ??= ape.AttachedPicture;
        metadata.AlbumArtMimeType ??= ape.AttachedPictureMimeType;
    }

    /// <summary>Monkey's Audio, per ape.c: the APE tag and nothing else.</summary>
    /// <remarks>
    /// `ff_id3v1_read` is not called from ape.c at all, so a `.ape` file with an ID3v1 tag and no
    /// APE tag reads as untagged - here as in ffmpeg. UNGATED, and it cannot be otherwise: ffmpeg
    /// has no Monkey's Audio encoder, so no fixture can be generated, and there is no `.ape` file
    /// in either corpus. The ordering is the only thing that distinguishes this from
    /// <see cref="ParseApeThenId3v1"/>, and it is taken from the C rather than from a test.
    /// </remarks>
    private static MediaMetadata ParseApeOnly(Stream stream)
    {
        var metadata = new MediaMetadata();

        if (ApeTag.TryRead(stream, out ApeTags ape))
            ApplyApe(ape, metadata);

        return metadata;
    }

    /// <summary>
    /// WavPack and Musepack, per wvdec.c and mpc.c: the APE tag, then ID3v1 only if nothing was
    /// found.
    /// </summary>
    private static MediaMetadata ParseApeThenId3v1(Stream stream)
    {
        var metadata = new MediaMetadata();

        if (ApeTag.TryRead(stream, out ApeTags ape))
            ApplyApe(ape, metadata);

        if (!FoundAnything(metadata) && Id3v1.TryRead(stream, out Id3v1Tags id3v1))
            CanonicalTags.Apply(id3v1.Tags, metadata);

        return metadata;
    }

    /// <summary>
    /// True Audio, per tta.c: ID3v1 first and unconditionally, then APE - which overwrites it.
    /// </summary>
    /// <remarks>
    /// THE ONE DEMUXER THAT READS BOTH AND LETS THE SECOND WIN. tta.c calls `ff_id3v1_read` at the
    /// top of `tta_read_header` with no guard at all, then `ff_ape_parse_tag` further down, also
    /// with no guard - and `ape_tag_read_field` uses `av_dict_set` with no flags, which overwrites.
    /// So where every other format treats the two as alternatives, TTA merges them with APE on top.
    ///
    /// <see cref="CanonicalTags.Apply"/> is first-wins, so APE is applied FIRST here to give it
    /// precedence, and ID3v1 then fills only the fields APE did not carry. The order of the two
    /// calls below is therefore the reverse of the order in the C, and it has to be.
    /// </remarks>
    private static MediaMetadata ParseId3v1ThenApe(Stream stream)
    {
        var metadata = new MediaMetadata();

        if (ApeTag.TryRead(stream, out ApeTags ape))
            ApplyApe(ape, metadata);

        if (Id3v1.TryRead(stream, out Id3v1Tags id3v1))
            CanonicalTags.Apply(id3v1.Tags, metadata);

        // TTA is one of the five formats libavformat reads a LEADING ID3v2 for, and it comes last
        // here for the reason given in LeadingId3v2Length: the generic tag is used only when the
        // format's own mechanisms found nothing. An ffmpeg-written TTA always carries an APE tag
        // with at least an encoder item, so this branch is reached by a bare TTA alone.
        ApplyLeadingId3v2(stream, metadata);

        return metadata;
    }

    /// <summary>
    /// ADTS AAC, per aacdec.c: ID3v1, then APE if nothing was found, with ID3v2 over the top.
    /// </summary>
    /// <remarks>
    /// Three mechanisms and a sequencing wrinkle. `aac_read_header` calls `ff_id3v1_read`
    /// unconditionally and then `ff_ape_parse_tag` only if the dictionary is still empty - but
    /// ID3v2 is not read there at all. It arrives during PACKET reading: `adts_aac_read_packet`
    /// spots an ID3v2 header between frames, hands it to `handle_id3`, and that copies it over the
    /// top with `av_dict_copy(&s->metadata, metadata, 0)` - no flags, so it overwrites.
    ///
    /// The effect is that ID3v2 beats both, and ID3v1 or APE still supply anything ID3v2 omits.
    /// Since <see cref="CanonicalTags.Apply"/> is first-wins, ID3v2 goes on first here.
    ///
    /// Worth knowing when reading the gate: ffprobe reports what you would expect because it reads
    /// packets. A reader that only parsed the header would miss the ID3v2 tag entirely.
    /// </remarks>
    private MediaMetadata ParseAdtsAac(Stream stream)
    {
        var metadata = new MediaMetadata();

        stream.Position = 0;
        if (Id3v2Metadata.TryRead(stream, out Id3v2Metadata.Id3Tags id3v2))
        {
            CanonicalTags.Apply(id3v2.Tags, metadata);
            metadata.AlbumArt ??= id3v2.AttachedPicture;
            metadata.AlbumArtMimeType ??= id3v2.AttachedPictureMimeType;
        }

        bool id3v1Found = Id3v1.TryRead(stream, out Id3v1Tags id3v1);
        if (id3v1Found)
            CanonicalTags.Apply(id3v1.Tags, metadata);

        // `if (!av_dict_count(s->metadata))` in aacdec.c, and the dictionary it tests holds only
        // what ff_id3v1_read just put there - the ID3v2 tag has not been seen yet at that point in
        // the C. So the test is on the ID3v1 result alone, not on everything read above.
        if (!id3v1Found && ApeTag.TryRead(stream, out ApeTags ape))
            ApplyApe(ape, metadata);

        return metadata;
    }

    /// <summary>
    /// The fallback, for a file whose extension the switch above does not know. Each reader is
    /// tried in turn and the first one that finds anything wins.
    /// </summary>
    /// <remarks>
    /// THIS PATH WAS STILL CALLING THE DESIGN-ERA PARSERS, which is why it is worth a comment.
    /// Every named extension had been moved onto the translations and this branch had not, so a
    /// file the switch did not recognise got the superseded readers - and they do not merely read
    /// less, they read nothing: measured against ffprobe, an MP4 came back 0 fields of 14 and a
    /// WMA 0 of 27, every single one empty. The MP4 case is the `0xA9` bug exactly as it was,
    /// since <c>Mp4MetadataParser</c> compared atom types as ASCII strings; the title then came
    /// back null, so this method fell through to the ASF parser, which read nothing either.
    ///
    /// The branch is not reached only by contrivance. `.m4r` and `.m4p` ringtones, `.aifc`, a
    /// podcast saved with no extension at all, a file being examined mid-copy - and the only test
    /// covering it asserted "not null" on a hundred zero bytes, which a method that returns an
    /// empty object always satisfies.
    ///
    /// The order is by how cheap and how decisive each signature is: ID3v2 is a three-byte magic
    /// at offset zero, MP4 and ASF are structural, and the RIFF/AIFF reader is last because it is
    /// also the one that finds a trailing `id3 ` chunk.
    ///
    /// Nothing here rewinds the stream between attempts, and that is checked rather than hoped:
    /// every one of these readers seeks to zero itself before it reads a byte -
    /// <see cref="ParseMp3"/> and <see cref="ParseFlac"/> by assignment,
    /// <c>MovMetadata.TryRead</c> through <c>pb.Seek(0)</c>, and <c>AsfMetadata.TryRead</c> and
    /// <c>RiffAiffMetadata.TryRead</c> explicitly. A rewind was written here first and removing it
    /// changed nothing in the gate, which is the whole argument against keeping it: a line that
    /// looks load-bearing and is not costs the next reader of this method more than it saves.
    /// </remarks>
    private MediaMetadata TryAllParsers(Stream stream)
    {
        var metadata = new MediaMetadata();

        foreach (var attempt in new Func<Stream, MediaMetadata>[]
                 {
                     ParseMp3, ParseMov, ParseAsf, ParseFlac, ParseOgg, ParseRiffAiff,
                 })
        {
            MediaMetadata found;
            try
            {
                found = attempt(stream);
            }
            catch (Exception)
            {
                // A reader handed bytes that are not its format may throw rather than decline,
                // and in a fallback that tries six of them in turn, "this is not mine" is the
                // expected answer five times out of six. The LAST reader's failure is not
                // swallowed into a pass, though: if none of them finds a tag the result is an
                // empty object, which is what the caller gets for a file that has no tags.
                continue;
            }

            MergeMetadata(metadata, found);

            // Enough to stop on: a file carries one tag mechanism, and the first reader that
            // recognises its container has read all of it.
            if (metadata.Title is not null || metadata.Artist is not null ||
                metadata.Album is not null || metadata.CustomTags.Count > 0)
                break;
        }

        return metadata;
    }

    private static void MergeMetadata(MediaMetadata target, MediaMetadata source)
    {
        target.Title ??= source.Title;
        target.Artist ??= source.Artist;
        target.Album ??= source.Album;
        target.AlbumArtist ??= source.AlbumArtist;
        target.Genre ??= source.Genre;
        target.Year ??= source.Year;
        target.Composer ??= source.Composer;
        target.Comment ??= source.Comment;
        target.Lyrics ??= source.Lyrics;
        target.Copyright ??= source.Copyright;
        target.Encoder ??= source.Encoder;

        if (target.TrackNumber == 0) target.TrackNumber = source.TrackNumber;
        if (target.TrackTotal == 0) target.TrackTotal = source.TrackTotal;
        if (target.DiscNumber == 0) target.DiscNumber = source.DiscNumber;
        if (target.DiscTotal == 0) target.DiscTotal = source.DiscTotal;

        target.Publisher ??= source.Publisher;
        target.Performer ??= source.Performer;
        target.EncodedBy ??= source.EncodedBy;
        target.Language ??= source.Language;

        target.ReplayGainTrack ??= source.ReplayGainTrack;
        target.ReplayGainAlbum ??= source.ReplayGainAlbum;

        // THE PEAKS AND THE PICTURE LIST WERE NOT COPIED, which is a field-by-field merge's
        // standing failure mode: it is correct only until the object grows, and nothing tells
        // it that it has. A file reached through this fallback - an .mp3 with the wrong
        // extension, say - lost its ReplayGain peaks, so peak protection would have had
        // nothing to protect with, and lost every picture past the front cover. The four
        // promoted fields above were missing for the same reason and the tag matrix caught them
        // the same day they were added.
        target.ReplayGainTrackPeak ??= source.ReplayGainTrackPeak;
        target.ReplayGainAlbumPeak ??= source.ReplayGainAlbumPeak;

        target.AlbumArt ??= source.AlbumArt;
        target.AlbumArtMimeType ??= source.AlbumArtMimeType;

        if (target.Pictures.Count == 0)
            target.Pictures.AddRange(source.Pictures);

        foreach (var kvp in source.CustomTags)
        {
            target.CustomTags.TryAdd(kvp.Key, kvp.Value);
        }
    }
}
