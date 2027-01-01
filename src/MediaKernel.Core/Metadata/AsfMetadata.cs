// Translated from the metadata half of libavformat/asfdec_f.c - get_tag, get_value,
// asf_read_content_desc, asf_read_ext_content_desc, asf_read_metadata - with the GUIDs from
// asf_tags.c and the conversion table from asf.c.
//
// ASF keeps its tags in three different objects and they are not alternatives: the Content
// Description object holds exactly five fields in a fixed order with their lengths up front, the
// Extended Content Description object holds arbitrary name/value pairs with a type on each value,
// and the Metadata object holds the same thing again per stream. A file commonly uses two of them
// at once, and a reader that finds one and stops reports a subset of what it is looking at.
//
// Everything in ASF is little-endian, including the UTF-16, and the lengths are byte counts rather
// than character counts.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace MediaKernel.Core.Metadata;

/// <summary>Reads ASF/WMA/WMV tags into ffmpeg's canonical names.</summary>
public static class AsfMetadata
{
    /// <summary>A parsed ASF header.</summary>
    public sealed class AsfTags
    {
        public Dictionary<string, string> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The WM/Picture payload, which is ASF's embedded cover art.</summary>
        public byte[]? AttachedPicture { get; set; }

        public string? AttachedPictureMimeType { get; set; }

        /// <summary>What the file declares about each picture, without the pictures. See PictureSummary.</summary>
        public List<PictureSummary> PictureSummaries { get; } = new();

        /// <summary>
        /// Every WM/Picture in the file, payload included - what a WRITER needs rather than what a
        /// scan needs.
        /// </summary>
        /// <remarks>
        /// THE SUMMARIES ARE NOT A SUBSTITUTE, which is how this came to be missing for months.
        /// A caller asking "has this file got art?" is answered completely by
        /// <see cref="PictureSummaries"/>, so nothing went red - but a read-modify-write hands
        /// <see cref="MediaMetadata.Pictures"/> back to the writer, and with this empty an ASF
        /// retag dropped every picture the file had. ASF is the mechanism that states the MOST
        /// about a picture - type and description both, unlike an MP4's covr - so it is the one
        /// where losing the payload loses the most.
        /// </remarks>
        public List<EmbeddedPicture> Pictures { get; } = new();
    }

    // The value types an Extended Content Description entry can carry. ASF_UNICODE is 0, and the
    // Content Description object's fields are always Unicode - which is why asf_read_content_desc
    // passes a literal 0 for the type.
    private const int AsfUnicode = 0;
    private const int AsfByteArray = 1;
    private const int AsfBool = 2;
    private const int AsfDword = 3;
    private const int AsfQword = 4;
    private const int AsfWord = 5;
    private const int AsfGuid = 6;

    /// <summary>ASCII, which get_tag reaches through a type of -1 rather than a named constant.</summary>
    private const int AsfAscii = -1;

    private static ReadOnlySpan<byte> HeaderGuid =>
    [
        0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11,
        0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C,
    ];

    private static ReadOnlySpan<byte> CommentHeaderGuid =>
    [
        0x33, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11,
        0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C,
    ];

    private static ReadOnlySpan<byte> ExtendedContentHeaderGuid =>
    [
        0x40, 0xA4, 0xD0, 0xD2, 0x07, 0xE3, 0xD2, 0x11,
        0x97, 0xF0, 0x00, 0xA0, 0xC9, 0x5E, 0xA8, 0x50,
    ];

    private static ReadOnlySpan<byte> MetadataHeaderGuid =>
    [
        0xEA, 0xCB, 0xF8, 0xC5, 0xAF, 0x5B, 0x77, 0x48,
        0x84, 0x67, 0xAA, 0x8C, 0x44, 0xFA, 0x4C, 0xCA,
    ];

    private static ReadOnlySpan<byte> MetadataLibraryHeaderGuid =>
    [
        0x94, 0x1C, 0x23, 0x44, 0x98, 0x94, 0xD1, 0x49,
        0xA1, 0x41, 0x1D, 0x13, 0x4E, 0x45, 0x70, 0x54,
    ];

