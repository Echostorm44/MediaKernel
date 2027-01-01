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
// 1. Unsynchronisation is per FRAME IN ID3v2.4 and the frame size counts the escaped bytes.
//    ffmpeg reads `tlen` bytes and de-escapes them in place (id3v2.c:998) for every version, so
//    the stored length is the one in the header and the frame headers themselves are never
//    escaped. Treating THAT as a whole-tag transform leaves every size describing a buffer that
//    no longer exists.
//
//    ID3v2.3 IS THE OTHER WAY ROUND AND THIS READER NOW SAYS SO, which is its one deliberate
//    divergence from ffmpeg: v2.3 has no per-frame flag, the header bit means the whole tag was
//    escaped, and the sizes describe the data once the escapes come out. One file in the user's
//    15,382 tagged MP3s is like that, and read ffmpeg's way a single 0xFF 0x00 pair cost it nine
//    of its fifteen frames. See WholeTagUnsynchronisation, which takes that reading only when it
//    accounts for more of the tag, so nothing ffmpeg reads correctly reads differently here.
// 2. A v2.4 frame size is supposed to be sync-safe and some encoders write a v2.3 size instead.
//    ffmpeg does not guess: it looks at where the NEXT frame header would land under each reading
//    and takes whichever one points at something that looks like a frame id.
// 3. A v2.3 date is spread across three frames - TYER, TDAT and TIME - and merge_date assembles
//    them into one "YYYY-MM-DD hh:mm". TDAT is DDMM and the output is -MM-DD, so the two halves
//    are swapped on the way through.

