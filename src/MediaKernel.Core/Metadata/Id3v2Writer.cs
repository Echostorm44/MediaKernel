// Translated from libavformat/id3v2enc.c: the ID3v2 tag writer.
//
// This is the half of Stage 2 that IS a translation, and it is the half with an oracle - ffprobe
// reads back what it produces. The file surgery that puts the tag into an existing file is in
// TagWriter.cs and has no FFmpeg counterpart at all.
//
// WHAT FFMPEG'S WRITER CAN AND CANNOT DO, measured in Stage 1 and worth restating because it
// shapes this file. `ff_id3v2_write_metadata` picks UTF-16+BOM for v2.3 and UTF-8 for v2.4, and
// `id3v2_put_ttag` DOWNGRADES UTF-16+BOM to ISO-8859-1 when every string in the frame is ASCII -
// so a v2.3 tag of ASCII values comes out as encoding 0x00 and the same tag with one accented
// character comes out as 0x01. It cannot write ID3v2.2, cannot unsynchronise, and emits no
// v2.4 footer. Those limits are ffmpeg's and they are reproduced here rather than improved on,
// because the reader was gated against files ffmpeg wrote and the writer has to be judged by the
// same oracle.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace MediaKernel.Core.Metadata;

/// <summary>Builds an ID3v2 tag, as libavformat/id3v2enc.c does.</summary>
public static class Id3v2Writer
{
    private const byte EncodingIso8859 = 0;
    private const byte EncodingUtf16Bom = 1;
    private const byte EncodingUtf8 = 3;

    /// <summary>ID3v2_HEADER_SIZE, counted into the tag length for every frame.</summary>
    private const int HeaderSize = 10;

    /// <summary>
    /// The smallest padding ffmpeg will write, and the comment in the C explains why it exists.
    /// </summary>
    /// <remarks>
    /// From `ff_id3v2_finish`: "The minimum of 10 is an arbitrary amount of padding at the end of
    /// the tag to fix cover art display with some software such as iTunes, Traktor, Serato, Torq."
    /// It is arbitrary and it is also load-bearing for compatibility, so it is kept at ffmpeg's
    /// value rather than tuned.
    /// </remarks>
    public const int MinimumPadding = 10;

    /// <summary>
    /// The largest tag ID3v2.3 can describe: the size field is 28 usable bits.
    /// </summary>
    public const int MaximumTagLength = 268435455;

    /// <summary>
    /// ff_id3v2_write_simple: a complete tag - header, frames, padding, and the size filled in.
    /// </summary>
    /// <param name="tags">Canonical tag names, as the readers produce them.</param>
    /// <param name="version">3 or 4. ffmpeg's writer supports no others.</param>
    /// <param name="paddingBytes">
    /// Negative for ffmpeg's default of 10. Clipped to at least <see cref="MinimumPadding"/>, which
    /// is what lets a later write reuse the space instead of moving the audio.
    /// </param>
    public static byte[] BuildTag(IReadOnlyDictionary<string, string> tags, int version,
                                  int paddingBytes = -1,
                                  IReadOnlyList<PreparedPicture>? pictures = null,
                                  IReadOnlyList<byte[]>? verbatimFrames = null)
    {
        ArgumentNullException.ThrowIfNull(tags);

        if (version is not (3 or 4))
            throw new ArgumentOutOfRangeException(nameof(version), version,
                "ffmpeg's ID3v2 writer produces version 3 or 4 only. Unknown input fails loudly " +
                "rather than silently writing a tag no reader was promised.");

        // ff_id3v2_write_metadata: v2.3 gets UTF-16+BOM, v2.4 gets UTF-8 - and put_ttag may
        // downgrade the former per frame.
        byte encoding = version == 3 ? EncodingUtf16Bom : EncodingUtf8;

        var frames = new MemoryStream();
        var native = ToNativeFrameIds(tags, version);

        foreach ((string frameId, string value) in native)
        {
            if (value.Length == 0)
                continue;

            if (frameId.StartsWith("TXXX:", StringComparison.Ordinal))
                PutTtag(frames, frameId["TXXX:".Length..], value, "TXXX", version, encoding);
            else
                PutTtag(frames, value, null, frameId, version, encoding);
        }

        // AFTER the text frames, which is where ffmpeg's muxer puts them: ff_id3v2_write_metadata
        // runs at the start of muxing and ff_id3v2_write_apic is called for each attached-picture
        // packet afterwards. Order is not significant to a reader, but matching it keeps a
        // byte-comparison against ffmpeg's own output possible.
        if (pictures is not null)
            foreach (PreparedPicture picture in pictures)
                PutApic(frames, picture, version, encoding);

        // Frames carried over from the tag being replaced, complete with their headers. They are
        // appended rather than rebuilt so that everything they say about themselves survives -
        // see TagWriter.ExistingApicFrames for why that matters more than tidiness.
        if (verbatimFrames is not null)
            foreach (byte[] frame in verbatimFrames)
                frames.Write(frame);

        byte[] body = frames.ToArray();

        // ff_id3v2_finish: the padding is clipped into [10, 2^28-1 - len]. Written as the C writes
        // it, because the upper half of that range is what stops a caller asking for padding that
        // would make the size field unrepresentable.
        int padding = paddingBytes < 0 ? MinimumPadding : paddingBytes;
        padding = Math.Clamp(padding, MinimumPadding, Math.Max(MinimumPadding,
                                                               MaximumTagLength - body.Length));

        int length = body.Length + padding;

        var tag = new MemoryStream(HeaderSize + length);
        tag.Write("ID3"u8);
        tag.WriteByte((byte)version);
        tag.WriteByte(0);              // revision
        tag.WriteByte(0);              // flags: no unsynchronisation, no extended header, no footer
        tag.Write(SyncSafe(length));
        tag.Write(body);
        tag.Write(new byte[padding]);

        return tag.ToArray();
    }