    /// <summary>
    /// ff_asf_metadata_conv, from libavformat/asf.c.
    /// </summary>
    /// <remarks>
    /// Note what is NOT here: ffmpeg's table has <c>{ "Year", "date" }</c> commented out with
    /// "TODO: conversion year&lt;-&gt;date", so a WMA written by Windows Media Player reports its
    /// year under the name <c>WM/Year</c> and not as <c>date</c>. That is ffmpeg's behaviour and so
    /// it is ours; a file written by ffmpeg round-trips its date only because neither direction
    /// converts it. Adding the entry would read "better" and disagree with the oracle.
    /// </remarks>
    private static readonly (string From, string To)[] AsfMetadataConv =
    [
        ("WM/AlbumArtist", "album_artist"),
        ("WM/AlbumTitle", "album"),
        ("Author", "artist"),
        ("Description", "comment"),
        ("WM/Composer", "composer"),
        ("WM/EncodedBy", "encoded_by"),
        ("WM/EncodingSettings", "encoder"),
        ("WM/Genre", "genre"),
        ("WM/Language", "language"),
        ("WM/OriginalFilename", "filename"),
        ("WM/PartOfSet", "disc"),
        ("WM/Publisher", "publisher"),
        ("WM/Tool", "encoder"),
        ("WM/TrackNumber", "track"),
        ("WM/MediaStationCallSign", "service_provider"),
        ("WM/MediaStationName", "service_name"),
    ];

    // =============================================================================================
    // Entry point
    // =============================================================================================

    /// <summary>
    /// Reads the tags from an ASF file. Returns false when the stream is not one.
    /// </summary>
    public static bool TryRead(Stream stream, out AsfTags tags)
    {
        tags = new AsfTags();

        if (!stream.CanSeek || stream.Length < 30)
            return false;

        stream.Position = 0;

        Span<byte> guid = stackalloc byte[16];
        if (!ReadExactly(stream, guid) || !guid.SequenceEqual(HeaderGuid))
            return false;

        long headerSize = (long)ReadUInt64Le(stream);
        uint objectCount = ReadUInt32Le(stream);
        stream.Position += 2;                   // two reserved bytes

        if (headerSize < 30 || headerSize > stream.Length)
            headerSize = stream.Length;

        var result = new AsfTags();

        for (uint i = 0; i < objectCount; i++)
        {
            long objectStart = stream.Position;
            if (objectStart + 24 > headerSize)
                break;

            if (!ReadExactly(stream, guid))
                break;
            long size = (long)ReadUInt64Le(stream);

            if (size < 24 || objectStart + size > headerSize)
                break;

            if (guid.SequenceEqual(CommentHeaderGuid))
                AsfReadContentDesc(stream, result);
            else if (guid.SequenceEqual(ExtendedContentHeaderGuid))
                AsfReadExtContentDesc(stream, result);
            else if (guid.SequenceEqual(MetadataHeaderGuid) ||
                     guid.SequenceEqual(MetadataLibraryHeaderGuid))
                AsfReadMetadata(stream, result);

            // Always from the object's own start plus its own size. Walking on from wherever the
            // last read happened to stop trusts the parser instead of the file, and one
            // miscounted string then loses every object after it.
            stream.Position = objectStart + size;
        }

        ApplyMetadataConv(result);
        tags = result;
        return true;
    }

    /// <summary>
    /// asf_read_content_desc: five lengths, then five fields in a fixed order.
    /// </summary>
    /// <remarks>
    /// The fifth is the rating, which ffmpeg skips rather than storing - so it is skipped here
    /// too. "author" becomes "artist" through the conversion table, not here.
    /// </remarks>
    private static void AsfReadContentDesc(Stream stream, AsfTags tags)
    {
        int len1 = ReadUInt16Le(stream);
        int len2 = ReadUInt16Le(stream);
        int len3 = ReadUInt16Le(stream);
        int len4 = ReadUInt16Le(stream);
        int len5 = ReadUInt16Le(stream);

        GetTag(stream, "title", AsfUnicode, len1, tags);
        GetTag(stream, "author", AsfUnicode, len2, tags);
        GetTag(stream, "copyright", AsfUnicode, len3, tags);
        GetTag(stream, "comment", AsfUnicode, len4, tags);
        stream.Position += len5;
    }

