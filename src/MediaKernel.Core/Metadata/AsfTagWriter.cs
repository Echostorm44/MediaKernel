// A translation of the metadata objects ffmpeg's asf_write_header1 writes (libavformat/asfenc.c:557
// and :573), plus the name mapping in ff_asf_metadata_conv (libavformat/asf.c:28).
//
// ASF PUTS TAGS IN TWO OBJECTS AND WRITES SOME FIELDS TO BOTH. The Content Description object holds
// exactly five fields in fixed slots - title, author, copyright, description, rating - and the
// Extended Content Description holds arbitrary name/value pairs. ffmpeg fills the first from five
// dictionary lookups and the second from `av_dict_count(s->metadata)`, which is the WHOLE
// dictionary, so a title ends up in both. That is not a mistake to tidy on the way through: a
// reader that finds a title in only one of the two places is reading a file ffmpeg did not write.
//
// FOUR THINGS HERE WERE MEASURED FROM FFMPEG'S OUTPUT RATHER THAN READ OFF THE SPECIFICATION,
// because the C's behaviour is the product of a rename that happens before the lookups:
//
//   1. THE DESCRIPTION SLOT IS LEFT EMPTY EVEN WHEN A COMMENT WAS GIVEN. ff_metadata_conv renames
//      `comment` to `Description` first, and then `av_dict_get(s->metadata, "comment")` finds
//      nothing. Measured: passing -metadata comment="Cee" gives Content Description lengths
//      (8, 8, 0, 0, 0) - the comment appears only in the extended object, under `Description`.
//
//   2. `copyright` AND `rating` ARE NOT RENAMED, having no conv entry, so they appear in the
//      extended object under their own lowercase names as well as in their Content Description
//      slots. `title` likewise.
//
//   3. `encoder` MAPS TO WM/EncodingSettings, NOT WM/Tool. Both table rows name `encoder`, and the
//      first match wins, which makes the WM/Tool row unreachable when writing. Measured directly,
//      because reasoning about which row a table walk reaches is exactly the kind of thing that is
//      wrong half the time.
//
//   4. EVERY STRING IS UTF-16LE AND NUL-TERMINATED, AND THE LENGTH COUNTS THE TERMINATOR.
//      "Tee" is eight bytes, not six. avio_put_str16le writes the terminator and
//      avio_get_dyn_buf then measures what was written, so the count includes it - and a length
//      two short leaves every field after it misaligned.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MediaKernel.Core.Metadata;

/// <summary>
/// Builds the two ASF objects that carry metadata, as ffmpeg's ASF muxer builds them.
/// </summary>
public static class AsfTagWriter
{
    /// <summary>The five fixed slots of the Content Description object, in their on-disk order.</summary>
    public readonly record struct ContentDescription(
        string? Title, string? Author, string? Copyright, string? Description, string? Rating);