    /// <summary>
    /// id3v2_put_ttag: one frame - the encoding byte, then one or two strings.
    /// </summary>
    /// <remarks>
    /// THE DOWNGRADE IS THE SUBTLE PART and it is per frame, not per tag: UTF-16+BOM becomes
    /// ISO-8859-1 when every string in THIS frame is ASCII. So a v2.3 tag can hold an ISO-8859-1
    /// title beside a UTF-16 artist, which is exactly what Stage 1's matrix measured in files
    /// ffmpeg wrote - and a writer that decided the encoding once for the whole tag would produce
    /// a file ffprobe still reads but that does not match byte for byte what ffmpeg would write.
    ///
    /// The v2.3 frame size is PLAIN big-endian and the v2.4 size is sync-safe, from the C's
    /// comment "ID3v2.3 frame size is not sync-safe". Getting that backwards produces a tag whose
    /// first frame reads correctly and whose second lands in the middle of the first.
    /// </remarks>
    private static void PutTtag(Stream target, string first, string? second, string frameId,
                                int version, byte encoding)
    {
        if (encoding == EncodingUtf16Bom && IsAscii(first) && (second is null || IsAscii(second)))
            encoding = EncodingIso8859;

        var payload = new MemoryStream();
        payload.WriteByte(encoding);
        EncodeString(payload, first, encoding);
        if (second is not null)
            EncodeString(payload, second, encoding);

        byte[] bytes = payload.ToArray();

        target.Write(Encoding.ASCII.GetBytes(frameId));
        target.Write(version == 3 ? BigEndian(bytes.Length) : SyncSafe(bytes.Length));
        target.WriteByte(0);
        target.WriteByte(0);
        target.Write(bytes);
    }

    /// <summary>
    /// ff_id3v2_write_apic: one attached picture frame.
    /// </summary>
    /// <remarks>
    /// THE MIME TYPE IS NOT WRITTEN IN THE FRAME'S ENCODING, and that is the one place this frame
    /// differs from every text frame in a way that is easy to get wrong. The C calls
    /// avio_put_str(dyn_buf, mimetype) - raw bytes and one NUL - while the DESCRIPTION goes through
    /// id3v2_encode_string, which prefixes a BOM and terminates with two NULs when the encoding is
    /// UTF-16. Putting the MIME type through the same helper produces `\xff\xfei\0m\0a\0g\0e\0...`
    /// where a reader expects `image/jpeg\0`, and a reader that then treats the whole remainder as
    /// the MIME type finds no picture at all.
    ///
    /// The encoding downgrade is decided by the DESCRIPTION ALONE, because it is the only string
    /// here the encoding applies to.
    ///
    /// THE PICTURE TYPE IS A SINGLE BYTE AND ITS VALUE IS THE INDEX in ff_id3v2_picture_types.
    /// FFmpeg reaches it by matching the stream's `comment` tag against those display strings,
    /// which is how a demuxer round-trips a type it read; we are given the type directly.
    /// </remarks>
    private static void PutApic(Stream target, PreparedPicture picture, int version,
                                byte encoding)
    {
        string desc = picture.Description ?? "";

        // string_is_ascii(desc) only: the MIME type is ASCII by construction and the image is not
        // a string at all.
        if (encoding == EncodingUtf16Bom && IsAscii(desc))
            encoding = EncodingIso8859;

        var payload = new MemoryStream();
        payload.WriteByte(encoding);

        // avio_put_str: the bytes and one NUL, never the frame's encoding.
        payload.Write(Encoding.Latin1.GetBytes(picture.MimeType));
        payload.WriteByte(0);

        payload.WriteByte((byte)picture.Type);
        EncodeString(payload, desc, encoding);
        payload.Write(picture.Data);

        byte[] bytes = payload.ToArray();

        target.Write("APIC"u8);
        target.Write(version == 3 ? BigEndian(bytes.Length) : SyncSafe(bytes.Length));
        target.WriteByte(0);
        target.WriteByte(0);
        target.Write(bytes);
    }

