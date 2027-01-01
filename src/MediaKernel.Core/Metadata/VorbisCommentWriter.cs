// Translated from libavformat/vorbiscomment.c and the metadata-block half of flacenc.c:
// ff_vorbiscomment_write, ff_vorbiscomment_length, flac_write_block_comment and
// flac_write_block_padding.
//
// The payload is the simplest of the tag formats: a vendor string, a count, then length-prefixed
// "KEY=value" strings, all 32-bit little-endian. No frame ids, no encodings, no escaping - the
// specification says UTF-8 and means it.
//
// WHERE IT LIVES IS THE PART WITH TEETH. A FLAC file is "fLaC" and then a chain of metadata
// blocks, each introduced by one byte carrying a 7-bit TYPE and a LAST-BLOCK FLAG in its top bit,
// then a 24-bit big-endian length. The audio starts immediately after the block whose flag is set.
// So the flag is not decoration: move or replace a block without maintaining it and either a
// reader stops early and sees no tags, or it keeps walking into the audio and reads frame data as
// a block header.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MediaKernel.Core.Metadata;

/// <summary>A FLAC metadata block: its type, whether it is the last, and where it sits.</summary>
public readonly record struct FlacMetadataBlock(int Type, bool IsLast, long Offset, int Length)
{
    /// <summary>The block's total size in the file, including its four-byte header.</summary>
    public int TotalLength => Length + 4;
}

/// <summary>Builds Vorbis comment payloads and the FLAC blocks that carry them.</summary>
public static class VorbisCommentWriter
{
    public const int BlockTypeStreamInfo = 0;
    public const int BlockTypePadding = 1;
    public const int BlockTypeVorbisComment = 4;
    public const int BlockTypePicture = 6;

    /// <summary>A FLAC metadata block's length field is 24 bits.</summary>
    public const int MaximumBlockLength = (1 << 24) - 1;

    /// <summary>
    /// Who wrote the file. OURS, not a copy of ffmpeg's.
    /// </summary>
    /// <remarks>
    /// `flac_write_block_comment` uses LIBAVFORMAT_IDENT - "Lavf62.10.100" - or the literal
    /// "ffmpeg" when bitexact output is asked for. A vendor string says which software produced
    /// the file, so copying ffmpeg's would be a small lie told in every file this writes, and the
    /// gate therefore compares the comment LIST against ffmpeg's and asserts the vendor is this
    /// one. It is the only field where matching ffmpeg byte for byte would be the wrong goal.
    /// </remarks>
    public const string Vendor = "MediaKernel";

    /// <summary>
    /// ff_vorbiscomment_write: the payload, without any container's block header.
    /// </summary>
    /// <remarks>
    /// EVERY LENGTH IS LITTLE-ENDIAN, which is the one thing to get right and the easiest to get
    /// wrong in a format whose container - FLAC - writes its own lengths big-endian. The file has
    /// both conventions a few bytes apart: the block header's 24-bit length is big-endian and the
    /// vendor length immediately after it is little-endian.
    /// </remarks>
    public static byte[] BuildComments(IEnumerable<KeyValuePair<string, string>> tags)
        => BuildComments(tags, Vendor);