    /// <summary>
    /// Builds the Content Description object, including its GUID and size.
    /// </summary>
    /// <remarks>
    /// ALL FIVE LENGTHS COME FIRST, THEN ALL FIVE STRINGS. ffmpeg writes the lengths to `pb` while
    /// accumulating the strings in a dynamic buffer and appends that buffer afterwards
    /// (asfenc.c:564-569), so the object is not a sequence of length-prefixed fields - it is a
    /// block of five lengths followed by a block of five strings. Writing them interleaved
    /// produces an object of exactly the right SIZE that no reader can parse.
    ///
    /// An absent field is a length of zero with no bytes, which is how ffmpeg leaves the slots it
    /// found nothing for.
    /// </remarks>
    public static byte[] BuildContentDescription(ContentDescription fields)
    {
        string?[] slots =
            [fields.Title, fields.Author, fields.Copyright, fields.Description, fields.Rating];

        var strings = new List<byte[]>(slots.Length);
        foreach (string? slot in slots)
            strings.Add(string.IsNullOrEmpty(slot) ? [] : Utf16WithTerminator(slot));

        int payload = (slots.Length * 2) + TotalLength(strings);
        byte[] block = new byte[ObjectHeaderBytes + payload];

        WriteObjectHeader(block, CommentHeaderGuid, block.Length);

        int at = ObjectHeaderBytes;
        foreach (byte[] s in strings)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(at, 2), (ushort)s.Length);
            at += 2;
        }

        foreach (byte[] s in strings)
        {
            s.CopyTo(block, at);
            at += s.Length;
        }

        return block;
    }

    /// <summary>
    /// Builds the Extended Content Description object, including its GUID and size.
    /// </summary>
    /// <param name="entries">
    /// Name/value pairs, already under their ASF names - see <see cref="ToAsfNames"/>. Order is the
    /// caller's: ffmpeg's is whatever its dictionary holds after the rename, which reorders the
    /// entries as a side effect of re-inserting the ones it renamed, and ASF attaches no meaning to
    /// the order of these pairs.
    /// </param>
    /// <remarks>
    /// Each entry is a length-prefixed UTF-16LE name, a 16-bit VALUE TYPE, then a length-prefixed
    /// value. ffmpeg writes the type as a literal 0 - `avio_wl16(pb, 0)` at asfenc.c:580 - which is
    /// ASF's Unicode-string type. The other types ASF defines (BYTE array, BOOL, DWORD, QWORD,
    /// WORD) are read by our reader because real files use them, and written by nobody here,
    /// because ffmpeg writes every value as a string and this is a translation of ffmpeg.
    /// </remarks>
    /// <summary>
    /// A WM/Picture descriptor's value: the ASF cover-art layout, as `asf_read_picture` reads it.
    /// </summary>
    /// <remarks>
    /// THE FIELD ORDER COMES FROM THE READER, NOT FROM FFMPEG'S ONLY WRITER OF THIS NAME, and the
    /// two genuinely disagree. ffmpeg has no ASF cover-art muxer at all - asfenc.c contains not one
    /// mention of a picture - so the obvious reference looks like wtvenc.c, which does write a
    /// descriptor called WM/Picture. It writes MIME, then a type byte, then the description, then
    /// the size, then the data (wtvenc.c:687). `asf_read_picture` (asf.c) reads TYPE, SIZE, MIME,
    /// DESCRIPTION, DATA. WTV is a different container with its own metadata layout, so following
    /// its order here would produce a descriptor no ASF reader can parse - including ffmpeg's own.
    ///
    /// So the layout is taken from the code that has to READ it:
    ///
    ///     u8      picture type
    ///     u32le   length of the picture data
    ///     u16le*  MIME type, UTF-16LE, NUL-terminated
    ///     u16le*  description, UTF-16LE, NUL-terminated
    ///     bytes   the picture
    ///
    /// LITTLE-ENDIAN, unlike FLAC's picture block, which is big-endian in every field. Three of
    /// the four containers this writer supports put a picture's length in a different place or a
    /// different byte order, which is why each one is translated from its own reader rather than
    /// from the one next to it.
    ///
    /// Note the reader derives the DESCRIPTION's length by subtraction - `desc_len = (len -
    /// picsize) * 2 + 1` - so it trusts the declared picture size to be right. A size field that
    /// disagreed with the payload would make it read the description out of the image.
    /// </remarks>
    public static byte[] BuildPictureValue(PreparedPicture picture)
    {
        byte[] mime = Utf16WithTerminator(picture.MimeType);
        byte[] description = Utf16WithTerminator(picture.Description ?? string.Empty);

        var value = new MemoryStream(1 + 4 + mime.Length + description.Length
                                     + picture.Data.Length);

        value.WriteByte((byte)picture.Type);

        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)picture.Data.Length);
        value.Write(size);

        value.Write(mime);
        value.Write(description);
        value.Write(picture.Data);

        return value.ToArray();
    }

    /// <summary>
    /// The Metadata Object, which is where a picture goes because its lengths are 32-bit.
    /// </summary>
    /// <remarks>
    /// A SEPARATE OBJECT FROM THE EXTENDED CONTENT DESCRIPTION, AND THE REASON IS THE LENGTH
    /// FIELD. A descriptor in the extended content description declares its value length in
    /// SIXTEEN BITS, so nothing over 65,535 bytes can go there - and a real cover is routinely
    /// larger than that. Putting art in it would send almost every picture through the scaling
    /// ladder to satisfy a limit that is an artefact of the chosen object rather than of the
    /// format.
    ///
    /// The Metadata Object declares its value length in THIRTY-TWO BITS (`value_len =
    /// avio_rl32(pb)` in asf_read_metadata), and ffmpeg routes byte arrays from it through exactly
    /// the same path - get_tag, ff_asf_handle_byte_array, asf_read_picture - as it does from the
    /// extended content description. It also parses the Metadata LIBRARY Object with the same
    /// function (asfdec_f.c:746-749), which is where Windows Media Player puts large art. Either
    /// is read; this writes the Metadata Object.
    ///
    /// The descriptor shape is wider than the extended one, and every field of it is read in
    /// order: a language index, a stream number, the name's length, the value type, then a 32-bit
    /// value length. The first two are zero here - the picture belongs to the file rather than to
    /// one stream or one language.
    /// </remarks>
    public static byte[] BuildMetadataObject(IReadOnlyList<KeyValuePair<string, byte[]>> entries,
                                             IReadOnlyList<byte[]>? keepDescriptors = null)
    {
        ArgumentNullException.ThrowIfNull(entries);

        using var payload = new MemoryStream();
        Span<byte> word = stackalloc byte[2];
        Span<byte> dword = stackalloc byte[4];
        int count = 0;

        // DESCRIPTORS THIS WRITER HAS NO OPINION ABOUT, COPIED THROUGH FIRST. The Metadata Object
        // is not ours alone - AspectRatioX and AspectRatioY live here, and ffmpeg reads them from
        // exactly this object - so replacing it wholesale to add a picture would silently discard
        // whatever else it held. Same rule as a FLAC SEEKTABLE: a writer that drops what it does
        // not understand is a writer that loses data.
        if (keepDescriptors is not null)
        {
            foreach (byte[] descriptor in keepDescriptors)
            {
                payload.Write(descriptor);
                count++;
            }
        }

        foreach ((string name, byte[] value) in entries)
        {
            if (string.IsNullOrEmpty(name) || value.Length == 0)
                continue;

            byte[] nameBytes = Utf16WithTerminator(name);

            BinaryPrimitives.WriteUInt16LittleEndian(word, 0);      // language list index
            payload.Write(word);

            BinaryPrimitives.WriteUInt16LittleEndian(word, 0);      // stream number
            payload.Write(word);

            BinaryPrimitives.WriteUInt16LittleEndian(word, (ushort)nameBytes.Length);
            payload.Write(word);

            BinaryPrimitives.WriteUInt16LittleEndian(word, ByteArrayType);
            payload.Write(word);

            BinaryPrimitives.WriteUInt32LittleEndian(dword, (uint)value.Length);
            payload.Write(dword);

            payload.Write(nameBytes);
            payload.Write(value);

            count++;
        }

        if (count == 0)
            return [];

        byte[] body = payload.ToArray();
        byte[] block = new byte[ObjectHeaderBytes + 2 + body.Length];

        WriteObjectHeader(block, MetadataHeaderGuid, block.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(
            block.AsSpan(ObjectHeaderBytes, 2), (ushort)count);
        body.CopyTo(block, ObjectHeaderBytes + 2);

        return block;
    }

    /// <summary>
    /// The raw descriptor blocks of an existing Metadata Object, minus those named
    /// <paramref name="exclude"/>.
    /// </summary>
    /// <remarks>
    /// Returned as BYTES so that whatever this writer does not understand survives a rewrite
    /// exactly - the same reason an APIC frame and a `covr` atom are carried forward rather than
    /// re-derived. The walk reads only the five fixed fields of each descriptor's header, which is
    /// the least it can depend on, and STOPS rather than guessing if any of them runs past the
    /// object: every later descriptor's position comes from the one before it, so a single bad
    /// length makes everything after it unreliable.
    ///
    /// Returns an empty list for an object that is absent or unreadable, which costs the
    /// descriptors it could not parse. That is the safe direction: the alternative is copying bytes
    /// whose boundaries are a guess into a new object and declaring a count that does not match
    /// them.
    /// </remarks>
    public static List<byte[]> MetadataDescriptorsExcept(ReadOnlySpan<byte> metadataObject,
                                                         string exclude)
    {
        var kept = new List<byte[]>();

        // The GUID, the 64-bit size, then a 16-bit descriptor count.
        if (metadataObject.Length < ObjectHeaderBytes + 2)
            return kept;

        int count = BinaryPrimitives.ReadUInt16LittleEndian(
            metadataObject.Slice(ObjectHeaderBytes, 2));
        int at = ObjectHeaderBytes + 2;

        for (int i = 0; i < count; i++)
        {
            // language index, stream number, name length, value type, value length.
            if (at + 12 > metadataObject.Length)
                break;

            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(metadataObject.Slice(at + 4, 2));
            long valueLength = BinaryPrimitives.ReadUInt32LittleEndian(
                metadataObject.Slice(at + 8, 4));

            long total = 12L + nameLength + valueLength;

            if (total < 12 || at + total > metadataObject.Length)
                break;

            string name = nameLength > 0
                ? Encoding.Unicode.GetString(metadataObject.Slice(at + 12, nameLength)).TrimEnd('\0')
                : string.Empty;

            if (!string.Equals(name, exclude, StringComparison.Ordinal))
                kept.Add(metadataObject.Slice(at, (int)total).ToArray());

            at += (int)total;
        }

        return kept;
    }

    public static byte[] BuildExtendedContentDescription(
        IEnumerable<KeyValuePair<string, string>> entries,
        IEnumerable<KeyValuePair<string, uint>>? dwordEntries = null)
    {
        ArgumentNullException.ThrowIfNull(entries);

        using var payload = new MemoryStream();
        Span<byte> field = stackalloc byte[2];
        int count = 0;

        foreach ((string name, string value) in entries)
        {
            if (string.IsNullOrEmpty(name))
                continue;

            byte[] nameBytes = Utf16WithTerminator(name);
            byte[] valueBytes = Utf16WithTerminator(value ?? string.Empty);

            BinaryPrimitives.WriteUInt16LittleEndian(field, (ushort)nameBytes.Length);
            payload.Write(field);
            payload.Write(nameBytes);

            BinaryPrimitives.WriteUInt16LittleEndian(field, UnicodeStringType);
            payload.Write(field);

            BinaryPrimitives.WriteUInt16LittleEndian(field, (ushort)valueBytes.Length);
            payload.Write(field);
            payload.Write(valueBytes);

            count++;
        }

        // THE ONE PLACE A NON-STRING TYPE IS WRITTEN, and it is written because the field's only
        // consumer insists on it. ffmpeg writes every descriptor as a string - `avio_wl16(pb, 0)`
        // at asfenc.c:580 - and so does everything above. WM/SharedUserRating is the exception:
        // Windows writes it as a DWORD and Explorer and Windows Media Player read the stars from
        // that type, so a string-typed one round-trips through our own reader and shows nothing
        // where the user expects it. Our ASF reader renders every numeric descriptor as a decimal
        // string on the way in, so this reads back exactly as a string-typed one would.
        foreach ((string name, uint value) in
                 dwordEntries ?? Enumerable.Empty<KeyValuePair<string, uint>>())
        {
            if (string.IsNullOrEmpty(name))
                continue;

            byte[] nameBytes = Utf16WithTerminator(name);

            BinaryPrimitives.WriteUInt16LittleEndian(field, (ushort)nameBytes.Length);
            payload.Write(field);
            payload.Write(nameBytes);

            BinaryPrimitives.WriteUInt16LittleEndian(field, DwordType);
            payload.Write(field);

            BinaryPrimitives.WriteUInt16LittleEndian(field, sizeof(uint));
            payload.Write(field);

            Span<byte> dword = stackalloc byte[sizeof(uint)];
            BinaryPrimitives.WriteUInt32LittleEndian(dword, value);
            payload.Write(dword);

            count++;
        }

        byte[] body = payload.ToArray();
        byte[] block = new byte[ObjectHeaderBytes + 2 + body.Length];

        WriteObjectHeader(block, ExtendedContentHeaderGuid, block.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(
            block.AsSpan(ObjectHeaderBytes, 2), (ushort)count);
        body.CopyTo(block, ObjectHeaderBytes + 2);

        return block;
    }

    /// <summary>The field a descriptor feeds, which is <see cref="ToAsfName"/> backwards.</summary>
    internal static string FieldOf(string name)
    {
        foreach ((string asf, string generic) in MetadataConv)
        {
            if (string.Equals(name, asf, StringComparison.Ordinal))
                return generic;
        }

        return name;
    }

    /// <summary>One string descriptor, as the extended content description stores it.</summary>
    internal static AsfDescriptor Descriptor(string name, string value)
    {
        byte[] block = BuildExtendedContentDescription(
            [new KeyValuePair<string, string>(name, value)], null);
        return new AsfDescriptor(name, block[(ObjectHeaderBytes + 2)..]);
    }

    /// <summary>The descriptors of an extended content description, each with its own bytes.</summary>
    internal static List<AsfDescriptor> ReadDescriptors(ReadOnlySpan<byte> block)
    {
        var descriptors = new List<AsfDescriptor>();

        if (block.Length < ObjectHeaderBytes + 2)
            return descriptors;

        int count = BinaryPrimitives.ReadUInt16LittleEndian(block[ObjectHeaderBytes..]);
        int at = ObjectHeaderBytes + 2;

        for (int i = 0; i < count; i++)
        {
            int start = at;

            if (at + 2 > block.Length)
                throw Truncated(i);

            // An odd length is one that broken lavf versions wrote a byte short, as the reader says.
            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(block[at..]);
            nameLength += nameLength & 1;
            at += 2 + nameLength;

            if (at + 4 > block.Length)
                throw Truncated(i);

            int type = BinaryPrimitives.ReadUInt16LittleEndian(block[at..]);
            int valueLength = BinaryPrimitives.ReadUInt16LittleEndian(block[(at + 2)..]);
            at += 4 + valueLength + (type == UnicodeStringType ? valueLength & 1 : 0);

            if (at > block.Length)
                throw Truncated(i);

            string name = Encoding.Unicode.GetString(block.Slice(start + 2, nameLength)).TrimEnd('\0');
            descriptors.Add(new AsfDescriptor(name, block[start..at].ToArray()));
        }

        return descriptors;

        static InvalidDataException Truncated(int index) => new(
            $"Descriptor {index} of the extended content description runs past the end of it, so " +
            "what follows cannot be carried into a new one. The file has not been modified.");
    }

    /// <summary>An extended content description made of descriptors already in their stored form.</summary>
    internal static byte[] BuildExtendedContentDescription(List<AsfDescriptor> descriptors)
    {
        if (descriptors.Count > ushort.MaxValue)
            throw new InvalidDataException("An ASF file has room to count 65,535 descriptors.");

        byte[] block = new byte[ObjectHeaderBytes + 2 + descriptors.Sum(d => d.Bytes.Length)];
        WriteObjectHeader(block, ExtendedContentHeaderGuid, block.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(
            block.AsSpan(ObjectHeaderBytes, 2), (ushort)descriptors.Count);

        int at = ObjectHeaderBytes + 2;
        foreach (AsfDescriptor descriptor in descriptors)
        {
            descriptor.Bytes.CopyTo(block, at);
            at += descriptor.Bytes.Length;
        }

        return block;
    }

    /// <summary>
    /// Renames generic metadata keys to their ASF names, as <c>ff_asf_metadata_conv</c> does.
    /// </summary>
    /// <remarks>
    /// The direction is generic to ASF, which is what a muxer's conv table does, and the table is
    /// walked in ffmpeg's declared order so the FIRST match wins. That matters once: both
    /// WM/EncodingSettings and WM/Tool name `encoder`, so `encoder` becomes WM/EncodingSettings and
    /// the WM/Tool row is unreachable on this side. Measured rather than deduced.
    ///
    /// A key with no entry passes through UNCHANGED, including `title`, `copyright` and `rating` -
    /// which is why those appear in the extended object under lowercase names beside their Content
    /// Description slots - and including anything the caller invented.
    /// </remarks>
    public static string ToAsfName(string genericKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(genericKey);

        foreach ((string asf, string generic) in MetadataConv)
        {
            if (string.Equals(genericKey, generic, StringComparison.OrdinalIgnoreCase))
                return asf;
        }

        return genericKey;
    }

    /// <summary>Renames a whole set, preserving order and dropping nothing.</summary>
    public static List<KeyValuePair<string, string>> ToAsfNames(
        IEnumerable<KeyValuePair<string, string>> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var renamed = new List<KeyValuePair<string, string>>();
        foreach ((string key, string value) in entries)
        {
            if (!string.IsNullOrEmpty(key))
                renamed.Add(new KeyValuePair<string, string>(ToAsfName(key), value));
        }

        return renamed;
    }

    /// <summary>
    /// <c>ff_asf_metadata_conv</c>, in its declared order because the first match wins.
    /// </summary>
    /// <remarks>
    /// Translated including the WM/Tool row that cannot be reached, rather than tidied away. The
    /// rule in this project is to keep what the C has even where our side cannot exercise it: a row
    /// deleted because it looks dead is a row nobody can find when the reader starts needing it,
    /// and the READING direction does use WM/Tool. ffmpeg's commented-out Year row is left out,
    /// since it is not in the table it ships.
    /// </remarks>
    private static readonly (string Asf, string Generic)[] MetadataConv =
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

    /// <summary>A GUID and a 64-bit size - every ASF object begins this way.</summary>
    private static void WriteObjectHeader(Span<byte> destination, ReadOnlySpan<byte> guid,
                                          int objectBytes)
    {
        guid.CopyTo(destination);

        // THE SIZE INCLUDES THE GUID AND THE SIZE FIELD ITSELF, which is the opposite convention
        // to APE's and the reason these two writers cannot share an idea of "size".
        BinaryPrimitives.WriteUInt64LittleEndian(destination[16..24], (ulong)objectBytes);
    }

    /// <summary>UTF-16LE with the terminator ffmpeg's avio_put_str16le writes and counts.</summary>
    private static byte[] Utf16WithTerminator(string value)
    {
        byte[] bytes = new byte[(value.Length + 1) * 2];
        Encoding.Unicode.GetBytes(value, bytes);
        return bytes;      // the array arrives zeroed, so the last two bytes are the terminator
    }

    private static int TotalLength(List<byte[]> blocks)
    {
        int total = 0;
        foreach (byte[] b in blocks)
            total += b.Length;

        return total;
    }

    private const int ObjectHeaderBytes = 24;      // 16 of GUID, 8 of size
    private const ushort UnicodeStringType = 0;    // ASF's value type for a string
    private const ushort ByteArrayType = 1;        // and for a picture, which is not text

    // ASF's 32-bit integer type, read by AsfMetadata as AsfDword = 3. The only non-string type
    // written here, and only for WM/SharedUserRating - see BuildExtendedContentDescription.
    private const ushort DwordType = 3;

    /// <summary>
    /// The descriptor name ASF carries a rating under, spelled once. The same string
    /// <c>MovTagWriter.SharedUserRatingName</c> holds for the MP4 Xtra atom, because it is the
    /// same field in two containers and a second spelling of it would be a second chance to get
    /// it wrong.
    /// </summary>
    public const string SharedUserRatingName = "WM/SharedUserRating";

    /// <summary>
    /// ff_asf_metadata_header (asf_tags.c:102), the Metadata Object's GUID.
    /// </summary>
    /// <remarks>
    /// Copied byte for byte from FFmpeg's own table rather than transcribed from the
    /// C5F8CBEA-5BAF-4877-8467-AA8C44FA4CCA spelling, because the first three fields of a GUID are
    /// written LITTLE-endian and the last eight bytes are not - which makes hand-conversion a
    /// reliable way to produce an object every reader ignores.
    /// </remarks>
    private static ReadOnlySpan<byte> MetadataHeaderGuid =>
    [
        0xea, 0xcb, 0xf8, 0xc5, 0xaf, 0x5b, 0x77, 0x48,
        0x84, 0x67, 0xaa, 0x8c, 0x44, 0xfa, 0x4c, 0xca,
    ];

    private static ReadOnlySpan<byte> CommentHeaderGuid =>
    [
        0x33, 0x26, 0xb2, 0x75, 0x8e, 0x66, 0xcf, 0x11,
        0xa6, 0xd9, 0x00, 0xaa, 0x00, 0x62, 0xce, 0x6c,
    ];

    private static ReadOnlySpan<byte> ExtendedContentHeaderGuid =>
    [
        0x40, 0xa4, 0xd0, 0xd2, 0x07, 0xe3, 0xd2, 0x11,
        0x97, 0xf0, 0x00, 0xa0, 0xc9, 0x5e, 0xa8, 0x50,
    ];
}
