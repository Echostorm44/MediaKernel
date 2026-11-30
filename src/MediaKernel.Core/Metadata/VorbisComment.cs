// Translated from ff_vorbis_comment and vorbis_parse_single_comment in
// libavformat/oggparsevorbis.c, with the picture block from flac_picture.c.
//
// One function, three formats. ffmpeg calls ff_vorbis_comment from oggparsevorbis.c, from
// flacdec.c and from matroskadec.c, because a Vorbis comment block is the same object wherever it
// is carried - in an Ogg comment header, in a FLAC METADATA_BLOCK_VORBIS_COMMENT, or in a Matroska
// CodecPrivate. Translating it once is not tidiness; it is the reason a FLAC file and an Opus file
// cannot disagree about how a duplicated tag is joined.
//
// THE DETAIL THAT IS EASY TO MISS AND CHANGES THE ANSWER
//
// A Vorbis comment list may name the same field twice - two ARTIST lines is the documented way to
// say a track has two artists - and ffmpeg does not keep the first and does not keep the last. It
// APPENDS, separated by a semicolon, so two ARTIST lines become "one;two". Any reader that
// overwrites, or that keeps the first and drops the rest, reports a different value from ffprobe
// for a perfectly ordinary file, and reports it confidently.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace MediaKernel.Core.Metadata;