    /// <summary>
    /// asf_read_ext_content_desc: arbitrary name/value pairs, each value with its own type.
    /// </summary>
    /// <remarks>
    /// Both of the odd-length corrections are translated and both exist for a reason. A name
    /// length must be even because the name is UTF-16, and ffmpeg's comment says broken lavf
    /// versions wrote the length one short - so an odd one is rounded UP, which is a workaround for
    /// files this project's own ancestor produced. A Unicode value length is corrected the same
    /// way. Dropping either turns one bad length into a desynchronised walk through the rest of
    /// the object.
    /// </remarks>
    private static void AsfReadExtContentDesc(Stream stream, AsfTags tags)
    {
        int descCount = ReadUInt16Le(stream);

        for (int i = 0; i < descCount; i++)
        {
            int nameLength = ReadUInt16Le(stream);
            if (nameLength % 2 != 0)        // must be even; broken lavf versions wrote len-1
                nameLength += 1;

            string name = ReadString16Le(stream, nameLength);

            int valueType = ReadUInt16Le(stream);
            int valueLength = ReadUInt16Le(stream);
            if (valueType == AsfUnicode && valueLength % 2 != 0)
                valueLength += 1;

            // AspectRatioX and AspectRatioY are consumed as display aspect rather than stored as
            // tags, which is what ffmpeg does with them.
            if (name is "AspectRatioX" or "AspectRatioY")
            {
                stream.Position += valueLength;
                continue;
            }

            GetTag(stream, name, valueType, valueLength, tags);
        }
    }

    /// <summary>
    /// asf_read_metadata: the per-stream metadata object, which carries the same shape again with
    /// a stream number and a 32-bit value length.
    /// </summary>
    private static void AsfReadMetadata(Stream stream, AsfTags tags)
    {
        int count = ReadUInt16Le(stream);

        for (int i = 0; i < count; i++)
        {
            ReadUInt16Le(stream);                       // reserved
            ReadUInt16Le(stream);                       // stream number
            int nameLength = ReadUInt16Le(stream);
            int valueType = ReadUInt16Le(stream);
            long valueLength = ReadUInt32Le(stream);    // 32-bit here, 16-bit in the extended object

            string name = ReadString16Le(stream, nameLength);

            if (valueLength > int.MaxValue / 2)
                return;

            GetTag(stream, name, valueType, (int)valueLength, tags);
        }
    }

    /// <summary>
    /// get_tag: read one value according to its type and store it.
    /// </summary>
    /// <remarks>
    /// Two things here are the function rather than details of it. The seek at the end is
    /// unconditional - the position always ends up at the value's start plus its declared length,
    /// whatever the read did - so a value whose content disagrees with its length cannot shift
    /// everything after it. And an empty value is not stored: ffmpeg's <c>if (*value)</c> drops
    /// it, so a field present-but-blank stays absent rather than becoming an empty string that
    /// then has to be special-cased everywhere else.
    /// </remarks>
    private static void GetTag(Stream stream, string key, int type, int length, AsfTags tags)
    {
        long offset = stream.Position;

        if (length < 0)
            return;

        string? value = null;

        switch (type)
        {
            case AsfUnicode:
                value = ReadString16Le(stream, length);
                break;

            case AsfAscii:
            {
                byte[] bytes = new byte[length];
                if (ReadExactly(stream, bytes))
                    value = Encoding.ASCII.GetString(bytes).TrimEnd('\0');
                break;
            }

            case AsfBool:
            case AsfDword:
            case AsfQword:
            case AsfWord:
                value = GetValue(stream, type, length).ToString(CultureInfo.InvariantCulture);
                break;

            case AsfByteArray:
                // TWO byte arrays have a meaning, and `ff_asf_handle_byte_array` is where both
                // are decided: `WM/Picture` is the cover art, and `ID3` is A WHOLE ID3v2 TAG
                // CARRIED INSIDE THE ASF HEADER. ffmpeg checks the NAME before the type - the
                // strcmp comes first in get_tag - so either is handled wherever it appears, and
                // every other byte array is logged and dropped.
                //
                // The ID3 branch was missing, which is not a hypothetical: it is how a file
                // written by a tool that knows ID3 and not ASF carries its tags, and such a file
                // read back here with nothing but whatever the Content Description held.
                if (string.Equals(key, "WM/Picture", StringComparison.Ordinal))
                    AsfReadPicture(stream, length, tags);
                else if (string.Equals(key, "ID3", StringComparison.Ordinal))
                    AsfReadId3(stream, length, tags);
                break;

            case AsfGuid:
                // ffmpeg logs these and stores nothing: a GUID is not text, and returning one as a
                // string produces a value that looks like data and is not.
                break;
        }

        if (!string.IsNullOrEmpty(value))
            tags.Tags.TryAdd(key, value);

        stream.Position = offset + length;
    }

