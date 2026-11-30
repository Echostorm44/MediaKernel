// Translated from the reading half of libavformat/id3v2.c: id3v2_read_internal, id3v2_parse,
// decode_str, read_ttag, read_comment, read_uslt, merge_date, and the three conversion tables.
//
// This is the format 6,386 of the files in the user's library actually use, so it is the one worth
// getting exactly right rather than nearly right.
//
// WHAT THE EARLIER PARSER DID NOT DO, ALL OF IT FOUND BY THE GATE
//
//   - COMM was never read, so no MP3 in the matrix had a comment.
//   - Unsynchronisation was not implemented at all. The one file in 6,386 that uses it read its
//     title as "ÿ仾攀搀氀攀 ..." - the 0xFF of an escape sequence decoded as text.
//   - A v2.3 date was truncated to its year, so "2006-10-06" became "2006".
//
// THE THREE THINGS A READER HAS TO GET RIGHT AND USUALLY DOES NOT
//
// 1. Unsynchronisation is per FRAME and the frame size counts the escaped bytes. ffmpeg reads
//    `tlen` bytes and de-escapes them in place (id3v2.c:998), so the stored length is the one in
//    the header and the frame headers themselves are never escaped. Treating it as a whole-tag
//    transform leaves every size describing a buffer that no longer exists.
// 2. A v2.4 frame size is supposed to be sync-safe and some encoders write a v2.3 size instead.
//    ffmpeg does not guess: it looks at where the NEXT frame header would land under each reading
//    and takes whichever one points at something that looks like a frame id.
// 3. A v2.3 date is spread across three frames - TYER, TDAT and TIME - and merge_date assembles
//    them into one "YYYY-MM-DD hh:mm". TDAT is DDMM and the output is -MM-DD, so the two halves
//    are swapped on the way through.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace MediaKernel.Core.Metadata;

/// <summary>Reads ID3v2.2, v2.3 and v2.4 tags into ffmpeg's canonical names.</summary>
public static class Id3v2Metadata
{
    /// <summary>A parsed ID3v2 tag.</summary>
    public sealed class Id3Tags
    {
        public Dictionary<string, string> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);
        public byte[]? AttachedPicture { get; set; }
        public string? AttachedPictureMimeType { get; set; }