    /// <summary>
    /// The same payload with a caller-chosen vendor string.
    /// </summary>
    /// <remarks>
    /// THE VENDOR IS A PARAMETER SO THAT A BYTE COMPARISON AGAINST FFMPEG IS POSSIBLE. ffmpeg
    /// writes "ffmpeg" under AVFMT_FLAG_BITEXACT and LIBAVFORMAT_IDENT - which names the exact
    /// build - otherwise, so a gate diffing our payload against its output has to be able to ask
    /// for the same string. Writing our own name into a file is the right default and makes that
    /// comparison impossible, which is why both exist.
    ///
    /// It is not a knob for callers to fiddle with: every writer in this project passes the
    /// default, and the gates pass ffmpeg's.
    /// </remarks>
    public static byte[] BuildComments(IEnumerable<KeyValuePair<string, string>> tags, string vendorName)
    {
        ArgumentNullException.ThrowIfNull(tags);
        ArgumentNullException.ThrowIfNull(vendorName);

        var payload = new MemoryStream();
        byte[] vendor = Encoding.UTF8.GetBytes(vendorName);

        WriteLittleEndian32(payload, (uint)vendor.Length);
        payload.Write(vendor);

        // Counted first, because the count precedes the entries and an entry with an empty value
        // is skipped - so counting the dictionary would promise more entries than follow, and a
        // reader would then take the first bytes of the audio as the next comment's length.
        var entries = new List<byte[]>();
        bool stored = tags is StoredComments;

        foreach ((string key, string value) in tags)
        {
            if (value.Length == 0 && !stored)
                continue;

            entries.Add(Encoding.UTF8.GetBytes($"{(stored ? key : ToVorbisKey(key))}={value}"));
        }

        WriteLittleEndian32(payload, (uint)entries.Count);

        foreach (byte[] entry in entries)
        {
            WriteLittleEndian32(payload, (uint)entry.Length);
            payload.Write(entry);
        }

        return payload.ToArray();
    }

    /// <summary>
    /// ff_vorbiscomment_metadata_conv, run backwards: the canonical name as Vorbis spells it.
    /// </summary>
    /// <remarks>
    /// Four entries, and they are the whole of ffmpeg's table. EVERYTHING ELSE GOES OUT EXACTLY AS
    /// IT CAME IN, which for this project's canonical names means lower case - `title=`, `artist=`
    /// - and that is what ffmpeg writes. Measured, because it is surprising: ffmpeg's own FLAC
    /// output for a title and an album artist is `title=T` beside `ALBUMARTIST=AA`, upper case
    /// only for the names its table converts.
    ///
    /// THIS FILE UPPER-CASED EVERYTHING FIRST, which is what most taggers do and what the
    /// specification's examples show - and it was still wrong twice over. It diverged from ffmpeg
    /// for every field, breaking the gate's claim that our tag is the tag ffmpeg writes; and the
    /// comparison helper that should have caught it was normalising case before comparing, so the
    /// claim was quietly weaker than it read. Both are fixed, and the specification is clear that
    /// nothing is lost either way: field names are case-insensitive ASCII, so TITLE and title are
    /// the same field to every conforming reader.
    /// </remarks>
    internal static string ToVorbisKey(string canonical) => canonical.ToLowerInvariant() switch
    {
        "album_artist" => "ALBUMARTIST",
        "track" => "TRACKNUMBER",
        "disc" => "DISCNUMBER",
        "comment" => "DESCRIPTION",
        _ => canonical,
    };

    /// <summary>
    /// flac_write_block_comment: the payload with a FLAC metadata block header in front.
    /// </summary>
    public static byte[] BuildFlacCommentBlock(IEnumerable<KeyValuePair<string, string>> tags, bool isLast)
    {
        byte[] payload = BuildComments(tags, (tags as StoredComments)?.Vendor ?? Vendor);

        // `if (len >= ((1<<24) - 4))` in the C - the length field is 24 bits and the header itself
        // is four bytes, so the payload has to leave room for it.
        if (payload.Length >= MaximumBlockLength - 3)
            throw new InvalidDataException(
                $"A Vorbis comment block of {payload.Length} bytes cannot be described by FLAC's " +
                "24-bit length field. Refusing to write a block whose header would lie about its " +
                "own size.");

        return [.. BlockHeader(BlockTypeVorbisComment, isLast, payload.Length), .. payload];
    }