    /// <summary>id3v2_encode_string: a BOM and UTF-16LE, or a NUL-terminated byte string.</summary>
    private static void EncodeString(Stream target, string value, byte encoding)
    {
        if (encoding == EncodingUtf16Bom)
        {
            target.WriteByte(0xFF);
            target.WriteByte(0xFE);
            target.Write(Encoding.Unicode.GetBytes(value));
            target.WriteByte(0);
            target.WriteByte(0);
            return;
        }

        // avio_put_str for ISO-8859-1 and UTF-8 alike: the bytes, then one NUL. ISO-8859-1 is only
        // ever chosen when the string is ASCII, so the two agree on every byte here.
        target.Write(encoding == EncodingUtf8
            ? Encoding.UTF8.GetBytes(value)
            : Encoding.Latin1.GetBytes(value));
        target.WriteByte(0);
    }

    /// <summary>string_is_ascii: every byte below 128.</summary>
    private static bool IsAscii(string value)
    {
        foreach (char c in value)
            if (c >= 128)
                return false;

        return true;
    }

    /// <summary>
    /// The canonical-to-native mapping, which is ff_metadata_conv run backwards.
    /// </summary>
    /// <remarks>
    /// ffmpeg converts the canonical names to native frame ids and then `id3v2_check_write_tag`
    /// only writes a key that is four characters beginning with 'T' AND appears in one of its
    /// tables - everything else becomes a TXXX frame. Stage 1 measured both halves of that: a
    /// v2.4 file gets real TSOP/TSOA/TSOT frames while a v2.3 file gets TXXX for the same values,
    /// because the sort frames are in `ff_id3v2_4_tags` only.
    ///
    /// This table is the subset the writer needs for the fields MediaMetadata carries, plus the
    /// date handling. It is deliberately NOT the whole of ffmpeg's tables: a field this project
    /// cannot represent cannot be written, and listing an id we never emit would suggest otherwise.
    /// </remarks>
    public static Dictionary<string, string> NativeFrameIds(
        IReadOnlyDictionary<string, string> tags, int version)
    {
        var native = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach ((string frameId, string value) in ToNativeFrameIds(tags, version))
            native.TryAdd(frameId, value);

        // The ID3v1 writer looks up "comment" by its canonical name - the one lookup in
        // id3v1_create_tag that is not a frame id - so it has to survive the conversion. It is a
        // TXXX frame as far as the ID3v2 writer is concerned, which is why it is not already here
        // under a native id.
        if (tags.TryGetValue("comment", out string? comment) && comment.Length > 0)
            native.TryAdd("comment", comment);

        return native;
    }