        /// <summary>The CHAP frames, in the order the file carries them.</summary>
        public List<Id3Chapter> Chapters { get; } = new();
    }

    /// <summary>
    /// One CHAP frame: a chapter with a start and end in milliseconds and a title.
    /// </summary>
    public sealed record Id3Chapter(string ElementId, uint StartMilliseconds,
                                   uint EndMilliseconds, string Title);

    private const int EncodingIso8859 = 0;
    private const int EncodingUtf16Bom = 1;
    private const int EncodingUtf16Be = 2;
    private const int EncodingUtf8 = 3;

    private const int FlagDataLen = 0x0001;
    private const int FlagUnsynch = 0x0002;
    private const int FlagEncryption = 0x0004;
    private const int FlagCompression = 0x0008;

    // =============================================================================================
    // The conversion tables
    // =============================================================================================

    /// <summary>ff_id3v2_34_metadata_conv: the frames v2.3 and v2.4 share.</summary>
    private static readonly (string From, string To)[] Conv34 =
    [
        ("TALB", "album"), ("TCOM", "composer"), ("TCON", "genre"), ("TCOP", "copyright"),
        ("TENC", "encoded_by"), ("TIT2", "title"), ("TLAN", "language"), ("TPE1", "artist"),
        ("TPE2", "album_artist"), ("TPE3", "performer"), ("TPOS", "disc"), ("TPUB", "publisher"),
        ("TRCK", "track"), ("TSSE", "encoder"), ("USLT", "lyrics"),
    ];

    /// <summary>id3v2_2_metadata_conv: v2.2's three-character ids, which are a different table.</summary>
    private static readonly (string From, string To)[] Conv22 =
    [
        ("TAL", "album"), ("TCO", "genre"), ("TCP", "compilation"), ("TT2", "title"),
        ("TEN", "encoded_by"), ("TP1", "artist"), ("TP2", "album_artist"), ("TP3", "performer"),
        ("TRK", "track"),
    ];

    /// <summary>ff_id3v2_4_metadata_conv.</summary>
    private static readonly (string From, string To)[] Conv4 =
    [
        ("TCMP", "compilation"), ("TDRC", "date"), ("TDRL", "date"), ("TDEN", "creation_time"),
        ("TSOA", "album-sort"), ("TSOP", "artist-sort"), ("TSOT", "title-sort"),
        ("TIT1", "grouping"),
    ];

    // =============================================================================================
    // Entry point: id3v2_read_internal
    // =============================================================================================

    /// <summary>
    /// Reads every ID3v2 tag at the current position. Returns false when there is none.
    /// </summary>
    /// <remarks>
    /// The loop is not decoration: a file may carry several ID3v2 tags back to back, and ffmpeg
    /// keeps reading while each one matches. Later tags do not overwrite earlier ones, because
    /// every store is DONT_OVERWRITE.
    /// </remarks>
    public static bool TryRead(Stream stream, out Id3Tags tags)
    {
        tags = new Id3Tags();
        var result = new Id3Tags();
        bool foundAny = false;

        Span<byte> header = stackalloc byte[10];

        while (true)
        {
            long off = stream.Position;

            if (!ReadExactly(stream, header))
            {
                stream.Position = off;
                break;
            }

            if (!Demuxers.Id3v2.Match(header))
            {
                stream.Position = off;
                break;
            }

            int len = ((header[6] & 0x7f) << 21) |
                      ((header[7] & 0x7f) << 14) |
                      ((header[8] & 0x7f) << 7) |
                      (header[9] & 0x7f);

            byte version = header[3];
            byte flags = header[5];

            // The whole tag body at once.
            //
            // DIVERGENCE in mechanism, not in behaviour: ffmpeg streams the body through an
            // AVIOContext because a demuxer must work on a pipe, and it pays for that with
            // ffio_ensure_seekback calls when it needs to look ahead. A tag is at most 256 MB by
            // its own size field and in practice a few kilobytes, and having it in one buffer is
            // what makes the v2.4 size check below a comparison rather than a seek.
            if (len < 0 || len > 1 << 28)
            {
                stream.Position = off;
                break;
            }

            byte[] body = new byte[len];
            if (!ReadExactly(stream, body))
            {
                stream.Position = off;
                break;
            }

            Id3v2Parse(body, version, flags, result);
            foundAny = true;

            // A footer sits after the body and is not counted by the size, so step over it before
            // looking for another tag - otherwise the next read sees "3DI" and stops early.
            if ((flags & 0x10) != 0)
                stream.Position += 10;
        }

        if (!foundAny)
            return false;

        // In ffmpeg's order: the shared table, then v2.2's, then v2.4's, then the date merge.
        ApplyConv(result, Conv34);
        ApplyConv(result, Conv22);
        ApplyConv(result, Conv4);
        MergeDate(result);

        tags = result;
        return true;
    }

    // =============================================================================================
    // id3v2_parse
    // =============================================================================================

    private static void Id3v2Parse(byte[] body, byte version, byte flags, Id3Tags result)
    {
        bool isv34;
        int tagHeaderLength;
        string commFrame;

        switch (version)
        {
            case 2:
                // In v2.2 bit 0x40 means the whole tag is compressed, and the spec gives no way to
                // decompress it - ffmpeg gives up on the tag rather than reading noise.
                if ((flags & 0x40) != 0)
                    return;
                isv34 = false;
                tagHeaderLength = 6;
                commFrame = "COM";
                break;

            case 3:
            case 4:
                isv34 = true;
                tagHeaderLength = 10;
                commFrame = "COMM";
                break;

            default:
                return;
        }

        bool unsync = (flags & 0x80) != 0;

        int p = 0;
        int len = body.Length;

        if (isv34 && (flags & 0x40) != 0)
        {
            // An extended header, skipped over. v2.4 counts its own length field in the size and
            // v2.3 does not, which is the whole reason this is read rather than assumed.
            if (len < 4) return;
            int extlen = GetSize(body, p, 4);
            p += 4;
            if (version == 4)
                extlen -= 4;

            if (extlen < 0 || extlen > len - p)
                return;

            p += extlen;
            len -= extlen + 4;
            if (len < 0)
                return;
        }

        while (len >= tagHeaderLength && p + tagHeaderLength <= body.Length)
        {
            int tflags = 0;
            string tag;
            long tlen;

            if (isv34)
            {
                tag = Encoding.ASCII.GetString(body, p, 4);
                p += 4;

                if (version == 3)
                {
                    tlen = BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(p));
                    p += 4;
                }
                else
                {
                    tlen = BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(p));
                    p += 4;

                    // Some encoders write a v2.3 size where a sync-safe one belongs. ffmpeg does
                    // not guess: it looks at where the NEXT frame header would land under each
                    // reading and keeps whichever points at something shaped like a frame id. The
                    // check only matters above 0x7f, because below that the two readings agree.
                    if (tlen > 0x7f)
                    {
                        if (tlen < len)
                        {
                            int cur = p;
                            long syncsafe = SizeToSyncsafe(tlen);

                            if (CheckTag(body, (int)(cur + 2 + syncsafe)) == 1)
                                tlen = syncsafe;
                            else if (CheckTag(body, (int)(cur + 2 + tlen)) != 1)
                                break;
                        }
                        else
                        {
                            tlen = SizeToSyncsafe(tlen);
                        }
                    }
                }

                tflags = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(p));
                p += 2;
            }
            else
            {
                tag = Encoding.ASCII.GetString(body, p, 3);
                p += 3;
                tlen = (body[p] << 16) | (body[p + 1] << 8) | body[p + 2];
                p += 3;
            }

            if (tlen > 1 << 28)
                break;

            len -= tagHeaderLength + (int)tlen;
            if (len < 0)
                break;

            int next = p + (int)tlen;
            if (next > body.Length)
                break;

            if (tlen == 0)
                continue;

            bool tunsync = (tflags & FlagUnsynch) != 0;
            bool tcomp = (tflags & FlagCompression) != 0;
            bool tencr = (tflags & FlagEncryption) != 0;

            int dataStart = p;
            int dataLength = (int)tlen;

            if ((tflags & FlagDataLen) != 0)
            {
                if (tlen < 4) break;
                dataStart += 4;
                dataLength -= 4;
            }

            // Encrypted frames are skipped, as are compressed ones: zlib decompression is not
            // translated, so a compressed frame is skipped rather than read as noise. Both are
            // recorded in the port checklist rather than silently ignored.
            if (tencr || tcomp)
            {
                p = next;
                continue;
            }

            byte[] frame;
            if (unsync || tunsync)
            {
                // Per frame, over the stored bytes. See the header comment: this is the detail
                // that decides whether an unsynchronised file reads or produces mojibake.
                frame = Resynchronise(body, dataStart, dataLength);
            }
            else
            {
                frame = body.AsSpan(dataStart, dataLength).ToArray();
            }

            if (tag.Length > 0 && tag[0] == 'T' && tag != "TXXX" && tag != "TXX")
            {
                ReadTtag(frame, tag, result.Tags);
            }
            else if (tag is "TXXX" or "TXX")
            {
                ReadTtag(frame, tag, result.Tags);
            }
            else if (tag == "USLT" || tag == "ULT")
            {
                ReadUslt(frame, result);
            }
            else if (tag == "PRIV")
            {
                ReadPriv(frame, result);
            }
            else if (tag == commFrame)
            {
                ReadComment(frame, result);
            }
            else if (tag is "APIC" or "PIC")
            {
                ReadApic(frame, isv34, result);
            }
            else if (tag == "CHAP")
            {
                ReadChapter(frame, result);
            }

            p = next;
        }
    }

    /// <summary>
    /// is_tag plus check_tag: whether the four bytes at an offset look like a frame id.
    /// </summary>
    /// <remarks>
    /// Returns 1 for "yes", 0 for "no", -1 when the offset is out of range. All-zero also counts
    /// as valid, because that is the padding that follows the last frame - a tag whose next
    /// candidate position is padding has been read correctly.
    /// </remarks>
    private static int CheckTag(byte[] body, int offset)
    {
        if (offset < 0 || offset + 4 > body.Length)
            return -1;

        if (BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(offset)) == 0)
            return 1;

        for (int i = 0; i < 4; i++)
        {
            byte c = body[offset + i];
            if (!(char.IsAsciiLetterUpper((char)c) || char.IsAsciiDigit((char)c)))
                return 0;
        }

        return 1;
    }

    /// <summary>size_to_syncsafe.</summary>
    private static long SizeToSyncsafe(long size) =>
        ((size & 0x7f000000) >> 3) | ((size & 0x7f0000) >> 2) |
        ((size & 0x7f00) >> 1) | (size & 0x7f);

    /// <summary>get_size: a big-endian sync-safe integer of the given width.</summary>
    private static int GetSize(byte[] body, int offset, int count)
    {
        int v = 0;
        for (int i = 0; i < count; i++)
            v = (v << 7) + (body[offset + i] & 0x7f);
        return v;
    }

    /// <summary>
    /// The de-escaping half of unsynchronisation: every 0xFF 0x00 becomes 0xFF.
    /// </summary>
    private static byte[] Resynchronise(byte[] body, int offset, int length)
    {
        var output = new List<byte>(length);

        for (int i = 0; i < length; i++)
        {
            byte b = body[offset + i];
            output.Add(b);
            if (b == 0xFF && i + 1 < length && body[offset + i + 1] == 0x00)
                i++;
        }

        return output.ToArray();
    }

    // =============================================================================================
    // decode_str
    // =============================================================================================

    /// <summary>
    /// decode_str. Stops at the first U+0000 or when <paramref name="maxread"/> bytes are gone,
    /// and decrements <paramref name="maxread"/> by what it consumed.
    /// </summary>
    /// <remarks>
    /// ffmpeg decodes to UTF-8 through PUT_UTF8; a C# string is already UTF-16, so the UTF-16
    /// encodings append their code units directly and surrogate pairs need no assembly. The
    /// difference is in what the characters are stored as, not in which characters come out.
    ///
    /// The encoding byte is honoured whatever the tag version says. ID3v2.3 defines only
    /// ISO-8859-1 and UTF-16+BOM, and a real file in the corpus uses UTF-8 in a v2.3 tag anyway -
    /// its first frame does, while a frame two later is ISO-8859-1. ffmpeg trusts the byte, so a
    /// reader that validated the encoding against the version would read nothing from that file.
    /// </remarks>
    private static string? DecodeStr(byte[] frame, ref int pos, int encoding, ref int maxread)
    {
        int left = maxread;
        var builder = new StringBuilder();

        if (left == 0)
        {
            maxread = 0;
            return "";
        }

        bool bigEndian = true;

        switch (encoding)
        {
            case EncodingIso8859:
            {
                int ch = 1;
                while (left > 0 && ch != 0)
                {
                    ch = pos < frame.Length ? frame[pos++] : 0;
                    if (ch != 0) builder.Append((char)ch);
                    left--;
                }
                break;
            }

            case EncodingUtf16Bom:
            {
                if ((left -= 2) < 0)
                {
                    maxread = left;
                    return null;
                }

                if (pos + 2 > frame.Length)
                {
                    maxread = left;
                    return null;
                }

                ushort bom = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(pos));
                pos += 2;

                switch (bom)
                {
                    case 0xfffe: bigEndian = false; break;
                    case 0xfeff: break;
                    case 0:
                        // An empty string with no BOM at all, which is a thing that occurs.
                        maxread = left;
                        return "";
                    default:
                        maxread = left;
                        return null;
                }

                goto case EncodingUtf16Be;
            }

            case EncodingUtf16Be:
            {
                int ch = 1;
                while (left > 1 && ch != 0)
                {
                    if (pos + 2 > frame.Length)
                        break;

                    ch = bigEndian
                        ? BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(pos))
                        : BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(pos));
                    pos += 2;
                    left -= 2;

                    if (ch != 0) builder.Append((char)ch);
                }
                if (left < 0)
                    left += 2;      // the last character was never read
                break;
            }

            case EncodingUtf8:
            {
                int start = pos;
                int count = 0;
                while (left > 0)
                {
                    if (pos >= frame.Length) break;
                    byte b = frame[pos++];
                    left--;
                    if (b == 0) break;
                    count++;
                }
                builder.Append(Encoding.UTF8.GetString(frame, start, count));
                break;
            }

            default:
                // Unknown encoding. ffmpeg logs and falls through to produce an empty string
                // rather than reading the bytes under a guess, and so does this.
                break;
        }

        maxread = left;
        return builder.ToString();
    }

    // =============================================================================================
    // read_ttag, read_comment, read_uslt
    // =============================================================================================

    /// <summary>read_ttag: a text frame, with TCON's genre numbers and TXXX's key/value pair.</summary>
    /// <remarks>
    /// Takes the destination dictionary rather than the whole tag, because a CHAP frame's
    /// sub-frames are read into the CHAPTER's own metadata and not the file's - which is what
    /// keeps a chapter titled "Chapter 3" from becoming the title of the track.
    /// </remarks>
    private static void ReadTtag(byte[] frame, string key, Dictionary<string, string> tags)
    {
        int taglen = frame.Length;
        if (taglen < 1)
            return;

        int pos = 0;
        int encoding = frame[pos++];
        taglen--;

        string? value = DecodeStr(frame, ref pos, encoding, ref taglen);
        if (value is null)
            return;

        if (key is "TCON" or "TCO")
        {
            // A numeric genre, written either as "(17)" or as "17". Resolved through ID3v1's
            // table, and left as written when it does not resolve - a genre of "(201)" is not a
            // number this table knows and the text is better than nothing.
            int? genre = ParseGenreNumber(value);
            if (genre is int g && g <= Id3v1.GenreMax)
            {
                string? name = Id3v1.Genre(g);
                if (name is not null)
                    value = name;
            }
        }
        else if (key is "TXXX" or "TXX")
        {
            // The first string is the key and the second is the value, which is how MusicBrainz
            // ids and both ReplayGain conventions are carried.
            string description = value;
            string? actual = DecodeStr(frame, ref pos, encoding, ref taglen);
            if (actual is null || description.Length == 0)
                return;

            tags.TryAdd(description, actual);
            return;
        }
        else if (value.Length == 0)
        {
            return;
        }

        tags.TryAdd(key, value);
    }

    /// <summary>
    /// read_comment: COMM, or COM in v2.2.
    /// </summary>
    /// <remarks>
    /// The description becomes the KEY when it is not empty, which is how a file carries several
    /// distinct comments; only an empty description gives the tag the name "comment". That is why
    /// ffprobe reports "comment" for an ordinary file and something else entirely for a file whose
    /// comment frame is described.
    /// </remarks>
    private static void ReadComment(byte[] frame, Id3Tags result)
    {
        int taglen = frame.Length;
        if (taglen < 4)
            return;

        int pos = 0;
        int encoding = frame[pos++];
        pos += 3;                   // language, which ffmpeg reads and does not use here
        taglen -= 4;

        string key = "comment";

        string? description = DecodeStr(frame, ref pos, encoding, ref taglen);
        if (description is null)
            return;
        if (description.Length > 0)
            key = description;

        string? value = DecodeStr(frame, ref pos, encoding, ref taglen);
        if (value is null)
            return;

        result.Tags.TryAdd(key, value);
    }

    /// <summary>
    /// read_priv and ff_id3v2_parse_priv_dict: a PRIV frame - an owner, then opaque bytes.
    /// </summary>
    /// <remarks>
    /// PRIV is how anything that is not a tag rides along inside an ID3v2 tag: Apple's HLS
    /// transport-stream timestamp, Windows Media's unique file id, a store's purchase record. The
    /// bytes are not text and the frame says nothing about what they are, so ffmpeg does not try to
    /// interpret them - it ESCAPES them into a printable string, which is both halves of this
    /// translation.
    ///
    /// The frame is an ISO-8859-1 owner identifier, NUL-terminated, and everything after it is the
    /// payload - there is no length field, so "the rest of the frame" is the length. The key
    /// becomes "id3v2_priv." + owner, and each payload byte is written as itself when it is
    /// printable ASCII and as `\xNN` - lower-case hex - when it is not. A backslash is escaped
    /// too, which is what makes the escaping reversible: without that rule a payload containing a
    /// literal "\x41" would be indistinguishable from the byte 0x41.
    ///
    /// The escaping is exactly ffmpeg's, because the writer is its inverse: `id3v2_put_priv`
    /// unescapes `\xNN` on the way in, so this round-trips through ffmpeg - which is what makes
    /// `-metadata id3v2_priv.Owner=...` a usable oracle for a frame nothing else can produce.
    ///
    /// AV_DICT_DONT_OVERWRITE in the C, so the FIRST frame with a given owner wins and a second is
    /// discarded - hence TryAdd rather than an assignment.
    /// </remarks>
    private static void ReadPriv(byte[] frame, Id3Tags result)
    {
        int taglen = frame.Length;
        int pos = 0;

        string? owner = DecodeStr(frame, ref pos, EncodingIso8859, ref taglen);
        if (owner is null || taglen < 0)
            return;

        var escaped = new StringBuilder(taglen);

        for (int i = 0; i < taglen && pos + i < frame.Length; i++)
        {
            byte b = frame[pos + i];

            if (b < 32 || b > 126 || b == (byte)'\\')
                escaped.Append('\\').Append('x').Append(b.ToString("x2", CultureInfo.InvariantCulture));
            else
                escaped.Append((char)b);
        }

        result.Tags.TryAdd($"id3v2_priv.{owner}", escaped.ToString());
    }

    /// <summary>
    /// read_uslt: unsynchronised lyrics.
    /// </summary>
    /// <remarks>
    /// The key is assembled as "lyrics-[descriptor-]language", because, as the C's own comment
    /// puts it, FFmpeg does not support hierarchical metadata so the keys are concatenated.
    /// </remarks>
    private static void ReadUslt(byte[] frame, Id3Tags result)
    {
        int taglen = frame.Length;
        if (taglen < 4)
            return;

        int pos = 0;
        int encoding = frame[pos++];
        taglen--;

        string language = Encoding.ASCII.GetString(frame, pos, 3);
        pos += 3;
        taglen -= 3;

        string? descriptor = DecodeStr(frame, ref pos, encoding, ref taglen);
        if (descriptor is null || taglen < 0)
            return;

        string? text = DecodeStr(frame, ref pos, encoding, ref taglen);
        if (text is null || taglen < 0)
            return;

        string key = descriptor.Length > 0
            ? $"lyrics-{descriptor}-{language}"
            : $"lyrics-{language}";

        result.Tags.TryAdd(key, text);
    }

    /// <summary>
    /// ff_id3v2_mime_tags, reduced to the mapping this needs.
    /// </summary>
    /// <remarks>
    /// "image/jpg" is in ffmpeg's table beside "image/jpeg" because files carry both, and the
    /// last two entries are ID3v2.2's three-character image format codes rather than mime types
    /// at all. A mimetype that is not in this table makes ffmpeg SKIP the frame rather than guess
    /// from the bytes - unlike MP4's covr, where it sniffs the PNG signature. Two formats, two
    /// behaviours, and both are translated as they stand.
    /// </remarks>
    private static readonly (string Mime, string Canonical)[] Id3v2MimeTags =
    [
        ("image/gif", "image/gif"),
        ("image/jpeg", "image/jpeg"),
        ("image/jpg", "image/jpeg"),
        ("image/png", "image/png"),
        ("image/tiff", "image/tiff"),
        ("image/bmp", "image/bmp"),
        ("image/webp", "image/webp"),
        ("JPG", "image/jpeg"),      // ID3v2.2
        ("PNG", "image/png"),       // ID3v2.2
    ];

    /// <summary>
    /// read_apic: an embedded picture.
    /// </summary>
    /// <remarks>
    /// The mimetype is a NUL-terminated string in v2.3 and v2.4 and a bare three-character format
    /// code in v2.2 - "JPG", with no terminator - so the version decides how many bytes to
    /// consume before the picture type byte. Reading the wrong one puts every subsequent field one
    /// place out, and since what follows is a description and then binary data, the result is a
    /// picture that starts a few bytes into itself: still an image file to look at, and corrupt.
    ///
    /// The description is decoded and discarded here. ffmpeg keeps it, and right-strips spaces
    /// from it, because some writers pad the description to make several APIC frames with
    /// otherwise identical descriptions unique - which matters when all the pictures are kept.
    /// This keeps the first picture only, so the description has no work to do; the padding
    /// behaviour is recorded in the checklist rather than translated.
    /// </remarks>
    private static void ReadApic(byte[] frame, bool isv34, Id3Tags result)
    {
        int taglen = frame.Length;

        if (taglen <= 4 || (!isv34 && taglen <= 6))
            return;

        int pos = 0;
        int encoding = frame[pos++];
        taglen--;

        string mimetype;

        if (isv34)
        {
            // avio_get_str: up to taglen bytes, stopping at the NUL, which is consumed.
            int start = pos;
            while (pos < frame.Length && frame[pos] != 0)
                pos++;
            if (pos >= frame.Length)
                return;

            mimetype = Encoding.ASCII.GetString(frame, start, pos - start);
            pos++;                                  // the terminator
            taglen -= pos - start;
        }
        else
        {
            if (pos + 3 > frame.Length)
                return;
            mimetype = Encoding.ASCII.GetString(frame, pos, 3);
            pos += 3;
            taglen -= 3;
        }

        string? canonical = null;
        foreach ((string mime, string c) in Id3v2MimeTags)
        {
            if (string.Equals(mime, mimetype, StringComparison.OrdinalIgnoreCase))
            {
                canonical = c;
                break;
            }
        }

        // An unknown mimetype is skipped, as in the C. Keeping the bytes under a guessed type is
        // how a library ends up with a cover it cannot display and no way to tell why.
        if (canonical is null)
            return;

        if (pos >= frame.Length)
            return;

        pos++;                                      // picture type
        taglen--;

        if (DecodeStr(frame, ref pos, encoding, ref taglen) is null)
            return;

        if (taglen <= 0 || pos + taglen > frame.Length)
            return;

        result.AttachedPicture ??= frame.AsSpan(pos, taglen).ToArray();
        result.AttachedPictureMimeType ??= canonical;
    }

    /// <summary>
    /// read_chapter: one CHAP frame.
    /// </summary>
    /// <remarks>
    /// THE THING WORTH KNOWING ABOUT CHAPTERS IN ID3: ffmpeg never reads CTOC at all. It builds
    /// its chapter list from the CHAP frames in file order and ignores the table of contents
    /// entirely, which is why a CHAP frame that no CTOC references - explicitly permitted by §4.2
    /// of the chapter addendum, and the case podcast tooling has argued both sides of - needs no
    /// special handling here. A parser that insisted on a CTOC would read nothing from such a
    /// file; this one cannot, because it never looks.
    ///
    /// The layout: a NUL-terminated element id, then start and end in milliseconds, then start and
    /// end BYTE offsets which are skipped - ffmpeg writes 0xFFFFFFFF in them to mean "absent", and
    /// a reader that took that for a real offset would seek four gigabytes into a three-minute
    /// file. After that come embedded sub-frames, conventionally a TIT2 carrying the title.
    ///
    /// The sub-frame sizes are read with a plain big-endian 32-bit value and NOT a sync-safe one,
    /// even in a v2.4 tag. That is what ffmpeg does, so it is what files contain.
    /// </remarks>
    private static void ReadChapter(byte[] frame, Id3Tags result)
    {
        int len = frame.Length;
        int pos = 0;

        // Encoding 0 - the element id is ISO-8859-1 by definition, not by the frame's encoding
        // byte, because it is an identifier rather than display text.
        string? elementId = DecodeStr(frame, ref pos, EncodingIso8859, ref len);
        if (elementId is null)
            return;

        if (len < 16)
            return;

        uint start = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(pos));
        uint end = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(pos + 4));
        pos += 16;                  // the two times, then the two byte offsets
        len -= 16;

        var chapterTags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        while (len > 10 && pos + 10 <= frame.Length)
        {
            string tag = Encoding.ASCII.GetString(frame, pos, 4);
            pos += 4;
            long taglen = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(pos));
            pos += 4;
            pos += 2;               // the sub-frame's flags
            len -= 10;

            if (taglen < 0 || taglen > len || pos + taglen > frame.Length)
                return;

            if (tag.Length > 0 && tag[0] == 'T')
                ReadTtag(frame.AsSpan(pos, (int)taglen).ToArray(), tag, chapterTags);

            pos += (int)taglen;
            len -= (int)taglen;
        }

        ApplyConvTo(chapterTags, Conv34);
        ApplyConvTo(chapterTags, Conv4);

        // avpriv_new_chapter is given the element id as the title and the chapter's own metadata
        // is then copied over it, so a TIT2 sub-frame wins and the element id is the fallback.
        string title = chapterTags.TryGetValue("title", out string? t) && t.Length > 0
            ? t
            : elementId;

        result.Chapters.Add(new Id3Chapter(elementId, start, end, title));
    }

    private static int? ParseGenreNumber(string value)
    {
        ReadOnlySpan<char> span = value.AsSpan().Trim();

        if (span.Length > 2 && span[0] == '(')
        {
            int close = span.IndexOf(')');
            if (close > 1 && int.TryParse(span[1..close], NumberStyles.None,
                                          CultureInfo.InvariantCulture, out int inner))
                return inner;
        }

        return int.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out int plain)
            ? plain
            : null;
    }

    // =============================================================================================
    // merge_date
    // =============================================================================================

    /// <summary>
    /// merge_date: TYER, TDAT and TIME assembled into one "YYYY-MM-DD hh:mm".
    /// </summary>
    /// <remarks>
    /// Each part is used only if it is exactly four digits, and each is removed from the tag set
    /// whether or not the ones after it are present - so a file with only a year ends up with
    /// date="2006" and no TYER. TDAT is stored DDMM and written out as -MM-DD: the halves are
    /// swapped on the way through, which is easy to get backwards and gives a plausible wrong
    /// date rather than an obvious one.
    /// </remarks>
    private static void MergeDate(Id3Tags result)
    {
        string? year = TakeDateTag(result, "TYER") ?? TakeDateTag(result, "TYE");
        if (year is null)
            return;

        var date = new StringBuilder(year);

        string? dayMonth = TakeDateTag(result, "TDAT") ?? TakeDateTag(result, "TDA");
        if (dayMonth is not null)
        {
            date.Append('-').Append(dayMonth, 2, 2).Append('-').Append(dayMonth, 0, 2);

            string? time = TakeDateTag(result, "TIME") ?? TakeDateTag(result, "TIM");
            if (time is not null)
                date.Append(' ').Append(time, 0, 2).Append(':').Append(time, 2, 2);
        }

        result.Tags["date"] = date.ToString();
    }

    /// <summary>
    /// get_date_tag plus the removal: the value only if it is four digits, and gone either way.
    /// </summary>
    private static string? TakeDateTag(Id3Tags result, string key)
    {
        if (!result.Tags.TryGetValue(key, out string? value))
            return null;

        result.Tags.Remove(key);

        if (value.Length != 4)
            return null;

        foreach (char c in value)
            if (!char.IsAsciiDigit(c))
                return null;

        return value;
    }

    private static void ApplyConv(Id3Tags result, (string From, string To)[] table) =>
        ApplyConvTo(result.Tags, table);

    private static void ApplyConvTo(Dictionary<string, string> tags, (string From, string To)[] table)
    {
        foreach ((string from, string to) in table)
        {
            if (!tags.TryGetValue(from, out string? value))
                continue;

            tags.Remove(from);
            tags.TryAdd(to, value);
        }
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
}