    /// <summary>flac_write_block_padding: a block of zeros, used to reserve room for later.</summary>
    public static byte[] BuildFlacPaddingBlock(int payloadLength, bool isLast)
    {
        if (payloadLength < 0 || payloadLength > MaximumBlockLength)
            throw new ArgumentOutOfRangeException(nameof(payloadLength), payloadLength,
                "A FLAC padding block's length must fit its 24-bit field.");

        return [.. BlockHeader(BlockTypePadding, isLast, payloadLength), .. new byte[payloadLength]];
    }

    /// <summary>
    /// flac_write_picture: one METADATA_BLOCK_PICTURE (flacenc.c:84).
    /// </summary>
    /// <remarks>
    /// EVERY FIELD IS BIG-ENDIAN AND 32 BITS, including the two lengths that prefix strings, which
    /// makes this block unlike the Vorbis comment beside it - a comment's lengths are LITTLE-endian
    /// because Vorbis comments came from Ogg. The two live in the same file and disagree about byte
    /// order, and a writer that reaches for the wrong helper produces a block whose MIME length is
    /// some vast number and whose picture is therefore never found.
    ///
    /// THE 16 MiB CEILING IS THE FORMAT'S, NOT A PREFERENCE, and it is on the WHOLE BLOCK rather
    /// than the image - a metadata block's length field is 24 bits, so the MIME type and the
    /// description count against the same budget. The C refuses at `blocklen >= 1<<24` and that
    /// refusal is translated rather than softened, because the alternative is a length field that
    /// has silently wrapped and a reader that walks into the audio.
    ///
    /// The colour depth and the palette size are written as the preparer computed them, which is a
    /// property of the DECODE rather than of the file - see PicturePreparer for why there is no
    /// better answer and why FFmpeg's own reader skips both fields anyway (flac_picture.c takes
    /// width and height and then does bytestream2_skipu over these eight bytes).
    /// </remarks>
    public static byte[] BuildFlacPictureBlock(PreparedPicture picture, bool isLast)
    {
        // Built once and prefixed, rather than built twice to ask its length: these bodies are
        // whole images, so a second call is a second multi-megabyte copy.
        byte[] body = BuildFlacPictureBody(picture);

        return [.. BlockHeader(BlockTypePicture, isLast, body.Length), .. body];
    }

    /// <summary>
    /// The same block WITHOUT its four-byte metadata-block header, which is what a Vorbis comment
    /// carries base64-encoded under <c>METADATA_BLOCK_PICTURE</c>.
    /// </summary>
    /// <remarks>
    /// ONE BUILDER FOR BOTH ROUTES, because ffmpeg has one reader for both: a native FLAC file
    /// stores these bytes as a type-6 metadata block and an Ogg Vorbis or Opus file stores exactly
    /// the same bytes base64-encoded inside a comment, and <c>ff_flac_parse_picture</c> parses
    /// either. <see cref="VorbisComment.FfFlacParsePicture"/> is the reading half of the same
    /// arrangement and says so for the same reason. Two builders would be two chances to disagree
    /// about a 32-bit big-endian field, and the Ogg one would have no reference output to check
    /// against.
    ///
    /// THE 16 MiB CEILING IS KEPT HERE EVEN THOUGH A COMMENT'S OWN LENGTH FIELD IS 32 BITS, so
    /// this refuses a picture that a Vorbis comment could technically carry. That is deliberate.
    /// The payload is a FLAC picture block by definition and readers route it through the FLAC
    /// picture parser, so a block too big to exist in a FLAC file is one whose own declared
    /// lengths no longer fit the structure it claims to be; and no player expects a 16 MiB cover
    /// in a comment header, which in Ogg is re-paginated into the front of the file. Relaxing it
    /// would make the limit differ between two containers holding identical bytes.
    /// </remarks>
    public static byte[] BuildFlacPictureBody(PreparedPicture picture)
    {
        byte[] mime = Encoding.Latin1.GetBytes(picture.MimeType);
        byte[] description = Encoding.UTF8.GetBytes(picture.Description ?? "");

        // 4 type + 4 mimelen + 4 desclen + 4 width + 4 height + 4 depth + 4 colours + 4 datalen.
        long length = 32L + mime.Length + description.Length + picture.Data.LongLength;

        if (length > MaximumBlockLength)
            throw new NotSupportedException(
                $"A {picture.Format} picture of {picture.Data.Length:N0} bytes makes a FLAC " +
                $"metadata block of {length:N0} bytes, and a block's length field is 24 bits, so " +
                $"the most it can carry is {MaximumBlockLength:N0}. The MIME type and the " +
                "description count against the same limit, which is why this is measured on the " +
                "block rather than on the image. ffmpeg's own FLAC muxer refuses here too " +
                "(flacenc.c:140); writing it anyway would wrap the length field and send every " +
                "reader into the audio looking for the next block.");

        var block = new MemoryStream((int)length);

        WriteBigEndian32(block, (uint)picture.Type);

        WriteBigEndian32(block, (uint)mime.Length);
        block.Write(mime);

        WriteBigEndian32(block, (uint)description.Length);
        block.Write(description);

        WriteBigEndian32(block, (uint)picture.Width);
        WriteBigEndian32(block, (uint)picture.Height);
        WriteBigEndian32(block, (uint)picture.BitsPerPixel);
        WriteBigEndian32(block, 0);                          // palette size: 0, not indexed

        WriteBigEndian32(block, (uint)picture.Data.Length);
        block.Write(picture.Data);

        return block.ToArray();
    }

