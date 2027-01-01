// MediaKernel - ID3 Tag Parser
// Parses ID3v1 and ID3v2 metadata from audio files (MP3, FLAC, etc.)

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MediaKernel.Core.Metadata;

/// <summary>
/// Parsed media metadata from ID3 tags or other sources.
/// </summary>
public sealed class MediaMetadata
{
    public string? Title { get; set; }
    public string? Artist { get; set; }
    public string? Album { get; set; }
    public string? AlbumArtist { get; set; }
    public string? Genre { get; set; }
    public string? Year { get; set; }
    public int TrackNumber { get; set; }
    public int TrackTotal { get; set; }
    public int DiscNumber { get; set; }
    public int DiscTotal { get; set; }
    public string? Composer { get; set; }
    public string? Comment { get; set; }
    public string? Lyrics { get; set; }
    public string? Copyright { get; set; }
    public string? Encoder { get; set; }

    /// <summary>The label or publisher - ffmpeg's canonical <c>publisher</c>, ID3v2's TPUB.</summary>
    /// <remarks>
    /// These four exist because <see cref="CanonicalTags"/> mapped 12 of the 21 generic tag names
    /// libavformat documents and left the rest in <see cref="CustomTags"/>, reachable only by
    /// looking the name up by hand. A scan of the two corpora (15,508 files, read-only) found
    /// 1,899 carrying <c>publisher</c>, 1,430 <c>encoded_by</c> and 284 <c>language</c> - real
    /// values in real files, kept but not surfaced.
    ///
    /// The five generic names still NOT promoted are deliberate: <c>creation_time</c> and
    /// <c>filename</c> describe the file rather than the work, and <c>service_name</c>,
    /// <c>service_provider</c> and <c>variant_bitrate</c> are broadcast facts about a stream - a
    /// radio station's name arrives over ICY, not out of a tag. They stay in
    /// <see cref="CustomTags"/>, which keeps them rather than dropping them.
    /// </remarks>
    public string? Publisher { get; set; }

    /// <summary>
    /// The performer, where it differs from the artist - libavformat's own example is artist
    /// "Richard Strauss", performer "London Philharmonic Orchestra".
    /// </summary>
    public string? Performer { get; set; }

    /// <summary>Who or what produced the file, as distinct from the encoder's name and settings.</summary>
    public string? EncodedBy { get; set; }

    /// <summary>The language the work is performed in, preferably ISO 639-2.</summary>
    public string? Language { get; set; }

    /// <summary>
    /// Beats per minute, exactly as the file states it, including values that cannot be a tempo.
    /// </summary>
    /// <remarks>
    /// NO CONTAINER AGREES WITH ANOTHER ON THE NAME AND libavformat NORMALISES NONE OF THEM.
    /// ID3v2 spells it TBPM and has no conversion entry, so it arrives as the frame id itself;
    /// a Vorbis comment and an APE item both say BPM; ASF says WM/BeatsPerMinute; and MP4's
    /// `tmpo` atom is a third thing ffmpeg writes and cannot read - movenc.c has
    /// mov_write_tmpo_tag, mov.c's table has no entry for it.
    ///
    /// NOT VALIDATED, AND THAT IS THE POINT. Three of the user's 6,386 MP3s carry a TBPM, and
    /// their values are 900, 0 and 0. 900 is not a tempo any of those tracks has, and 0 means
    /// "nobody filled this in" rather than a tempo of zero. Both are carried through: a reader
    /// that rejects implausible values hides what the file says, and whether to show "900 BPM"
    /// is a decision for whatever is displaying it. Null means the file stated nothing; 0 means
    /// the file stated zero, and the two are not the same fact.
    /// </remarks>
    public int? Bpm { get; set; }

    /// <summary>
    /// The grouping - a section a track belongs to within a larger work.
    /// </summary>
    /// <remarks>
    /// TWO ID3v2 FRAMES MEAN THIS AND libavformat ONLY KNOWS ONE. TIT1 is the specification's
    /// "content group description" and ffmpeg maps it to <c>grouping</c>; GRP1 is what iTunes
    /// actually writes and ffmpeg has no entry for it, so it arrives spelled GRP1. Both are read
    /// here, with the canonical name winning. MP4 says ©grp and ASF says
    /// WM/ContentGroupDescription; a Vorbis comment and an APE item say GROUPING.
    /// </remarks>
    public string? Grouping { get; set; }