    private static List<(string FrameId, string Value)> ToNativeFrameIds(
        IReadOnlyDictionary<string, string> tags, int version)
    {
        var native = new List<(string, string)>();

        foreach ((string key, string value) in tags)
        {
            if (value.Length == 0)
                continue;

            switch (key.ToLowerInvariant())
            {
                case "title": native.Add(("TIT2", value)); break;
                case "artist": native.Add(("TPE1", value)); break;
                case "album": native.Add(("TALB", value)); break;
                case "album_artist": native.Add(("TPE2", value)); break;
                case "composer": native.Add(("TCOM", value)); break;
                case "genre": native.Add(("TCON", value)); break;
                case "copyright": native.Add(("TCOP", value)); break;
                case "encoder": native.Add(("TSSE", value)); break;
                case "track": native.Add(("TRCK", value)); break;
                case "disc": native.Add(("TPOS", value)); break;
                case "publisher": native.Add(("TPUB", value)); break;
                case "language": native.Add(("TLAN", value)); break;
                case "performer": native.Add(("TPE3", value)); break;
                case "encoded_by": native.Add(("TENC", value)); break;

                case "date":
                    AddDate(native, value, version);
                    break;

                // Not one of the ids ffmpeg's tables hold, so ffmpeg writes it as a TXXX frame
                // whose description is the key. That is how "sort_artist" and a MusicBrainz id
                // survive a v2.3 write, and it is what Stage 1 found when it discovered that
                // `-metadata lyrics=` never produces a USLT frame either.
                default:
                    native.Add(($"TXXX:{key}", value));
                    break;
            }
        }

        return native;
    }

    /// <summary>
    /// id3v2_3_metadata_split_date: v2.3 has no single date frame, so a date is split.
    /// </summary>
    /// <remarks>
    /// v2.4 has TDRC and takes the date whole. v2.3 has TYER for the year and TDAT for the day and
    /// month, and the C's parse is exact about the shape it accepts: digits, then either the end of
    /// the string or a '-'; and the month and day are taken only when the rest matches
    /// "-MM-DD" with the month's first digit 0 or 1 and the day's first digit 0 to 3, ending at the
    /// string's end or a space. TDAT is then written DDMM - DAY FIRST - which is the trap, because
    /// the source string is YYYY-MM-DD and copying the digits in order produces a date four months
    /// wrong for most of the year.
    ///
    /// A date that does not match leaves the key alone, so it falls through to a TXXX frame rather
    /// than being dropped.
    /// </remarks>
    private static void AddDate(List<(string, string)> native, string value, int version)
    {
        if (version == 4)
        {
            native.Add(("TDRC", value));
            return;
        }

        int i = 0;
        while (i < value.Length && value[i] is >= '0' and <= '9')
            i++;

        if (i == 0 || (i < value.Length && value[i] != '-'))
        {
            // Not a date shape the C recognises. It leaves the entry untouched, which means a TXXX
            // frame described "date" rather than a lost value.
            native.Add(("TXXX:date", value));
            return;
        }

        // av_strlcpy(year, value, sizeof(year)) with year[5], so at most four characters.
        native.Add(("TYER", value[..Math.Min(i, 4)]));

        if (i >= value.Length || value[i] != '-')
            return;

        if (i + 5 < value.Length &&
            value[i + 1] is >= '0' and <= '1' &&
            value[i + 2] is >= '0' and <= '9' &&
            value[i + 3] == '-' &&
            value[i + 4] is >= '0' and <= '3' &&
            value[i + 5] is >= '0' and <= '9' &&
            (i + 6 >= value.Length || value[i + 6] == ' '))
        {
            // snprintf(day_month, "%.2s%.2s", value + i + 4, value + i + 1): the DAY then the
            // MONTH.
            native.Add(("TDAT", $"{value[(i + 4)..(i + 6)]}{value[(i + 1)..(i + 3)]}"));
        }
    }

    /// <summary>id3v2_put_size: four bytes of seven bits each.</summary>
    private static byte[] SyncSafe(int size) => SyncSafeSize(size);

    private static byte[] BigEndian(int size) => BigEndianSize(size);

    /// <summary>
    /// id3v2_put_size: four bytes of seven bits each, which is a v2.4 frame size and every
    /// version's tag size.
    /// </summary>
    /// <remarks>
    /// Exposed because a picture frame carried forward verbatim from an existing tag keeps all of
    /// its body and needs only its SIZE FIELD re-encoded for the version being written. A frame
    /// moved from a v2.4 tag into a v2.3 one with its sync-safe size intact reads as a frame
    /// roughly an eighth too short, so the next frame is looked for inside this one's image data.
    /// </remarks>
    public static byte[] SyncSafeSize(int size) =>
    [
        (byte)((size >> 21) & 0x7F), (byte)((size >> 14) & 0x7F),
        (byte)((size >> 7) & 0x7F), (byte)(size & 0x7F),
    ];

    /// <summary>A plain big-endian 32-bit size, which is what a v2.3 FRAME uses.</summary>
    public static byte[] BigEndianSize(int size) =>
    [
        (byte)(size >> 24), (byte)(size >> 16), (byte)(size >> 8), (byte)size,
    ];
}