    /// <summary>
    /// The comment key under which an Ogg Vorbis or Opus stream carries a picture.
    /// </summary>
    /// <remarks>
    /// Spelled in capitals because that is how Xiph's recommendation spells it and how every
    /// encoder writes it. The reader matches it case-insensitively, as the specification requires
    /// of every field name, so the spelling is cosmetic to us and not to a person reading the file.
    /// </remarks>
    public const string PictureCommentKey = "METADATA_BLOCK_PICTURE";

    /// <summary>
    /// A picture as the value of a <see cref="PictureCommentKey"/> comment: the block body, base64.
    /// </summary>
    /// <remarks>
    /// Base64 with padding and no line breaks, which is what <see cref="Convert.ToBase64String"/>
    /// produces by default and what the reader's <see cref="Convert.FromBase64String"/> requires.
    /// WRAPPING IT WOULD BE WRONG HERE even though base64 is usually wrapped at 64 or 76 columns:
    /// this is one field of a binary structure, not a MIME body, and a newline inside the value is
    /// a newline inside the comment string.
    /// </remarks>
    public static string PictureComment(PreparedPicture picture)
        => Convert.ToBase64String(BuildFlacPictureBody(picture));

    /// <summary>
    /// The two rules flac_write_picture enforces about a SET of pictures (flacenc.c:120).
    /// </summary>
    /// <remarks>
    /// Both are refusals in the C and both are translated as refusals. They cannot be checked one
    /// picture at a time, which is why they live here rather than in the block builder.
    ///
    /// A FILE ICON MUST BE A 32x32 PNG. The specification says so, and the C checks the codec and
    /// both dimensions. It is worth keeping rather than relaxing: a player that trusts the type and
    /// blits a 3000-pixel image into a 32-pixel space is the kind of thing that gets blamed on the
    /// player.
    ///
    /// TYPES 1 AND 2 MAY APPEAR AT MOST ONCE EACH. The C's mask is `0x6` - bits 1 and 2 - so every
    /// OTHER type may repeat, which is correct and easy to over-restrict by mistake: a file may
    /// legitimately carry several illustrations or several artist photographs.
    /// </remarks>
    public static void ValidateFlacPictureSet(IReadOnlyList<PreparedPicture> pictures)
    {
        int seen = 0;

        foreach (PreparedPicture picture in pictures)
        {
            int bit = 1 << (int)picture.Type;

            // 0x6 is bits 1 and 2 and nothing else: only the two file-icon types are unique.
            if ((seen & bit & 0x6) != 0)
                throw new NotSupportedException(
                    $"A FLAC file may carry at most one picture of type {picture.Type}, and this " +
                    "set has two. Every other picture type may repeat - several illustrations or " +
                    "artist photographs are fine - but the two file-icon types are unique, which " +
                    "ffmpeg's own muxer enforces the same way (flacenc.c:120).");

            seen |= bit;

            if (picture.Type == PictureType.FileIcon32
                && (picture.Format != PictureFormat.Png
                    || picture.Width != 32 || picture.Height != 32))
            {
                throw new NotSupportedException(
                    $"A {PictureType.FileIcon32} picture must be a 32x32 PNG and this one is a " +
                    $"{picture.Width}x{picture.Height} {picture.Format}. The specification is " +
                    "explicit and ffmpeg refuses it too (flacenc.c:126): a player that trusts " +
                    "the type and blits a large image into a 32 pixel space produces a fault " +
                    "that gets blamed on the player.");
            }
        }
    }