    /// <summary>
    /// Whether the file says it is part of a compilation.
    /// </summary>
    /// <remarks>
    /// Nullable because absent and false are different facts and iTunes relies on the difference:
    /// its own guidance is to write 1 or delete the field rather than write 0. A caller grouping
    /// an album by album artist needs "this file declines to say" to behave like the default and
    /// "this file says no" to behave like a stated no.
    ///
    /// ID3v2 spells it TCMP (TCP in v2.2) and ffmpeg maps both to <c>compilation</c>; MP4's cpil
    /// arrives as the same canonical name, so those two agree for once. ASF says
    /// WM/IsCompilation as a VT_BOOL; a Vorbis comment and an APE item say COMPILATION. The
    /// stated values are not consistent across writers, so 1/true/yes and 0/false/no are all
    /// accepted and anything else leaves the field unset rather than guessing.
    /// </remarks>
    public bool? Compilation { get; set; }

    /// <summary>The title as it should sort - "Eagles, The" for "The Eagles" and so on.</summary>
    /// <remarks>
    /// THE SORT FIELDS ARE WHERE libavformat'S CANONICAL NAMES DISAGREE WITH THEMSELVES, which
    /// is the one thing about this group that a single mapping would get wrong. ID3v2's table
    /// gives <c>title-sort</c>, <c>artist-sort</c> and <c>album-sort</c>; mov.c's table gives
    /// <c>sort_name</c>, <c>sort_artist</c> and <c>sort_album</c>. A hyphen suffix against an
    /// underscore prefix, and "title" against "name", for the same field - so a reader that
    /// knows one spelling silently reads nothing from half the containers.
    ///
    /// And two of the five have no canonical name at all: ID3v2's TSO2 (album artist) and TSOC
    /// (composer) are in neither of ffmpeg's conversion tables, so they arrive as frame ids. That
    /// is not a corner case in this library - TSO2 appears in 16 of the user's MP3s against
    /// TSOA's 9, so the unmapped frame is commoner than the mapped one it sits beside. One file
    /// carries both an <c>artist-sort</c> and a raw <c>TSO2</c>, which is the whole trap in a
    /// single tag.
    /// </remarks>
    public string? SortTitle { get; set; }

    /// <summary>The artist as it should sort. See <see cref="SortTitle"/> for the naming trap.</summary>
    public string? SortArtist { get; set; }

    /// <summary>The album as it should sort. See <see cref="SortTitle"/>.</summary>
    public string? SortAlbum { get; set; }

    /// <summary>
    /// The album artist as it should sort. ID3v2's TSO2, which libavformat does not map.
    /// </summary>
    public string? SortAlbumArtist { get; set; }

    /// <summary>
    /// The composer as it should sort. ID3v2's TSOC, which libavformat does not map.
    /// </summary>
    public string? SortComposer { get; set; }
    public double? ReplayGainTrack { get; set; }
    public double? ReplayGainAlbum { get; set; }

    /// <summary>
    /// ReplayGain track peak, as a linear sample value where 1.0 is full scale.
    /// </summary>
    /// <remarks>
    /// The gains were read and the peaks were not, so <c>ReplayGainNormalizer</c>'s
    /// <c>EnablePeakProtection</c> had nothing to protect with: it could apply a +6 dB gain to a
    /// track already peaking at 0.95 and clip it, which is the complaint levelling exists to
    /// avoid. Stored as written — a linear ratio, not dB, and legitimately above 1.0 for a file
    /// whose true peak exceeds full scale.
    /// </remarks>
    public double? ReplayGainTrackPeak { get; set; }

    /// <summary>ReplayGain album peak, linear, as above.</summary>
    public double? ReplayGainAlbumPeak { get; set; }
    public byte[]? AlbumArt { get; set; }
    public string? AlbumArtMimeType { get; set; }
    public long DurationMilliseconds { get; set; }

    /// <summary>
    /// Every picture attached to the file, with its type, description and MIME type.
    /// </summary>
    /// <remarks>
    /// <see cref="AlbumArt"/> and <see cref="AlbumArtMimeType"/> ARE KEPT AND ARE NOT DEPRECATED.
    /// They are the front-cover view of this list - one image, no type, no description - and they
    /// are what the scanner and its callers already read. A single front cover is the overwhelming
    /// case and should not need a list to get at.
    ///
    /// This exists because the formats carry more than that and the write side has to be able to
    /// say so: ID3v2's APIC, FLAC's METADATA_BLOCK_PICTURE and ASF's WM/Picture all carry a type
    /// from <see cref="PictureType"/>, so a file can hold a front cover, a back cover and an artist
    /// photograph at once and name each. MP4's `covr` cannot - it holds a bare list - so writing
    /// these to an MP4 flattens them.
    ///
    /// On the write side, a non-empty list wins over <see cref="AlbumArt"/>; if the list is empty
    /// and <see cref="AlbumArt"/> is set, it is written as a single front cover. Both being set
    /// does not merge them, because a caller that set both and meant the union would get a
    /// duplicate front cover and no way to tell which one a player picked.
    /// </remarks>
    public List<EmbeddedPicture> Pictures { get; } = new();