    /// <summary>
    /// asf_read_picture: the WM/Picture byte array, which is ASF's embedded cover art.
    /// </summary>
    /// <remarks>
    /// "MSDN claims that this should be compatible with the ID3 frame, APIC, but in reality this is
    /// only loosely similar" - ffmpeg's own comment, and it is right. The layout is a picture type
    /// byte, a 32-bit little-endian picture SIZE, a UTF-16LE mimetype, a UTF-16LE description, and
    /// then the picture. So unlike APIC it carries the payload length explicitly, and the
    /// description sits AFTER the length but BEFORE the data it describes - which is why the
    /// description's length is derived by subtraction rather than read.
    ///
    /// FOUR BEHAVIOURS, each measured against ffprobe before this was written:
    ///
    /// A picture type past the end of the table is CLAMPED TO 0 - "Other" - with a warning, not
    /// rejected. ffmpeg exposes the type's NAME as the attached stream's `comment`, so this is
    /// visible to the oracle: type 99 comes back as "Other".
    ///
    /// An unknown mimetype makes ffmpeg return 0 and attach NOTHING - the same decision APIC
    /// makes, and the opposite of MP4's `covr`, which sniffs the PNG signature and overrides what
    /// the atom claims. Three mechanisms, three behaviours, all three translated as they stand.
    ///
    /// `picsize >= len` is rejected, with the comparison deliberately not `>`: after the mimetype
    /// there must be room for the picture AND at least the description's terminator, so a picture
    /// claiming every remaining byte is malformed.
    ///
    /// An empty description does NOT become a title. That is the C's `if (*desc)`, and it is the
    /// difference between a picture with no description and one described as "". UNGATEABLE, and
    /// recorded as such rather than left looking checked: storing the empty string here changes
    /// nothing, because <see cref="CanonicalTags.Apply"/> drops any zero-length value on its way
    /// in, so the tag is absent either way. The perturbation that removes this check is green and
    /// will stay green. The line is kept because it is in the C - the same call as `get_string`'s
    /// empty-field check in Id3v1.cs, and the opposite of the stream rewind this port invented in
    /// MetadataReader.TryAllParsers and then deleted when it could not be gated.
    ///
    /// Note that this is NOT the same case as a description whose bytes are missing entirely:
    /// that makes `picsize >= len` true and the whole descriptor is refused, which IS gated, as
    /// `art-wma-no-room-for-desc`.
    /// </remarks>
    private static void AsfReadPicture(Stream stream, int len, AsfTags tags)
    {
        // type + picsize + mime + desc, each of the last two at least a terminator.
        if (len < 1 + 4 + 2 + 2)
            return;

        int type = stream.ReadByte();
        if (type < 0)
            return;
        len--;

        // ff_id3v2_picture_types has 21 entries; anything else is "Other" rather than an error.
        if (type >= Id3v2PictureTypes.Length)
            type = 0;

        long picsize = ReadUInt32Le(stream);
        len -= 4;

        // avio_get_str16le returns how many BYTES it consumed, which is what len is reduced by -
        // not the character count. The two differ for any non-ASCII mimetype.
        (string mimetype, int mimeConsumed) = ReadString16LeCounted(stream, len);
        len -= mimeConsumed;

        string? mime = MimeForAsfPicture(mimetype);
        if (mime is null)
            return;

        if (picsize >= len || picsize < 0)
            return;

        (string description, int descConsumed) = ReadString16LeCounted(stream, len - (int)picsize);
        len -= descConsumed;

        byte[] picture = new byte[picsize];
        if (!ReadExactly(stream, picture))
            return;

        // ASF was already the only mechanism here that kept the picture's type and description,
        // under the two keys below. The summary is the same facts in the shape a scan reads,
        // without the payload - and the type is a real one rather than Other, because unlike an
        // MP4's `covr` a WM/Picture states it.
        tags.PictureSummaries.Add(new PictureSummary(
            Id3v2Metadata.ToPictureType((byte)type),
            mime,
            description.Length > 0 ? description : null,
            (int)picsize));

        tags.AttachedPicture ??= picture;
        tags.AttachedPictureMimeType ??= mime;

        // And the whole picture, for a writer rather than a player. EVERY one of them, where
        // AttachedPicture above keeps only the first: a file with a cover and a back cover has two
        // here and one there. The type and the description are the file's own, which is what makes
        // an ASF picture carryable at all - they are what the writer compares to decide whether a
        // picture is the one the file already holds.
        tags.Pictures.Add(new EmbeddedPicture
        {
            Type = Id3v2Metadata.ToPictureType((byte)type),
            MimeType = mime,
            Description = description.Length > 0 ? description : null,
            Data = picture,
        });

        // ffmpeg puts these on the attached picture's STREAM, not on the file's metadata, which is
        // why ffprobe reports them under the picture stream - and why they are kept here under
        // names that say where they came from rather than merged into the file's own tags.
        if (description.Length > 0)
            tags.Tags.TryAdd("WM/Picture.title", description);

        tags.Tags.TryAdd("WM/Picture.comment", Id3v2PictureTypes[type]);
    }