    private static void WriteBigEndian32(Stream target, uint value)
    {
        target.WriteByte((byte)(value >> 24));
        target.WriteByte((byte)(value >> 16));
        target.WriteByte((byte)(value >> 8));
        target.WriteByte((byte)value);
    }

    /// <summary>
    /// The four-byte block header: the type with the last-block flag, then a 24-bit length.
    /// </summary>
    /// <remarks>
    /// The flag is the top bit of the first byte, which is why the C writes `0x84` for a last
    /// comment block and `0x04` otherwise, and `0x81`/`0x01` for padding. Writing the type without
    /// it on a block that IS last makes every reader walk off the end of the metadata and parse
    /// audio as a block header; setting it on a block that is NOT last hides every block after it.
    /// </remarks>
    public static byte[] BlockHeader(int type, bool isLast, int length) =>
    [
        (byte)((isLast ? 0x80 : 0x00) | (type & 0x7F)),
        (byte)(length >> 16), (byte)(length >> 8), (byte)length,
    ];

    /// <summary>
    /// Walks a FLAC file's metadata blocks. Returns false when it is not a FLAC file.
    /// </summary>
    /// <remarks>
    /// Stops at the block whose last-block flag is set, which is where the audio begins. A file
    /// whose blocks run past its own end is refused rather than truncated at a guess: this is the
    /// map the writer uses to decide what it may overwrite, and a wrong map is how a writer
    /// destroys audio.
    /// </remarks>
    public static bool TryReadBlocks(Stream stream, out List<FlacMetadataBlock> blocks,
                                     out long audioStart)
    {
        blocks = [];
        audioStart = 0;

        if (!stream.CanSeek || stream.Length < 8)
            return false;

        stream.Position = 0;
        Span<byte> marker = stackalloc byte[4];
        if (stream.Read(marker) < 4 || !marker.SequenceEqual("fLaC"u8))
            return false;

        long position = 4;

        while (true)
        {
            stream.Position = position;

            Span<byte> header = stackalloc byte[4];
            if (stream.Read(header) < 4)
                return false;

            bool isLast = (header[0] & 0x80) != 0;
            int type = header[0] & 0x7F;
            int length = (header[1] << 16) | (header[2] << 8) | header[3];

            if (position + 4 + length > stream.Length)
                return false;

            blocks.Add(new FlacMetadataBlock(type, isLast, position, length));
            position += 4 + length;

            if (isLast)
                break;

            // A FLAC file has a handful of blocks. A file claiming thousands is malformed or
            // hostile, and walking it would be the slow way to find that out.
            if (blocks.Count > 1024)
                return false;
        }

        audioStart = position;
        return true;
    }

    private static void WriteLittleEndian32(Stream target, uint value)
    {
        target.WriteByte((byte)value);
        target.WriteByte((byte)(value >> 8));
        target.WriteByte((byte)(value >> 16));
        target.WriteByte((byte)(value >> 24));
    }
}