    /// <summary>
    /// What the file says about every picture it carries, without the pictures themselves.
    /// </summary>
    /// <remarks>
    /// EVERY picture, where <see cref="AlbumArt"/> is only the first one's bytes - a tag holding
    /// a front cover and a back cover reports two summaries here and one <see cref="AlbumArt"/>.
    /// Populated by the readers on every read, because it costs nothing: the fields were already
    /// being parsed and discarded.
    ///
    /// Distinct from <see cref="Pictures"/>, which is a WRITE-side input and which no reader in
    /// this project has ever filled - a fact worth stating, because its emptiness after a read
    /// looks like a bug and is not.
    /// </remarks>
    public List<PictureSummary> PictureSummaries { get; } = new();

    /// <summary>Raw tag frames for advanced access.</summary>

    /// <summary>
    /// Every rating the file carries, exactly as the file states it, in the order found.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A LIST BECAUSE A FILE REALLY HAS MORE THAN ONE. ID3v2's POPM is keyed by an owner
    /// identifier and the specification expects one frame per owner, so a file passed between
    /// Windows Media Player, MediaMonkey and a phone can carry three. Collapsing them on the way
    /// in would mean choosing whose rating wins inside a tag reader, which is a decision for
    /// whatever is showing the rating and not for the code that reads bytes.
    /// </para>
    /// <para>
    /// RAW, AND NOT CONVERTED TO STARS. There is no conversion to make: the ID3v2 specification
    /// fixes only three points on POPM's scale - 0 means unrated, 1 is worst, 255 is best - and
    /// every star ladder in circulation is one application's convention. A measurement of the
    /// user's own library found 2,857 POPM frames whose rating bytes cluster in two families,
    /// neither attributable to a particular tagger, with 86 stragglers that no published ladder
    /// accounts for. Any exact-value lookup reads those 86 as unrated. So the byte is handed over
    /// untouched and the mapping belongs to the caller, who can at least be wrong on purpose.
    /// </para>
    /// </remarks>
    public List<TrackRating> Ratings { get; } = new();

    /// <summary>
    /// How many times the file says it has been played, where it says so outside a rating.
    /// </summary>
    /// <remarks>
    /// ID3v2's PCNT frame, which is a play counter and nothing else - POPM's own counter travels
    /// with the rating that owns it, in <see cref="TrackRating.PlayCount"/>.
    ///
    /// READ AND NEVER WRITTEN. PCNT is a single counter for the whole file with no owner, so two
    /// applications sharing a library have no way to disagree without overwriting each other; the
    /// counter in a POPM frame is per-owner and does not have that problem. Of the user's 6,423
    /// MP3s, 13 carry a PCNT and 2,857 carry a POPM. The frame is read so that a file's existing
    /// count is not invisible, and never created, so this library does not add a field that
    /// cannot be shared.
    /// </remarks>
    public long? PlayCount { get; set; }

    /// <summary>
    /// The unsynchronised lyrics frames the file carries, with their languages and descriptors.
    /// </summary>
    /// <remarks>
    /// <see cref="Lyrics"/> IS STILL THE CONVENIENCE AND IS STILL THE FIRST TEXT FOUND, so
    /// nothing that reads it needs to change. This list is what makes a lyrics WRITE possible: a
    /// USLT frame needs a language and a descriptor, and the bare string has neither, which is
    /// why writing lyrics used to produce a TXXX frame whose description was "lyrics-eng" and
    /// why 60 of 60 real files from the user's library lost their USLT frame on a retag. See the
    /// header of Lyrics.cs for the measurement and for the reason our own reader did not notice.
    ///
    /// A LIST BECAUSE A TAG REALLY CARRIES SEVERAL: the specification allows one frame per
    /// language and descriptor, and a file sampled from the corpus carries two USLT frames.
    /// </remarks>
    public List<UnsynchronisedLyrics> UnsynchronisedLyrics { get; } = new();

    /// <summary>
    /// The synchronised lyrics frames the file carries - SYLT, which ffmpeg cannot read or write.
    /// </summary>
    /// <remarks>
    /// Timestamps are carried in the units the frame declares, not normalised to milliseconds;
    /// <see cref="SynchronisedLyrics.MillisecondsOf"/> says why a tag reader cannot do that
    /// conversion and what it needs to be handed in order to.
    /// </remarks>
    public List<SynchronisedLyrics> SynchronisedLyrics { get; } = new();

    public Dictionary<string, string> CustomTags { get; } = new();
}