    /// <summary>
    /// get_id3_tag: a whole ID3v2 tag carried as an ASF byte array named "ID3".
    /// </summary>
    /// <remarks>
    /// The bytes are an ordinary ID3v2 object - the same thing an MP3 begins with - so this reads
    /// them with the same parser rather than a second implementation. ffmpeg bounds the read by
    /// the descriptor's length (`ff_id3v2_read(s, magic, &meta, len)`), which matters because the
    /// tag's own sync-safe size and the descriptor's length are written by different tools and
    /// need not agree; the copy below is what enforces it here.
    ///
    /// Precedence is ffmpeg's: `ff_id3v2_read` stores with plain `av_dict_set`, so the ID3 frames
    /// OVERWRITE anything the Content Description object already put under the same canonical
    /// name. <see cref="CanonicalTags"/> is first-wins over the finished dictionary, so these go
    /// in with <c>Tags[key] = value</c> rather than TryAdd - the dictionary is still being built
    /// at this point and last-write-wins here is what first-wins later turns into.
    /// </remarks>
    private static void AsfReadId3(Stream stream, int len, AsfTags tags)
    {
        if (len <= Demuxers.Id3v2.HeaderSize)
            return;

        byte[] block = new byte[len];
        if (!ReadExactly(stream, block))
            return;

        using var embedded = new MemoryStream(block, writable: false);
        if (!Id3v2Metadata.TryRead(embedded, out Id3v2Metadata.Id3Tags id3))
            return;

        foreach ((string key, string value) in id3.Tags)
            tags.Tags[key] = value;

        tags.AttachedPicture ??= id3.AttachedPicture;
        tags.AttachedPictureMimeType ??= id3.AttachedPictureMimeType;



        // An ASF carrying a whole ID3v2 tag inherits its picture summaries too. This is one of


        // several places a picture field is copied across by hand, which is a shape this project has


        // a note about - the ratings needed the same treatment in four of them.


        if (tags.PictureSummaries.Count == 0)


            tags.PictureSummaries.AddRange(id3.PictureSummaries);

        // And the payloads, under the same guard and for the same reason as the summaries above.
        // An ASF whose art arrives this way is still art a retag must carry.
        if (tags.Pictures.Count == 0)
            tags.Pictures.AddRange(id3.Pictures);
    }

    /// <summary>
    /// ff_id3v2_mime_tags, as asf_read_picture consults it: an unknown mimetype means no picture.
    /// </summary>
    private static string? MimeForAsfPicture(string mimetype) => mimetype switch
    {
        "image/jpeg" or "image/jpg" => "image/jpeg",
        "image/png" => "image/png",
        "image/gif" => "image/gif",
        "image/tiff" => "image/tiff",
        "image/bmp" => "image/bmp",
        _ => null,
    };

    /// <summary>
    /// ff_id3v2_picture_types: the 21 names ID3v2 gives its picture types, which ASF borrows.
    /// </summary>
    private static readonly string[] Id3v2PictureTypes =
    [
        "Other", "32x32 pixels 'file icon'", "Other file icon", "Cover (front)", "Cover (back)",
        "Leaflet page", "Media (e.g. label side of CD)", "Lead artist/lead performer/soloist",
        "Artist/performer", "Conductor", "Band/Orchestra", "Composer", "Lyricist/text writer",
        "Recording Location", "During recording", "During performance",
        "Movie/video screen capture", "A bright coloured fish", "Illustration",
        "Band/artist logotype", "Publisher/Studio logotype",
    ];