using System;
using System.Buffers;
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

        /// <summary>What the file declares about each picture, without the pictures. See PictureSummary.</summary>
        public List<PictureSummary> PictureSummaries { get; } = new();

        /// <summary>
        /// EVERY picture in the tag, with its bytes, when the payloads were read at all.
        /// </summary>
        /// <remarks>
        /// <see cref="AttachedPicture"/> is the FIRST picture and the one field a player needs.
        /// This list exists because a writer needs the rest: a read-modify-write that knows only
        /// the first picture writes back only the first picture, and types it front cover because
        /// that is all a lone byte array can say. Measured over the user's libraries, that cost
        /// 3,291 picture frames in the music and 5,741 in the audiobooks their stated type - 3,275
        /// of them typed "other" and 14 a back cover - and destroyed every picture after the first
        /// in 121 files, one of them a single track carrying four.
        ///
        /// A frame whose payload is EMPTY is not in here, because it is not a picture: 5,417 APIC
        /// frames in the audiobooks carry a MIME type, a type byte and no image, and a tag writer
        /// that reproduced them would be preserving a frame that displays as a broken cover.
        /// </remarks>
        public List<EmbeddedPicture> Pictures { get; } = new();

        /// <summary>The CHAP frames, in the order the file carries them.</summary>
        public List<Id3Chapter> Chapters { get; } = new();

        /// <summary>The POPM frames, in the order the file carries them.</summary>
        /// <remarks>
        /// One per owner is what the specification expects, so this is a list rather than a
        /// single value - see <see cref="MediaMetadata.Ratings"/>.
        /// </remarks>
        public List<TrackRating> Ratings { get; } = new();

        /// <summary>The PCNT frame's counter, if the tag has one.</summary>
        public long? PlayCount { get; set; }

        /// <summary>The USLT frames, in the order the file carries them.</summary>
        /// <remarks>
        /// A LIST, AND POPULATED ALONGSIDE the "lyrics-[descriptor-]language" key in
        /// <see cref="Tags"/> rather than instead of it. The key is what ffmpeg produces and what
        /// everything downstream of this reader already consumes; the list is what a writer needs,
        /// because a USLT frame has a language and a descriptor and a flat dictionary value has
        /// neither. Both are filled on every read - the fields were already being parsed.
        /// </remarks>
        public List<UnsynchronisedLyrics> UnsynchronisedLyrics { get; } = new();

        /// <summary>The SYLT frames, in the order the file carries them.</summary>
        public List<SynchronisedLyrics> SynchronisedLyrics { get; } = new();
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
    /// <param name="stream">The stream, positioned at the tag.</param>
    /// <param name="tags">The tags read.</param>
    /// <param name="readPictureData">
    /// Whether to copy the APIC payload into <see cref="Id3Tags.AttachedPicture"/>. False gives
    /// the picture SUMMARIES and not the pictures: the summary is built from the frame header,
    /// so a caller that only wants to know a cover is there and how big it is pays nothing for
    /// it. A library scan is that caller - see MediaScanner.
    /// </param>
    public static bool TryRead(Stream stream, out Id3Tags tags, bool readPictureData = true)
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

            // POOLED, because this buffer is the size of the cover art. An ID3v2 tag's body is a
            // few hundred bytes of text plus whatever the APIC frame holds, and in the user's
            // library that is routinely 50-200 KB per file; a 6,500-file scan was handing the GC
            // the whole library's artwork twice over. Nothing retains it - every frame reader
            // copies what it keeps out of this buffer - which is what makes renting safe here.
            byte[] body = ArrayPool<byte>.Shared.Rent(len);
            try
            {
                if (!ReadExactly(stream, body.AsSpan(0, len)))
                {
                    stream.Position = off;
                    break;
                }

                Id3v2Parse(body.AsSpan(0, len), version, flags, result, readPictureData);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(body);
            }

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

    private static void Id3v2Parse(ReadOnlySpan<byte> body, byte version, byte flags,
                                   Id3Tags result, bool readPictureData)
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

        // AN ID3v2.3 TAG UNSYNCHRONISED AS A WHOLE IS DE-ESCAPED AS A WHOLE, here, before a frame
        // header is read - because in such a tag the frame sizes describe this body and not the
        // one on disk. The per-frame de-escaping below is then switched off for it: running it
        // again over bytes already de-escaped would eat a genuine 0xFF 0x00 out of a payload.
        // See WholeTagUnsynchronisation, which is where the divergence from ffmpeg is argued and
        // which returns null for every tag ffmpeg reads correctly.
        if (WholeTagUnsynchronisation(body, version, flags) is byte[] deEscaped)
        {
            body = deEscaped;
            unsync = false;
        }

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
                tag = Encoding.ASCII.GetString(body.Slice(p, 4));
                p += 4;

                if (version == 3)
                {
                    tlen = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(p));
                    p += 4;
                }
                else
                {
                    tlen = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(p));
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

                tflags = BinaryPrimitives.ReadUInt16BigEndian(body.Slice(p));
                p += 2;
            }
            else
            {
                tag = Encoding.ASCII.GetString(body.Slice(p, 3));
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

            // A PICTURE FRAME IS HANDLED BEFORE THE COPY BELOW, and it is the only frame that is.
            //
            // Every other frame here is text measured in bytes, so copying it out of the body
            // costs nothing worth naming. An APIC frame is the cover art - 204 KB in the file this
            // was measured on - and the generic copy made it the SECOND of three full-size copies
            // per file: the tag body, this array, and then the payload sliced out of it again
            // inside ReadApic. Three copies of a JPEG to produce a summary that is built entirely
            // from the frame header and needs none of them.
            //
            // The unsynchronised case still allocates, because de-escaping has to write its output
            // somewhere. That is one file in 6,386 of the user's library, and it reads correctly,
            // which is the part that matters.
            if (tag is "APIC" or "PIC")
            {
                ReadApic(
                    unsync || tunsync
                        ? Resynchronise(body, dataStart, dataLength)
                        : body.Slice(dataStart, dataLength),
                    isv34, result, readPictureData);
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
                frame = body.Slice(dataStart, dataLength).ToArray();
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
            // SYLT in v2.3 and v2.4, SLT in v2.2 - the same three-character shortening every
            // other v2.2 id in this dispatch uses. FFmpeg has no branch for either.
            else if (tag is "SYLT" or "SLT")
            {
                ReadSylt(frame, result);
            }
            else if (tag == "PRIV")
            {
                ReadOwnedBytes(frame, "id3v2_priv.", result);
            }
            // A unique file identifier has a PRIV frame's layout: an owner, then up to 64 bytes.
            // FFmpeg has no branch for it. MusicBrainz keeps its recording id here.
            else if (tag is "UFID" or "UFI")
            {
                ReadOwnedBytes(frame, "id3v2_ufid.", result);
            }
            else if (tag == commFrame)
            {
                ReadComment(frame, result);
            }
            else if (tag is "POPM" or "POP")
            {
                ReadPopm(frame, result);
            }
            else if (tag is "PCNT" or "CNT")
            {
                ReadPcnt(frame, result);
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
    private static int CheckTag(ReadOnlySpan<byte> body, int offset)
    {
        if (offset < 0 || offset + 4 > body.Length)
            return -1;

        if (BinaryPrimitives.ReadUInt32BigEndian(body.Slice(offset)) == 0)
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
    private static int GetSize(ReadOnlySpan<byte> body, int offset, int count)
    {
        int v = 0;
        for (int i = 0; i < count; i++)
            v = (v << 7) + (body[offset + i] & 0x7f);
        return v;
    }

    /// <summary>
    /// How far a frame walk gets through a tag body, and how many frames it reads on the way.
    /// </summary>
    /// <remarks>
    /// MEASURES A READING OF A TAG RATHER THAN READING IT. Two readings of an unsynchronised
    /// ID3v2.3 tag are possible and only one of them is right for any given file (see
    /// <see cref="WholeTagUnsynchronisation"/>), so something has to say which accounts for more of
    /// the tag. Both the reader and the tag writer ask that question, and they ask it here rather
    /// than each with its own copy: two walks that could drift would make the measurement that
    /// chooses between two readings a measurement of something else.
    ///
    /// It stops where a walk stops - a zero where a frame id belongs, which is padding, or a size
    /// that runs off the end - and reports where it stopped. It does not validate the ids, because
    /// the thing it is measuring is exactly whether the sizes chain up.
    /// </remarks>
    internal static void WalkFrames(ReadOnlySpan<byte> body, int major, bool extendedHeader,
                                    out int reach, out int count)
    {
        int at = 0;
        count = 0;

        if (major != 2 && extendedHeader && body.Length >= 4)
        {
            // v2.4 counts its own length field in the size and v2.3 does not.
            int extended = major == 4
                ? GetSize(body, 0, 4)
                : (int)BinaryPrimitives.ReadUInt32BigEndian(body) + 4;

            if (extended < 0 || extended > body.Length)
            {
                reach = 0;
                return;
            }

            at = extended;
        }

        int frameHeaderLength = major == 2 ? 6 : 10;

        while (at + frameHeaderLength <= body.Length)
        {
            if (body[at] == 0)
                break;

            int frameSize = major switch
            {
                2 => (body[at + 3] << 16) | (body[at + 4] << 8) | body[at + 5],
                4 => GetSize(body, at + 4, 4),
                _ => (int)BinaryPrimitives.ReadUInt32BigEndian(body.Slice(at + 4)),
            };

            if (frameSize < 0 || at + frameHeaderLength + frameSize > body.Length)
                break;

            at += frameHeaderLength + frameSize;
            count++;
        }

        reach = at;
    }

    /// <summary>
    /// The de-escaped body of an ID3v2.3 tag whose sizes describe the data with the escapes
    /// already removed, or null when the tag reads the way ffmpeg reads it.
    /// </summary>
    /// <remarks>
    /// A DELIBERATE DIVERGENCE FROM FFMPEG, ON THE READ SIDE, AND THE ONLY ONE HERE.
    ///
    /// ffmpeg treats unsynchronisation as per frame for every version: id3v2.c reads `tlen` bytes
    /// and de-escapes them in place, so a frame's size is taken to describe the bytes AS STORED.
    /// ID3v2.4 says precisely that - unsynchronisation is a per-frame flag and the size counts the
    /// escapes - and there ffmpeg is right and this returns null.
    ///
    /// ID3v2.3 says something else. It has no per-frame flag at all: the tag header's bit means
    /// the scheme has been applied to the WHOLE tag, and the frame sizes in such a tag describe
    /// the data as it will be once the escapes are taken out. Read ffmpeg's way, the first escape
    /// byte puts the walk permanently out of step with the frame headers.
    ///
    /// MEASURED, on the one file in the user's 15,382 tagged MP3s whose tag header sets the flag:
    /// a 2,534-byte tag containing a SINGLE 0xFF 0x00 pair. Walked as stored it reads 6 frames and
    /// 185 bytes; walked de-escaped it reads 15 frames and 402 bytes and ends on padding. The nine
    /// it missed are TRCK, TPOS, TYER, TDRC, RGAD, three ReplayGain TXXX frames and TCON - a third
    /// of the tag, including the genre and the whole of the track numbering.
    ///
    /// WHICH READING IS CHOSEN IS MEASURED, NOT ASSUMED. The de-escaped reading is taken only when
    /// it accounts for more of the tag than the stored reading does, so a v2.3 tag that sets the
    /// flag and means it per frame - which is what an encoder following ffmpeg would write - still
    /// reads exactly as ffmpeg reads it. No file that read correctly before reads differently now.
    /// </remarks>
    private static byte[]? WholeTagUnsynchronisation(ReadOnlySpan<byte> body, byte version,
                                                     byte flags)
    {
        if (version != 3 || (flags & 0x80) == 0)
            return null;

        byte[] deEscaped = Resynchronise(body, 0, body.Length);

        // Nothing was escaped, so the two readings are the same bytes and the question is moot.
        if (deEscaped.Length == body.Length)
            return null;

        bool extendedHeader = (flags & 0x40) != 0;

        WalkFrames(body, version, extendedHeader, out int storedReach, out int _);
        WalkFrames(deEscaped, version, extendedHeader, out int deEscapedReach, out int _);

        return deEscapedReach > storedReach ? deEscaped : null;
    }

    /// <summary>
    /// The de-escaping half of unsynchronisation: every 0xFF 0x00 becomes 0xFF.
    /// </summary>
    private static byte[] Resynchronise(ReadOnlySpan<byte> body, int offset, int length)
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
    private static string? DecodeStr(ReadOnlySpan<byte> frame, ref int pos, int encoding,
                                     ref int maxread)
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

                ushort bom = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(pos));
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
                        ? BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(pos))
                        : BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(pos));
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
                builder.Append(Encoding.UTF8.GetString(frame.Slice(start, count)));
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
    private static void ReadOwnedBytes(byte[] frame, string keyPrefix, Id3Tags result)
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

        result.Tags.TryAdd(keyPrefix + owner, escaped.ToString());
    }

    /// <summary>
    /// POPM, the popularimeter: an owner, one rating byte and an optional counter.
    /// </summary>
    /// <remarks>
    /// <para>
    /// NO FFMPEG FUNCTION TO TRANSLATE. libavformat does not mention POPM anywhere - nor PCNT -
    /// so there is nothing to port and nothing to compare against. This is written from the ID3v2
    /// specification, and the gate proves it the way round that is available: the frame is
    /// hand-built, ffmpeg is asked to read the tag containing it, and it must come back with
    /// every other frame intact. That says the frame is well formed enough that a reader walks
    /// past it correctly, which is the only claim ffmpeg can make about a frame it ignores.
    /// </para>
    /// <para>
    /// THE LAYOUT, and every part of it has a way to go wrong.
    /// </para>
    /// <para>
    /// The owner is ISO-8859-1 and NUL-terminated, and the specification calls it an email
    /// address. It is not one in practice: the user's library has application names, user names
    /// and bare strings in that position. It is read as an opaque key, never parsed.
    /// </para>
    /// <para>
    /// One rating byte follows. 0 means unrated, 1 is worst, 255 is best, and the specification
    /// says nothing about stars - so the byte is kept and the mapping is the caller's.
    /// </para>
    /// <para>
    /// THE COUNTER IS OPTIONAL AND ITS LENGTH IS NOT FOUR. The specification makes it four bytes
    /// and then says that when it fills, "one byte is inserted in front of the counter" - so the
    /// field is a big-endian integer of whatever length remains, and a reader that insists on
    /// four either refuses a legal frame or reads a 5-byte counter as a 4-byte one and is wrong
    /// by a factor of 256. A frame may also end after the rating byte, with no counter at all.
    /// Every one of the user's 2,857 POPM frames happens to carry exactly four bytes, all zero,
    /// which is precisely the coverage that would let a wrong implementation pass unnoticed.
    /// </para>
    /// <para>
    /// A counter longer than eight bytes cannot fit a signed 64-bit integer. Rather than wrap -
    /// which would report a vast play count as a small one - the high bytes are checked and the
    /// value saturates, because "at least this many" is true and a wrapped number is not.
    /// </para>
    /// </remarks>
    private static void ReadPopm(byte[] frame, Id3Tags result)
    {
        int taglen = frame.Length;
        int pos = 0;

        string? owner = DecodeStr(frame, ref pos, EncodingIso8859, ref taglen);

        // No terminator, or nothing left for the rating byte: the frame is truncated and a
        // rating invented from a partial frame would be worse than none.
        if (owner is null || pos >= frame.Length)
            return;

        byte rating = frame[pos];
        pos++;

        long? counter = pos < frame.Length ? BigEndianCounter(frame, pos) : null;

        result.Ratings.Add(new TrackRating(RatingMechanism.Id3v2Popm,
            rating.ToString(CultureInfo.InvariantCulture),
            PopmByte: rating, Owner: owner, PlayCount: counter));
    }

    /// <summary>
    /// PCNT, the play counter: the whole frame is one big-endian integer.
    /// </summary>
    /// <remarks>
    /// Four bytes at minimum, growing a byte at a time as it fills, exactly as POPM's counter
    /// does - the same reader serves both. READ AND NEVER WRITTEN: see
    /// <see cref="MediaMetadata.PlayCount"/> for why a file-wide counter with no owner is a field
    /// this library will keep but not create.
    ///
    /// The FIRST frame wins. A second PCNT is not legal - the specification allows one per tag -
    /// and a file carrying two has no way to say which is current, so the one a reader meets
    /// first is the one that survives, as it is for PRIV.
    /// </remarks>
    private static void ReadPcnt(byte[] frame, Id3Tags result)
    {
        if (frame.Length < 4)
            return;

        result.PlayCount ??= BigEndianCounter(frame, 0);
    }

    /// <summary>
    /// An ID3v2 counter: a big-endian integer filling the rest of the frame.
    /// </summary>
    /// <remarks>
    /// Leading zero bytes are skipped before the width is judged, so a nine-byte counter holding
    /// a small number is read rather than refused - a writer that grew the field and never shrank
    /// it produces exactly that, and the value is perfectly representable.
    /// </remarks>
    private static long BigEndianCounter(byte[] frame, int from)
    {
        int at = from;
        while (at < frame.Length && frame[at] == 0)
            at++;

        // Nine or more significant bytes cannot be held, let alone eight whose top bit is set.
        // Saturating states a floor that is true; wrapping states a number that is false.
        if (frame.Length - at > 8 || (frame.Length - at == 8 && frame[at] > 0x7F))
            return long.MaxValue;

        long value = 0;
        for (; at < frame.Length; at++)
            value = (value << 8) | frame[at];

        return value;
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

        // The modelled form, beside the flat key rather than instead of it. The key is the only
        // thing ffmpeg produces and is what everything downstream already reads; the language,
        // the descriptor and the declared encoding are what a writer needs and what a dictionary
        // value cannot carry.
        result.UnsynchronisedLyrics.Add(
            new UnsynchronisedLyrics(language, descriptor, text, (Id3TextEncoding)(byte)encoding));
    }

    /// <summary>
    /// SYLT: synchronised lyrics or text. There is no ffmpeg function to name here.
    /// </summary>
    /// <remarks>
    /// FFmpeg HAS NO SYLT CODE, in either direction - see the header of Lyrics.cs for what stood
    /// in for the usual translate-and-compare. This is written from section 4.10 of the ID3v2.3
    /// informal standard and section 4.9 of the ID3v2.4 frames document, which define the frame
    /// identically apart from two extra content types in v2.4.
    ///
    /// Layout: one encoding byte, three language bytes, a timestamp-format byte, a content-type
    /// byte, a terminated content descriptor, and then one terminated string plus a 32-bit
    /// big-endian stamp repeated to the end of the frame.
    ///
    /// THE TERMINATOR IS NOT ALWAYS ONE BYTE, which is the trap this frame shares with every
    /// other frame carrying text and gets wrong more easily because it has many strings rather
    /// than one or two. Under the two UTF-16 encodings a string ends at two NULs ON AN EVEN
    /// BOUNDARY from its start; scanning for any adjacent 00 00 pair finds a false terminator
    /// inside a perfectly ordinary character pair such as U+1000 followed by U+0041. That is
    /// handled by reusing <see cref="DecodeStr"/>, which steps two bytes at a time, rather than
    /// by a second scan written here - and the gate feeds it exactly that byte sequence.
    /// </remarks>
    private static void ReadSylt(byte[] frame, Id3Tags result)
    {
        // The fixed part: encoding, three language bytes, timestamp format, content type.
        const int SyltFixedHeader = 6;

        int taglen = frame.Length;
        if (taglen < SyltFixedHeader)
            return;

        int pos = 0;
        int encoding = frame[pos++];
        string language = Encoding.ASCII.GetString(frame, pos, 3);
        pos += 3;
        var timestampFormat = (SynchronisedTimestampFormat)frame[pos++];
        var contentType = (SynchronisedTextType)frame[pos++];
        taglen -= SyltFixedHeader;

        string? descriptor = DecodeStr(frame, ref pos, encoding, ref taglen);
        if (descriptor is null || taglen < 0)
            return;

        var lyrics = new SynchronisedLyrics
        {
            Language = language,
            Descriptor = descriptor,
            ContentType = contentType,
            TimestampFormat = timestampFormat,
            TextEncoding = (Id3TextEncoding)(byte)encoding,
        };

        while (taglen > 0)
        {
            int textStart = pos;
            string? text = DecodeStr(frame, ref pos, encoding, ref taglen);

            // pos == textStart is the one that matters and it is not defensive padding: given a
            // single trailing byte under a UTF-16 encoding, DecodeStr returns an empty string
            // without consuming it, which loops forever on a frame one byte longer than its
            // last complete sync.
            if (text is null || taglen < 0 || pos == textStart)
                break;

            // A truncated final sync ends the walk and keeps everything before it. A file whose
            // last stamp was cut off still has the rest of its lyrics, and there is no stamp to
            // invent for the orphaned text.
            if (taglen < 4 || pos + 4 > frame.Length)
                break;

            uint stamp = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(pos));
            pos += 4;
            taglen -= 4;

            lyrics.Entries.Add(new SynchronisedTextEntry(stamp, text));
        }

        // KEPT EVEN WITH NO SYNCS AT ALL. The header alone states a language, a descriptor and a
        // content type, and an empty frame that is present is a different fact from no frame.
        result.SynchronisedLyrics.Add(lyrics);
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
    /// <summary>
    /// A container's picture-type byte as the enum, without inventing a type for a value no
    /// specification defines.
    /// </summary>
    /// <remarks>
    /// ID3v2's table runs 0 to 20 and both FLAC and Vorbis use the same numbering, which is why
    /// this is shared rather than per-container. A value outside it maps to
    /// <see cref="PictureType.Other"/> - which IS the specification's 0 - rather than being
    /// cast blindly into the enum, because an enum holding 97 would be printed as "97" by
    /// everything downstream and compared equal to nothing.
    /// </remarks>
    internal static PictureType ToPictureType(byte value) =>
        value <= (byte)PictureType.PublisherLogo ? (PictureType)value : PictureType.Other;

    private static void ReadApic(ReadOnlySpan<byte> frame, bool isv34, Id3Tags result,
                                 bool readPictureData)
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

            mimetype = Encoding.ASCII.GetString(frame.Slice(start, pos - start));
            pos++;                                  // the terminator
            taglen -= pos - start;
        }
        else
        {
            if (pos + 3 > frame.Length)
                return;
            mimetype = Encoding.ASCII.GetString(frame.Slice(pos, 3));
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

        // THE TYPE BYTE AND THE DESCRIPTION WERE BOTH STEPPED OVER HERE, which was faithful to
        // the shape of read_apic and not to what ffmpeg does with them: ff_id3v2_parse_apic puts
        // the description on the attached-picture stream as `title` and the type as `comment`,
        // so `ffprobe -show_streams` prints `tag:comment=Cover (front)` for a file this reader
        // described as a cover of unknown kind. They are kept now - a scan over a library needs
        // to tell a front cover from a 32x32 file icon, and the bytes it would need to guess
        // from are exactly what a scan is trying not to read.
        byte pictureType = frame[pos];
        pos++;
        taglen--;

        string? description = DecodeStr(frame, ref pos, encoding, ref taglen);

        if (description is null)
            return;

        if (taglen <= 0 || pos + taglen > frame.Length)
            return;

        result.PictureSummaries.Add(new PictureSummary(
            ToPictureType(pictureType),
            canonical,
            description.Length > 0 ? description : null,
            taglen));

        // THE SUMMARY ABOVE IS COMPLETE WITHOUT THIS. Everything in it - the type, the MIME type,
        // the description and the byte length - came out of the frame header, so a caller that
        // only needs to know a cover is present and how large it is never touches the payload.
        if (!readPictureData)
            return;

        byte[] data = frame.Slice(pos, taglen).ToArray();

        result.AttachedPicture ??= data;
        result.AttachedPictureMimeType ??= canonical;

        // And the whole picture, for a writer rather than a player. See Id3Tags.Pictures.
        result.Pictures.Add(new EmbeddedPicture
        {
            Type = ToPictureType(pictureType),
            MimeType = canonical,
            Description = description.Length > 0 ? description : null,
            Data = data,
        });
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
    ///
    /// WHAT IT DOES NOT DO ANY MORE IS OVERWRITE A FULLER DATE, which is this reader's second
    /// deliberate divergence from ffmpeg and is argued where it happens, at the end of the method.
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

        string merged = date.ToString();

        // KEEP THE FULL DATE. The second deliberate divergence from ffmpeg in this reader, and the
        // user's decision of 2026-12-16, taken against a count.
        //
        // ffmpeg writes the merged string with av_dict_set(m, "date", date, 0) - no flags, so it
        // OVERWRITES - and by the time this runs the conversion tables have already put TDRC under
        // "date", while a TXXX described DATE is under the same key because the dictionary is
        // case-insensitive. So a tag carrying a four-digit TYER beside a fuller date reported only
        // the year. Censused read-only across the user's libraries: of 6,423 music tags, 5,011
        // carry a four-digit TYER AND a TDRC or TXXX:DATE, and 197 of those state a date the merge
        // discarded - 179 through TDRC, 18 through TXXX:DATE. ABBA's "Dancing Queen" says
        // TYER 1976 and TDRC 1976-10-11, and read 1976. The audiobooks lose nothing: 12 carry both
        // and all 12 agree.
        //
        // THE TEST IS PREFIX, NOT "THE SAME YEAR", and the narrowing is deliberate. A date is kept
        // only when it is longer than the merged string AND the merged string is its beginning -
        // that is what makes it the same date stated more precisely. Where the two DISAGREE, as a
        // TYER plus TDAT making 1976-07-29 beside a TDRC of 1976-10-11, neither is the fuller
        // version of the other and nothing here can arbitrate between them, so ffmpeg's rule
        // stands and the merge wins. Both halves are gated.
        if (result.Tags.TryGetValue("date", out string? already)
            && already.Length > merged.Length
            && already.StartsWith(merged, StringComparison.Ordinal))
        {
            return;
        }

        result.Tags["date"] = merged;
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

    /// <summary>
    /// The canonical key this reader produces for a text frame id - the conversion tables and the
    /// date merge, asked a single frame at a time.
    /// </summary>
    /// <remarks>
    /// EXISTS FOR THE WRITER, which has to answer "does the model already hold this frame's value"
    /// about every frame in a tag it is replacing. Getting that wrong in either direction is a
    /// defect with a file behind it: a frame whose value the model holds must not also be carried
    /// forward, or clearing a field would resurrect it from the old tag; a frame whose value the
    /// model does not hold must be carried, or the write destroys it.
    ///
    /// The three tables are applied the same way <see cref="ApplyConv"/> applies them, INCLUDING
    /// v2.4's whatever the tag's version, because that is what the read path does - and the date
    /// merge is folded in, since TYER, TDAT and TIME all end up under "date" and none of them
    /// survives as itself.
    /// </remarks>
    internal static string ConvertedKey(string frameId)
    {
        // merge_date: all three are consumed into one key, so none of them is ever a key itself.
        if (frameId is "TYER" or "TDAT" or "TIME")
            return "date";

        foreach ((string from, string to) in Conv34)
            if (from == frameId) return to;

        foreach ((string from, string to) in Conv4)
            if (from == frameId) return to;

        foreach ((string from, string to) in Conv22)
            if (from == frameId) return to;

        return frameId;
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