/// <summary>Where a rating came from, which is also what its numbers mean.</summary>
/// <remarks>
/// THE MECHANISM IS PART OF THE VALUE. 196 is four stars under one ID3v2 convention and
/// nonsense on a scale that stops at 100, and there is no container-independent rating scale to
/// normalise into - so the two travel together and a caller that ignores the mechanism is
/// guessing. The name says the mechanism, never the application: WindowsSharedUserRating is the
/// field's name, and files carrying it were written by Windows Media Player, by Zune, and by
/// taggers imitating both.
/// </remarks>
public enum RatingMechanism
{
    /// <summary>
    /// ID3v2's POPM frame: an owner identifier, one rating byte and a counter.
    /// </summary>
    /// <remarks>
    /// 0 means unrated, 1 is worst and 255 is best, and the specification says nothing else -
    /// notably not where the stars fall. The byte is in <see cref="TrackRating.PopmByte"/>.
    /// </remarks>
    Id3v2Popm,

    /// <summary>A Vorbis comment named RATING, whose value is text and whose scale is a convention.</summary>
    VorbisRating,

    /// <summary>
    /// A Vorbis comment from the FMPS set, whose ratings are a decimal fraction from 0 to 1.
    /// </summary>
    /// <remarks>
    /// A different scale AND a different type from <see cref="VorbisRating"/> - "0.8" rather than
    /// "80" - so the two cannot share a mechanism even though they sit in the same comment block.
    /// </remarks>
    VorbisFmpsRating,

    /// <summary>An APE tag item named RATING.</summary>
    ApeRating,

    /// <summary>MP4's `rate` atom in the iTunes metadata list.</summary>
    /// <remarks>
    /// NOT `rtng`, which is content advisory - explicit or clean - and is not a rating at all.
    /// `rate` has no specification: a survey of the user's 55 MP4 files found it in 7, every one
    /// of them a UTF-8 TEXT atom holding "-1", which is this mechanism's way of saying unrated,
    /// and all 7 written by the same 2007 encoder toolchain. Published convention elsewhere has
    /// it as an integer from 0 to 100. Both are read; neither is assumed.
    /// </remarks>
    Mp4Rate,

    /// <summary>
    /// An MP4 freeform atom named RATING: <c>----:com.apple.iTunes:RATING</c> from EZ CD Audio
    /// Converter, foobar2000 and VLC, or a bare freeform <c>Rating</c> from dbPoweramp.
    /// </summary>
    /// <remarks>
    /// One mechanism for both, because ffmpeg's mov_read_custom keys a freeform atom by its name
    /// and throws the `mean` away, so by the time either reaches this code the two are the same
    /// object. The key as the file spelled it is kept in <see cref="TrackRating.Owner"/>, which
    /// is all that is left to tell them apart. Neither appears in any of the user's 55 MP4s.
    /// </remarks>
    Mp4FreeformRating,

    /// <summary>
    /// The WM/SharedUserRating field, as ASF carries it in a descriptor and Windows carries it
    /// inside an MP4's `Xtra` atom.
    /// </summary>
    /// <remarks>
    /// Windows writes 0, 1, 25, 50, 75 and 99 for zero through five stars. One of the user's MP4
    /// files carries one, in an Xtra atom beside a ZuneCollectionID, and its value is 0.
    /// </remarks>
    WindowsSharedUserRating,
}

/// <summary>A rating as the file states it, before anyone decides how many stars that is.</summary>
/// <param name="Mechanism">Which field this came out of, and therefore what its scale is.</param>
/// <param name="RawValue">
/// The value exactly as stored, rendered as text. Always present, whatever the mechanism, so a
/// caller that does not recognise a mechanism can still show and preserve what the file said.
/// </param>
/// <param name="PopmByte">
/// POPM's single rating byte, 0 to 255. Null for every other mechanism - not zero, because zero
/// is a value POPM gives a meaning to.
/// </param>
/// <param name="Owner">
/// POPM's owner identifier, which the specification defines as an email address and which in
/// practice holds anything: an application's name, a user name, a bare string. Null where the
/// mechanism has no notion of an owner.
/// </param>
/// <param name="PlayCount">
/// The counter stored with this rating. POPM carries one and nothing else here does.
/// </param>
public sealed record TrackRating(RatingMechanism Mechanism, string RawValue,
                                int? PopmByte = null, string? Owner = null,
                                long? PlayCount = null);

/// <summary>ID3v2 tag version.</summary>
public enum Id3Version
{
    None = 0,
    V1 = 1,
    V2_2 = 22,
    V2_3 = 23,
    V2_4 = 24
}

/// <summary>
/// Parses ID3v1 and ID3v2 tags from audio files.
/// Reference: https://id3.org/id3v2.4.0-structure
/// </summary>
public sealed class Id3TagParser
{
    /// <summary>
    /// Check if stream contains ID3v2 header.
    /// </summary>
    public static bool HasId3v2Header(Stream stream)
    {
        if (!stream.CanSeek || stream.Length < 10)
            return false;

        long position = stream.Position;
        try
        {
            Span<byte> header = stackalloc byte[10];
            if (stream.Read(header) < 10)
                return false;

            return IsId3v2Header(header);
        }
        finally
        {
            stream.Position = position;
        }
    }