    /// <summary>
    /// get_value: a numeric value whose width comes from its type.
    /// </summary>
    /// <remarks>
    /// ASF_BOOL is the trap. In the Extended Content Description it is 16 bits wide and in the
    /// Metadata object it is 32, which is why ffmpeg passes the containing object's size along and
    /// decides from it. Reading the wrong width here does not fail - it reads two bytes of the next
    /// field as the top half of this one.
    /// </remarks>
    private static ulong GetValue(Stream stream, int type, int length) => type switch
    {
        AsfWord => ReadUInt16Le(stream),
        AsfBool => length == 2 ? ReadUInt16Le(stream) : ReadUInt32Le(stream),
        AsfDword => ReadUInt32Le(stream),
        AsfQword => ReadUInt64Le(stream),
        _ => 0,
    };

    /// <summary>ff_metadata_conv with the ASF table.</summary>
    private static void ApplyMetadataConv(AsfTags tags)
    {
        foreach ((string from, string to) in AsfMetadataConv)
        {
            if (!tags.Tags.TryGetValue(from, out string? value))
                continue;

            tags.Tags.Remove(from);
            tags.Tags.TryAdd(to, value);
        }
    }

    // =============================================================================================
    // Little-endian reads, mirroring the avio calls
    // =============================================================================================

    /// <summary>
    /// avio_get_str16le: <paramref name="length"/> BYTES of UTF-16LE, stopping at the first NUL.
    /// </summary>
    /// <remarks>
    /// A byte count and not a character count, and the terminator is counted in it. An odd length
    /// is read one byte short rather than throwing - the corrections in the callers exist because
    /// odd lengths occur in real files.
    /// </remarks>
    private static string ReadString16Le(Stream stream, int length)
    {
        if (length <= 0)
            return "";

        byte[] bytes = new byte[length];
        if (!ReadExactly(stream, bytes))
            return "";

        int characters = length / 2;
        var builder = new StringBuilder(characters);

        for (int i = 0; i < characters; i++)
        {
            char ch = (char)BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(i * 2));
            if (ch == 0) break;
            builder.Append(ch);
        }

        return builder.ToString();
    }

    /// <summary>
    /// avio_get_str16le: a UTF-16LE string that ends at its NUL, with the byte count it used.
    /// </summary>
    /// <remarks>
    /// Different from <see cref="ReadString16Le"/> and the difference is the whole reason this
    /// exists. That one reads a field whose length was declared, so it consumes all of it. This
    /// one reads a string EMBEDDED in a larger field with no length of its own - WM/Picture's
    /// mimetype and description - so it stops at the terminator and reports how far it got, and
    /// the caller subtracts that from what remains. Consuming the whole of `maxBytes` here would
    /// swallow the picture.
    ///
    /// The returned count is in BYTES, not characters, because that is what the C subtracts from
    /// its running length - and the two differ for any non-ASCII mimetype or description.
    /// </remarks>
    private static (string Text, int BytesConsumed) ReadString16LeCounted(Stream stream, int maxBytes)
    {
        var builder = new StringBuilder();
        int consumed = 0;

        while (consumed + 2 <= maxBytes)
        {
            int low = stream.ReadByte();
            int high = stream.ReadByte();
            if (low < 0 || high < 0)
                break;

            consumed += 2;

            char ch = (char)(low | (high << 8));
            if (ch == 0)
                break;

            builder.Append(ch);
        }

        return (builder.ToString(), consumed);
    }

    private static bool ReadExactly(Stream stream, Span<byte> buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int got = stream.Read(buffer[read..]);
            if (got <= 0) return false;
            read += got;
        }
        return true;
    }

    private static ushort ReadUInt16Le(Stream stream)
    {
        Span<byte> b = stackalloc byte[2];
        return ReadExactly(stream, b) ? BinaryPrimitives.ReadUInt16LittleEndian(b) : (ushort)0;
    }

    private static uint ReadUInt32Le(Stream stream)
    {
        Span<byte> b = stackalloc byte[4];
        return ReadExactly(stream, b) ? BinaryPrimitives.ReadUInt32LittleEndian(b) : 0;
    }

    private static ulong ReadUInt64Le(Stream stream)
    {
        Span<byte> b = stackalloc byte[8];
        return ReadExactly(stream, b) ? BinaryPrimitives.ReadUInt64LittleEndian(b) : 0;
    }
}