/// <summary>Reads a Vorbis comment block into ffmpeg's canonical tag names.</summary>
public static class VorbisComment
{
    /// <summary>A parsed comment block: the tags, and the cover art if one was embedded.</summary>
    public sealed class VorbisTags
    {
        public Dictionary<string, string> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);
        public byte[]? AttachedPicture { get; set; }
        public string? AttachedPictureMimeType { get; set; }
    }

    /// <summary>
    /// ff_vorbis_comment. Returns the number of tags read, or -1 when the block is malformed.
    /// </summary>
    /// <remarks>
    /// The layout is a vendor string, a count, and then that many length-prefixed "KEY=value"
    /// strings, all little-endian - which is the one thing Vorbis does differently from almost
    /// every other container format here. Every length is bounds-checked against the end of the
    /// block before it is used, as in the C: a truncated comment header is a thing that happens,
    /// and the loop stops on it rather than reading past the buffer.
    /// </remarks>
    public static int FfVorbisComment(ReadOnlySpan<byte> buf, VorbisTags result, bool parsePicture)
    {
        ArgumentNullException.ThrowIfNull(result);

        // Must have room for vendor_length and user_comment_list_length.
        if (buf.Length < 8)
            return -1;

        int p = 0;
        int updates = 0;

        int vendorLength = BinaryPrimitives.ReadInt32LittleEndian(buf[p..]);
        p += 4;

        if (vendorLength < 0 || buf.Length - p - 4 < vendorLength)
            return -1;

        p += vendorLength;

        uint n = BinaryPrimitives.ReadUInt32LittleEndian(buf[p..]);
        p += 4;

        while (buf.Length - p >= 4 && n > 0)
        {
            int size = BinaryPrimitives.ReadInt32LittleEndian(buf[p..]);
            p += 4;

            if (size < 0 || buf.Length - p < size)
                break;

            VorbisParseSingleComment(buf.Slice(p, size), result, ref updates, parsePicture);

            p += size;
            n--;
        }

        return updates;
    }

    /// <summary>
    /// vorbis_parse_single_comment: one "KEY=value" string.
    /// </summary>
    /// <remarks>
    /// The C writes NUL bytes into its input buffer to terminate the key and the value, then puts
    /// the original bytes back before returning - which is why its doc comment warns that the
    /// buffer is temporarily modified and needs a byte of padding. A span needs none of that, so
    /// the slicing here replaces the whole backup-and-restore dance. That is a difference in how
    /// the strings are delimited and not in which strings come out.
    /// </remarks>
    private static void VorbisParseSingleComment(ReadOnlySpan<byte> comment, VorbisTags result,
                                                 ref int updates, bool parsePicture)
    {
        int equals = comment.IndexOf((byte)'=');
        if (equals < 0)
            return;

        int keyLength = equals;
        int valueLength = comment.Length - keyLength - 1;

        if (keyLength == 0 || valueLength == 0)
            return;

        string key = Encoding.UTF8.GetString(comment[..keyLength]);
        string value = Encoding.UTF8.GetString(comment.Slice(keyLength + 1, valueLength));

        if (parsePicture &&
            string.Equals(key, "METADATA_BLOCK_PICTURE", StringComparison.OrdinalIgnoreCase))
        {
            // Xiph's recommended way to embed cover art in a Vorbis comment: a FLAC picture block,
            // base64 encoded. A block that will not decode is dropped with no tag written, as
            // ffmpeg does - the alternative is a tag whose value is a megabyte of base64.
            ParseMetadataBlockPicture(value, result);
            return;
        }

        if (IsOgmChapter(key, value))
            return;

        updates++;

        // THE APPEND, not an overwrite. Two ARTIST lines become "one;two", because av_dict_set is
        // called twice with AV_DICT_APPEND - first with ";" and then with the value.
        if (result.Tags.TryGetValue(key, out string? existing))
            result.Tags[key] = existing + ";" + value;
        else
            result.Tags[key] = value;
    }

    /// <summary>
    /// ogm_chapter's recognition half: whether this key is an OGM chapter line rather than a tag.
    /// </summary>
    /// <remarks>
    /// Recognition only. ffmpeg turns these into chapters; chapter reading is its own piece of
    /// work and is not translated yet, so this says "not a tag" and stops - which keeps the tag
    /// set equal to ffmpeg's, since ffmpeg does not put these in the metadata dictionary either.
    /// The value has to parse before the key counts: ffmpeg returns "not a chapter" when the time
    /// does not scan, and the line is then kept as an ordinary tag. A reader that claimed the key
    /// on its name alone would silently drop a tag that ffprobe reports.
    /// </remarks>
    private static bool IsOgmChapter(string key, string value)
    {
        if (key.Length < 9 || !key.StartsWith("CHAPTER", StringComparison.OrdinalIgnoreCase))
            return false;

        if (key.Length < 10 ||
            !int.TryParse(key.AsSpan(7, 3), NumberStyles.None, CultureInfo.InvariantCulture, out _))
            return false;

        if (key.Length <= 10)
        {
            // "CHAPTER001" - the value is a timestamp, hh:mm:ss.mmm.
            string[] parts = value.Split(':', '.');
            if (parts.Length < 4)
                return false;

            foreach (string part in parts)
                if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                    return false;

            return true;
        }

        // "CHAPTER001NAME" - the value is the title, whatever it is.
        return key.EndsWith("NAME", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The base64 FLAC picture block, as ff_flac_parse_picture reads it.
    /// </summary>
    private static void ParseMetadataBlockPicture(string base64, VorbisTags result)
    {
        byte[] block;
        try
        {
            block = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return;
        }

        FfFlacParsePicture(block, result);
    }

    /// <summary>
    /// ff_flac_parse_picture over a raw block.
    /// </summary>
    /// <remarks>
    /// Public because FLAC reaches it twice by two routes and they must agree: a native FLAC file
    /// carries this block as METADATA_BLOCK_PICTURE (type 6) while an Ogg or Opus file carries the
    /// same bytes base64-encoded inside a Vorbis comment. ffmpeg calls one function from both
    /// places, and so does this.
    /// </remarks>
    public static void FfFlacParsePicture(byte[] block, VorbisTags result)
    {
        ArgumentNullException.ThrowIfNull(block);
        ArgumentNullException.ThrowIfNull(result);

        // type, mime length, description length, width, height, depth, colours, data length:
        // eight big-endian 32-bit fields, two of them introducing variable-length strings.
        if (block.Length < 32)
            return;

        int p = 0;
        uint ReadU32()
        {
            uint v = BinaryPrimitives.ReadUInt32BigEndian(block.AsSpan(p));
            p += 4;
            return v;
        }

        ReadU32();                                  // picture type
        uint mimeLength = ReadU32();

        if (mimeLength > (uint)(block.Length - p))
            return;
        string mime = Encoding.ASCII.GetString(block, p, (int)mimeLength);
        p += (int)mimeLength;

        if (block.Length - p < 4) return;
        uint descriptionLength = ReadU32();
        if (descriptionLength > (uint)(block.Length - p))
            return;
        p += (int)descriptionLength;

        if (block.Length - p < 20) return;
        ReadU32();                                  // width
        ReadU32();                                  // height
        ReadU32();                                  // depth
        ReadU32();                                  // colours
        uint dataLength = ReadU32();

        if (dataLength == 0 || dataLength > (uint)(block.Length - p))
            return;

        result.AttachedPicture ??= block[p..(p + (int)dataLength)];
        result.AttachedPictureMimeType ??= mime;
    }

    // =============================================================================================
    // ff_vorbiscomment_metadata_conv
    // =============================================================================================

    /// <summary>
    /// ff_vorbiscomment_metadata_conv, from libavformat/vorbiscomment.c: the four Vorbis field
    /// names that are not already ffmpeg's canonical ones.
    /// </summary>
    /// <remarks>
    /// Four entries, and all four matter for a music library: without them a Vorbis file reports
    /// no album artist, no track number, no disc number and no comment, while carrying all four.
    /// Everything else - TITLE, ARTIST, ALBUM, COMPOSER, GENRE, DATE, COPYRIGHT - already matches
    /// once case is ignored, which is why only these appear in the C's table.
    /// </remarks>
    private static readonly (string From, string To)[] VorbisCommentMetadataConv =
    [
        ("ALBUMARTIST", "album_artist"),
        ("TRACKNUMBER", "track"),
        ("DISCNUMBER", "disc"),
        ("DESCRIPTION", "comment"),
    ];

    /// <summary>
    /// Renames the tags in the table above, as ff_metadata_conv does once the headers are read.
    /// </summary>
    /// <remarks>
    /// This sits at the format layer rather than inside <see cref="FfVorbisComment"/> because that
    /// is where ffmpeg does it - the comment reader is shared with FLAC and Matroska, and each
    /// format applies its own conversion table afterwards. Folding it into the reader would apply
    /// the Vorbis table to all three.
    /// </remarks>
    public static void ApplyMetadataConv(VorbisTags tags)
    {
        ArgumentNullException.ThrowIfNull(tags);

        foreach ((string from, string to) in VorbisCommentMetadataConv)
        {
            if (!tags.Tags.TryGetValue(from, out string? value))
                continue;

            tags.Tags.Remove(from);

            // A file that carries both names keeps the canonical one, rather than having it
            // replaced by whatever the alias said.
            tags.Tags.TryAdd(to, value);
        }
    }

    // =============================================================================================
    // Finding the comment block inside a header packet
    // =============================================================================================

    private static ReadOnlySpan<byte> VorbisSignature => "vorbis"u8;
    private static ReadOnlySpan<byte> OpusTagsSignature => "OpusTags"u8;

    /// <summary>
    /// Returns the comment payload inside an Ogg header packet, or an empty span when this packet
    /// is not a comment header.
    /// </summary>
    /// <remarks>
    /// Vorbis puts it after a one-byte packet type of 3 and the string "vorbis" - offset 7, as
    /// oggparsevorbis.c has it. Opus puts it after "OpusTags" - offset 8, as oggparseopus.c has
    /// it. The signature is checked rather than the packet's position in the stream, because
    /// "the second header packet" is an assumption and the signature is a fact.
    /// </remarks>
    public static ReadOnlySpan<byte> CommentPayload(ReadOnlySpan<byte> packet)
    {
        if (packet.Length > 7 && packet[0] == 3 && packet.Slice(1, 6).SequenceEqual(VorbisSignature))
            return packet[7..];

        if (packet.Length > 8 && packet[..8].SequenceEqual(OpusTagsSignature))
            return packet[8..];

        return default;
    }
}