    /// <summary>
    /// Parse ID3 tags from a stream.
    /// </summary>
    public MediaMetadata Parse(Stream stream)
    {
        var metadata = new MediaMetadata();

        if (!stream.CanSeek)
            return metadata;

        long originalPosition = stream.Position;
        try
        {
            // Try ID3v2 first (at beginning of file)
            stream.Position = 0;
            if (TryParseId3v2(stream, metadata))
            {
                // Successfully parsed ID3v2
            }

            // Also try ID3v1 at end of file
            if (stream.Length >= 128)
            {
                stream.Position = stream.Length - 128;
                TryParseId3v1(stream, metadata);
            }
        }
        finally
        {
            stream.Position = originalPosition;
        }

        return metadata;
    }

    /// <summary>
    /// Parse ID3 tags from a byte buffer.
    /// </summary>
    public MediaMetadata Parse(ReadOnlySpan<byte> data)
    {
        var metadata = new MediaMetadata();

        // Try ID3v2
        if (data.Length >= 10 && IsId3v2Header(data))
        {
            ParseId3v2Frames(data, metadata);
        }

        // Try ID3v1 at end
        if (data.Length >= 128)
        {
            var id3v1 = data.Slice(data.Length - 128);
            if (id3v1[0] == 'T' && id3v1[1] == 'A' && id3v1[2] == 'G')
            {
                ParseId3v1Data(id3v1, metadata);
            }
        }

        return metadata;
    }

    private static bool IsId3v2Header(ReadOnlySpan<byte> data)
    {
        if (data.Length < 10)
            return false;

        // "ID3" signature
        if (data[0] != 'I' || data[1] != 'D' || data[2] != '3')
            return false;

        // Version: major < 0xFF, revision < 0xFF
        if (data[3] >= 0xFF || data[4] >= 0xFF)
            return false;

        // Size: syncsafe integer (no 0x80 bits set)
        uint sizeCheck = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(6));
        return (sizeCheck & 0x80808080) == 0;
    }

    private bool TryParseId3v2(Stream stream, MediaMetadata metadata)
    {
        Span<byte> header = stackalloc byte[10];
        if (stream.Read(header) < 10)
            return false;

        if (!IsId3v2Header(header))
            return false;

        int majorVersion = header[3];
        int flags = header[5];
        int tagSize = ReadSyncSafeInt(header.Slice(6, 4));

        if (tagSize <= 0 || tagSize > 10_000_000) // Sanity check: 10MB max
            return false;

        byte[] tagData = new byte[tagSize];
        if (stream.Read(tagData) < tagSize)
            return false;

        ParseId3v2Frames(tagData, metadata, majorVersion, flags);
        return true;
    }

    private void ParseId3v2Frames(ReadOnlySpan<byte> data, MediaMetadata metadata)
    {
        if (data.Length < 10 || !IsId3v2Header(data))
            return;

        int majorVersion = data[3];
        int flags = data[5];
        int tagSize = ReadSyncSafeInt(data.Slice(6, 4));

        if (tagSize > data.Length - 10)
            return;

        ParseId3v2Frames(data.Slice(10, tagSize), metadata, majorVersion, flags);
    }

    private void ParseId3v2Frames(ReadOnlySpan<byte> frameData, MediaMetadata metadata, int majorVersion, int flags)
    {
        int offset = 0;

        // Handle extended header if present
        if ((flags & 0x40) != 0 && frameData.Length >= 4)
        {
            int extHeaderSize = majorVersion == 3
                ? BinaryPrimitives.ReadInt32BigEndian(frameData) + 4
                : ReadSyncSafeInt(frameData.Slice(0, 4));

            if (extHeaderSize < frameData.Length)
                offset = extHeaderSize;
        }

        // Frame header size depends on version
        int frameHeaderSize = majorVersion >= 3 ? 10 : 6;
        int frameIdSize = majorVersion >= 3 ? 4 : 3;

        while (offset + frameHeaderSize <= frameData.Length)
        {
            // Check for padding (null bytes)
            if (frameData[offset] == 0)
                break;

            // Read frame ID
            string frameId = Encoding.ASCII.GetString(frameData.Slice(offset, frameIdSize));
            offset += frameIdSize;

            // Read frame size
            int frameSize;
            if (majorVersion == 3)
            {
                frameSize = BinaryPrimitives.ReadInt32BigEndian(frameData.Slice(offset, 4));
                offset += 4;
            }
            else if (majorVersion >= 4)
            {
                frameSize = ReadSyncSafeInt(frameData.Slice(offset, 4));
                offset += 4;
            }
            else // v2.2
            {
                frameSize = (frameData[offset] << 16) | (frameData[offset + 1] << 8) | frameData[offset + 2];
                offset += 3;
            }

            // Read flags (v2.3+)
            if (majorVersion >= 3)
            {
                offset += 2; // Skip frame flags
            }

            if (frameSize <= 0 || offset + frameSize > frameData.Length)
                break;

            ReadOnlySpan<byte> frameContent = frameData.Slice(offset, frameSize);
            ProcessFrame(frameId, frameContent, metadata);

            offset += frameSize;
        }
    }

    private void ProcessFrame(string frameId, ReadOnlySpan<byte> content, MediaMetadata metadata)
    {
        if (content.Length == 0)
            return;

        // Text frames start with 'T' (except TXXX)
        if (frameId.StartsWith('T') && frameId != "TXXX")
        {
            string text = DecodeTextFrame(content);

            switch (frameId)
            {
                case "TIT2": case "TT2": metadata.Title ??= text; break;
                case "TPE1": case "TP1": metadata.Artist ??= text; break;
                case "TPE2": case "TP2": metadata.AlbumArtist ??= text; break;
                case "TALB": case "TAL": metadata.Album ??= text; break;
                case "TCON": case "TCO": metadata.Genre ??= ParseGenre(text); break;
                case "TYER": case "TYE": metadata.Year ??= text; break;
                case "TDRC": metadata.Year ??= text.Length >= 4 ? text.Substring(0, 4) : text; break;
                case "TRCK": case "TRK": ParseTrackNumber(text, metadata); break;
                case "TPOS": case "TPA": ParseDiscNumber(text, metadata); break;
                case "TCOM": case "TCM": metadata.Composer ??= text; break;
                case "TCOP": case "TCR": metadata.Copyright ??= text; break;
                case "TENC": case "TEN": metadata.Encoder ??= text; break;
            }

            metadata.CustomTags.TryAdd(frameId, text);
        }
        else if (frameId == "TXXX" || frameId == "TXX")
        {
            // User-defined text frame
            (string description, string value) = DecodeUserTextFrame(content);

            if (description.Equals("REPLAYGAIN_TRACK_GAIN", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseReplayGain(value, out double gain))
                    metadata.ReplayGainTrack = gain;
            }
            else if (description.Equals("REPLAYGAIN_ALBUM_GAIN", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseReplayGain(value, out double gain))
                    metadata.ReplayGainAlbum = gain;
            }
            else if (description.Equals("REPLAYGAIN_TRACK_PEAK", StringComparison.OrdinalIgnoreCase))
            {
                // A peak is a bare linear number, not a dB figure with a unit, so it does not go
                // through TryParseReplayGain.
                if (double.TryParse(value, System.Globalization.NumberStyles.Float,
                                    System.Globalization.CultureInfo.InvariantCulture, out double peak))
                {
                    metadata.ReplayGainTrackPeak = peak;
                }
            }
            else if (description.Equals("REPLAYGAIN_ALBUM_PEAK", StringComparison.OrdinalIgnoreCase))
            {
                if (double.TryParse(value, System.Globalization.NumberStyles.Float,
                                    System.Globalization.CultureInfo.InvariantCulture, out double peak))
                {
                    metadata.ReplayGainAlbumPeak = peak;
                }
            }

            metadata.CustomTags.TryAdd($"TXXX:{description}", value);
        }
        else if (frameId == "COMM" || frameId == "COM")
        {
            metadata.Comment ??= DecodeCommentFrame(content);
        }
        else if (frameId == "USLT" || frameId == "ULT")
        {
            metadata.Lyrics ??= DecodeUnsyncLyricsFrame(content);
        }
        else if (frameId == "APIC" || frameId == "PIC")
        {
            if (metadata.AlbumArt == null)
            {
                (byte[] imageData, string mimeType) = DecodeApicFrame(content, frameId == "PIC");
                metadata.AlbumArt = imageData;
                metadata.AlbumArtMimeType = mimeType;
            }
        }
    }

    private static string DecodeTextFrame(ReadOnlySpan<byte> content)
    {
        if (content.Length < 1)
            return string.Empty;

        byte encoding = content[0];
        ReadOnlySpan<byte> textData = content.Slice(1);

        return DecodeString(textData, encoding);
    }

    private static (string description, string value) DecodeUserTextFrame(ReadOnlySpan<byte> content)
    {
        if (content.Length < 2)
            return (string.Empty, string.Empty);

        byte encoding = content[0];
        ReadOnlySpan<byte> textData = content.Slice(1);

        // Find null terminator for description
        int nullPos = FindNullTerminator(textData, encoding);
        if (nullPos < 0)
            return (DecodeString(textData, encoding), string.Empty);

        string description = DecodeString(textData.Slice(0, nullPos), encoding);
        int valueOffset = nullPos + (encoding == 1 || encoding == 2 ? 2 : 1);

        if (valueOffset >= textData.Length)
            return (description, string.Empty);

        string value = DecodeString(textData.Slice(valueOffset), encoding);
        return (description, value);
    }

    private static string DecodeCommentFrame(ReadOnlySpan<byte> content)
    {
        if (content.Length < 4)
            return string.Empty;

        byte encoding = content[0];
        // Skip language (3 bytes) and short description
        ReadOnlySpan<byte> textData = content.Slice(4);

        int nullPos = FindNullTerminator(textData, encoding);
        if (nullPos >= 0 && nullPos + 1 < textData.Length)
        {
            int valueOffset = nullPos + (encoding == 1 || encoding == 2 ? 2 : 1);
            if (valueOffset < textData.Length)
                return DecodeString(textData.Slice(valueOffset), encoding);
        }

        return DecodeString(textData, encoding);
    }

    private static string DecodeUnsyncLyricsFrame(ReadOnlySpan<byte> content)
    {
        // Same structure as comment
        return DecodeCommentFrame(content);
    }

    private static (byte[] imageData, string mimeType) DecodeApicFrame(ReadOnlySpan<byte> content, bool isV22)
    {
        if (content.Length < 4)
            return (Array.Empty<byte>(), string.Empty);

        byte encoding = content[0];
        int offset = 1;

        string mimeType;
        if (isV22)
        {
            // v2.2: 3-character image format
            mimeType = Encoding.ASCII.GetString(content.Slice(1, 3)).TrimEnd('\0');
            if (mimeType == "JPG") mimeType = "image/jpeg";
            else if (mimeType == "PNG") mimeType = "image/png";
            offset = 4;
        }
        else
        {
            // v2.3+: null-terminated MIME type
            int nullPos = content.Slice(1).IndexOf((byte)0);
            if (nullPos < 0) return (Array.Empty<byte>(), string.Empty);
            mimeType = Encoding.ASCII.GetString(content.Slice(1, nullPos));
            offset = 2 + nullPos;
        }

        if (offset >= content.Length)
            return (Array.Empty<byte>(), mimeType);

        // Picture type (1 byte)
        offset++;

        // Description (null-terminated)
        int descNullPos = FindNullTerminator(content.Slice(offset), encoding);
        if (descNullPos >= 0)
        {
            offset += descNullPos + (encoding == 1 || encoding == 2 ? 2 : 1);
        }

        if (offset >= content.Length)
            return (Array.Empty<byte>(), mimeType);

        // Remaining is image data
        return (content.Slice(offset).ToArray(), mimeType);
    }

    private static string DecodeString(ReadOnlySpan<byte> data, byte encoding)
    {
        if (data.Length == 0)
            return string.Empty;

        Encoding textEncoding = encoding switch
        {
            0 => Encoding.Latin1,  // ISO-8859-1
            1 => Encoding.Unicode, // UTF-16 with BOM
            2 => Encoding.BigEndianUnicode, // UTF-16BE
            3 => Encoding.UTF8,
            _ => Encoding.Latin1
        };

        // Handle BOM for UTF-16
        if (encoding == 1 && data.Length >= 2)
        {
            if (data[0] == 0xFF && data[1] == 0xFE)
            {
                textEncoding = Encoding.Unicode; // Little-endian
                data = data.Slice(2);
            }
            else if (data[0] == 0xFE && data[1] == 0xFF)
            {
                textEncoding = Encoding.BigEndianUnicode;
                data = data.Slice(2);
            }
        }

        // Remove null terminators
        int endPos = FindNullTerminator(data, encoding);
        if (endPos >= 0)
            data = data.Slice(0, endPos);

        return textEncoding.GetString(data).TrimEnd('\0');
    }

    private static int FindNullTerminator(ReadOnlySpan<byte> data, byte encoding)
    {
        if (encoding == 1 || encoding == 2) // UTF-16
        {
            for (int i = 0; i < data.Length - 1; i += 2)
            {
                if (data[i] == 0 && data[i + 1] == 0)
                    return i;
            }
        }
        else
        {
            int idx = data.IndexOf((byte)0);
            if (idx >= 0) return idx;
        }
        return -1;
    }

    private static int ReadSyncSafeInt(ReadOnlySpan<byte> data)
    {
        return ((data[0] & 0x7F) << 21) |
               ((data[1] & 0x7F) << 14) |
               ((data[2] & 0x7F) << 7) |
               (data[3] & 0x7F);
    }

    private static string ParseGenre(string text)
    {
        // Handle ID3v1 genre references like "(13)" or "(13)Pop"
        if (text.StartsWith('('))
        {
            int closePos = text.IndexOf(')');
            if (closePos > 1 && int.TryParse(text.AsSpan(1, closePos - 1), out int genreId))
            {
                string genreName = GetId3v1Genre(genreId);
                if (closePos + 1 < text.Length)
                    return text.Substring(closePos + 1);
                return genreName;
            }
        }
        return text;
    }

    private static void ParseTrackNumber(string text, MediaMetadata metadata)
    {
        int slashPos = text.IndexOf('/');
        if (slashPos > 0)
        {
            if (int.TryParse(text.AsSpan(0, slashPos), out int track))
                metadata.TrackNumber = track;
            if (int.TryParse(text.AsSpan(slashPos + 1), out int total))
                metadata.TrackTotal = total;
        }
        else if (int.TryParse(text, out int track))
        {
            metadata.TrackNumber = track;
        }
    }

    private static void ParseDiscNumber(string text, MediaMetadata metadata)
    {
        int slashPos = text.IndexOf('/');
        if (slashPos > 0)
        {
            if (int.TryParse(text.AsSpan(0, slashPos), out int disc))
                metadata.DiscNumber = disc;
            if (int.TryParse(text.AsSpan(slashPos + 1), out int total))
                metadata.DiscTotal = total;
        }
        else if (int.TryParse(text, out int disc))
        {
            metadata.DiscNumber = disc;
        }
    }

    private static bool TryParseReplayGain(string value, out double gain)
    {
        gain = 0;
        // Format: "+2.34 dB" or "-1.5 dB"
        value = value.Trim();
        if (value.EndsWith("dB", StringComparison.OrdinalIgnoreCase))
        {
            value = value.Substring(0, value.Length - 2).Trim();
        }
        return double.TryParse(value, out gain);
    }

    private bool TryParseId3v1(Stream stream, MediaMetadata metadata)
    {
        Span<byte> tag = stackalloc byte[128];
        if (stream.Read(tag) < 128)
            return false;

        // Check "TAG" signature
        if (tag[0] != 'T' || tag[1] != 'A' || tag[2] != 'G')
            return false;

        ParseId3v1Data(tag, metadata);
        return true;
    }

    private static void ParseId3v1Data(ReadOnlySpan<byte> tag, MediaMetadata metadata)
    {
        // ID3v1: fixed-length fields
        metadata.Title ??= Encoding.Latin1.GetString(tag.Slice(3, 30)).TrimEnd('\0', ' ');
        metadata.Artist ??= Encoding.Latin1.GetString(tag.Slice(33, 30)).TrimEnd('\0', ' ');
        metadata.Album ??= Encoding.Latin1.GetString(tag.Slice(63, 30)).TrimEnd('\0', ' ');
        metadata.Year ??= Encoding.Latin1.GetString(tag.Slice(93, 4)).TrimEnd('\0', ' ');

        // Comment field - check for ID3v1.1 track number
        if (tag[125] == 0 && tag[126] != 0)
        {
            // ID3v1.1: byte 126 is track number
            if (metadata.TrackNumber == 0)
                metadata.TrackNumber = tag[126];
            metadata.Comment ??= Encoding.Latin1.GetString(tag.Slice(97, 28)).TrimEnd('\0', ' ');
        }
        else
        {
            metadata.Comment ??= Encoding.Latin1.GetString(tag.Slice(97, 30)).TrimEnd('\0', ' ');
        }

        // Genre (byte index)
        int genreIndex = tag[127];
        if (genreIndex < 192) // Valid range
        {
            metadata.Genre ??= GetId3v1Genre(genreIndex);
        }
    }

    private static string GetId3v1Genre(int index)
    {
        string[] genres =
        {
            "Blues", "Classic Rock", "Country", "Dance", "Disco", "Funk", "Grunge", "Hip-Hop",
            "Jazz", "Metal", "New Age", "Oldies", "Other", "Pop", "R&B", "Rap", "Reggae", "Rock",
            "Techno", "Industrial", "Alternative", "Ska", "Death Metal", "Pranks", "Soundtrack",
            "Euro-Techno", "Ambient", "Trip-Hop", "Vocal", "Jazz+Funk", "Fusion", "Trance",
            "Classical", "Instrumental", "Acid", "House", "Game", "Sound Clip", "Gospel", "Noise",
            "Alternative Rock", "Bass", "Soul", "Punk", "Space", "Meditative", "Instrumental Pop",
            "Instrumental Rock", "Ethnic", "Gothic", "Darkwave", "Techno-Industrial", "Electronic",
            "Pop-Folk", "Eurodance", "Dream", "Southern Rock", "Comedy", "Cult", "Gangsta",
            "Top 40", "Christian Rap", "Pop/Funk", "Jungle", "Native American", "Cabaret",
            "New Wave", "Psychedelic", "Rave", "Showtunes", "Trailer", "Lo-Fi", "Tribal",
            "Acid Punk", "Acid Jazz", "Polka", "Retro", "Musical", "Rock & Roll", "Hard Rock"
        };

        return index >= 0 && index < genres.Length ? genres[index] : "Unknown";
    }
}
