// Translated from libavformat/apetag.c: ff_ape_parse_tag and ape_tag_read_field.
//
// WHERE THIS RUNS, WHICH IS NOT WHERE IT USED TO
//
// ffmpeg reads APE tags from eight demuxers - ape.c, mpc.c, mpc8.c, tta.c, wvdec.c, rka.c,
// takdec.c and aacdec.c - and `mp3dec.c` is not among them. This project's MP3 path used to read
// them anyway and merge them in, which invented metadata the oracle says is absent: an MP3 with a
// valid APE tag appended reports no tags whatsoever through ffprobe. That is fixed in
// MetadataReader.ParseMp3 and gated by `mp3-ape-ignored`.
//
// EVERY DEMUXER ORDERS APE AND ID3v1 DIFFERENTLY, and the orderings are not interchangeable:
//
//   ape.c      APE only. ff_id3v1_read is never called.
//   wvdec.c    APE, then ID3v1 ONLY IF the dictionary is still empty.
//   mpc.c      the same.
//   tta.c      ID3v1 FIRST and unconditionally, then APE unconditionally - and because
//              ape_tag_read_field calls av_dict_set with no flags, APE OVERWRITES ID3v1 here.
//              The only demuxer that reads both and lets the second win.
//   aacdec.c   ID3v1 first, then APE only if the dictionary is still empty - and ID3v2 arrives
//              later still, during packet reading, where av_dict_copy with no flags overwrites
//              both.
//
// So the precedence is the caller's and is written out at each call site rather than being
// decided here.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MediaKernel.Core.Metadata;

/// <summary>What an APE tag carried. The keys are the file's own, unconverted.</summary>
public sealed class ApeTags
{
    /// <summary>
    /// The tag's fields under the names the file uses.
    /// </summary>
    /// <remarks>
    /// NO CONVERSION TABLE IS APPLIED, and that is ffmpeg's behaviour rather than an omission
    /// here: `ape_tag_read_field` calls `av_dict_set(&s->metadata, key, value, ...)` with the key
    /// exactly as the file spells it, and apetag.c has no AVMetadataConv of any kind. So an APE
    /// `Year` field stays "Year" and does NOT become "date", which is what every other tag
    /// mechanism in this directory would do to it. Measured against ffprobe on an ffmpeg-written
    /// file, which reports `TAG:Year=1991`.
    ///
    /// Case-insensitive, matching AVDictionary's default lookup, because APE keys are
    /// conventionally title-case ("Title", "Artist") while the canonical names are lower-case, and
    /// a file is free to spell them either way.
    /// </remarks>
    public Dictionary<string, string> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The first byte of the tag, which is where a demuxer must stop reading audio.</summary>
    public long TagStart { get; set; }

    public byte[]? AttachedPicture { get; set; }

    public string? AttachedPictureMimeType { get; set; }

    /// <summary>
    /// Every item of the tag exactly as the file stores it - key, flags and raw value.
    /// </summary>
    /// <remarks>
    /// <b>This is what a rewrite carries.</b> <see cref="Tags"/> is the decoded view and cannot
    /// round-trip: a binary item's payload is not in it, and a value that was not valid UTF-8 came
    /// back through U+FFFD. So a writer built from <see cref="Tags"/> alone destroys every binary
    /// item in the tag, which is precisely the defect this was added to fix - cover art in an APE
    /// tag was lost by any call that wrote one.
    /// </remarks>
    public List<ApeItem> Items { get; } = new();

    /// <summary>
    /// How many items the tag's own footer says it has, which is not always how many were read.
    /// </summary>
    /// <remarks>
    /// ff_ape_parse_tag BREAKS out of its field loop on a malformed item rather than failing the
    /// tag, so a damaged tag reads back short on purpose - a partial tag is better than none when
    /// READING. When REWRITING it is the opposite: the items after the break would be dropped with
    /// nobody told, so the writer compares this against <see cref="Items"/> and refuses.
    /// </remarks>
    public int FieldsDeclared { get; set; }

    /// <summary>What the file declares about each picture, without the pictures.</summary>
    public List<PictureSummary> PictureSummaries { get; } = new();

    /// <summary>
    /// Every cover-art item in the tag, payload included - what a WRITER needs.
    /// </summary>
    /// <remarks>
    /// The fifth container to need this and the only one that had NEITHER this nor a summary list,
    /// so APE art could not be round-tripped or even counted: a file with a front and a back cover
    /// reported one picture through <see cref="AttachedPicture"/> and nothing else.
    /// </remarks>
    public List<EmbeddedPicture> Pictures { get; } = new();
}

/// <summary>APE tags - the trailing block Monkey's Audio defined and six other formats borrowed.</summary>
public static class ApeTag
{
    private static ReadOnlySpan<byte> Preamble => "APETAGEX"u8;

    /// <summary>APE_TAG_VERSION. A tag claiming a newer version is refused, not guessed at.</summary>
    public const int Version = 2000;

    public const int FooterBytes = 32;
    public const int HeaderBytes = 32;

    // The flags live in the top bits, which is why the first is written unsigned in the C.
    private const uint FlagContainsHeader = 1u << 31;
    private const uint FlagLacksFooter = 1 << 30;
    private const uint FlagIsHeader = 1 << 29;

    /// <summary>
    /// An item whose value is a binary payload rather than UTF-8 text - which is how cover art is
    /// stored.
    /// </summary>
    /// <remarks>
    /// Public where the other three are private, because the WRITER needs it: an item carried
    /// forward from an existing tag keeps the flags the file gave it, and a picture being written
    /// has to set this one. The other three describe the tag as a whole and only the reader and the
    /// tag builder ever look at them.
    /// </remarks>
    public const uint FlagIsBinary = 1 << 1;

    /// <summary>
    /// ff_ape_parse_tag: the footer at the end of the file, and then the fields it counts.
    /// </summary>
    /// <remarks>
    /// Returns false where the C returns 0 - no tag, or one it refuses to read. Every refusal below
    /// is the C's, in the C's order, because the order is what makes them safe: the size is
    /// validated before it is used to seek, and the field count before it is used to loop.
    /// </remarks>
    /// <summary>
    /// The offset of the APE footer, stepping over a trailing ID3v1 and Lyrics3v2 tag.
    /// </summary>
    /// <remarks>
    /// Delegated to <see cref="TrailingTags"/> so there is ONE description of how tags stack at the
    /// end of a file. Two independent walks would be two chances to disagree about whether a
    /// Lyrics3v2 size counts its own digits, and the writer has to place a tag exactly where the
    /// reader expects to find it.
    /// </remarks>
    private static long FindFooter(Stream stream, long fileSize)
    {
        if (fileSize < FooterBytes)
            return -1;

        TrailingTags trailing = TrailingTags.Locate(stream);

        if (trailing.Ape is not { } ape)
            return -1;

        // Locate reports the whole tag; the footer is its last 32 bytes.
        return ape.Start + ape.Length - FooterBytes;
    }

    public static bool TryRead(Stream stream, out ApeTags tags)
        => TryRead(stream, out tags, stepOverTrailingTags: false);

    /// <summary>
    /// Reads an APE tag, optionally stepping over a trailing ID3v1 or Lyrics3v2 tag to find it.
    /// </summary>
    /// <param name="stream">The stream to read.</param>
    /// <param name="tags">The items found.</param>
    /// <param name="stepOverTrailingTags">
    /// FALSE IS FFMPEG'S BEHAVIOUR AND THE DEFAULT, and the default is not timidity - it is where
    /// the oracle has an opinion. ff_ape_parse_tag seeks to exactly `file_size - 32` and never
    /// steps over anything (apetag.c:122), so for a TTA, WavPack, Musepack or Monkey's Audio file
    /// laid out [audio][APE][ID3v1] ffmpeg reads the ID3V1 values and not the APE ones. Those are
    /// the formats ffmpeg reads APE tags from, so that is simply what an APE tag means there, and
    /// a reader that found more would disagree with the oracle rather than improve on it. The
    /// tags-read matrix has both fixtures and caught exactly that when this walk was first made
    /// unconditional.
    ///
    /// TRUE IS FOR MP3, WHERE FFMPEG HAS NO OPINION TO CONTRADICT: its MP3 demuxer never calls
    /// ff_ape_parse_tag, so it reads none of these tags by any route. A read-only scan of the
    /// user's 15,345 MP3s finds 6,537 APE tags, of which only 19 end the file - 6,470 are followed
    /// by an ID3v1 tag and 48 by Lyrics3v2 and then ID3v1. 6,266 of them carry MP3GAIN_UNDO, the
    /// only record of how to reverse a destructive volume change, so Stage 5b needs them and
    /// nothing in ffmpeg can be asked where they are.
    ///
    /// So the parameter is not a preference. It says which of two different questions is being
    /// asked: "what would ffmpeg read here", or "what is actually in this MP3".
    /// </param>
    public static bool TryRead(Stream stream, out ApeTags tags, bool stepOverTrailingTags)
    {
        tags = new ApeTags();

        if (!stream.CanSeek)
            return false;

        long fileSize = stream.Length;
        if (fileSize < FooterBytes)
            return false;

        long position = stream.Position;
        try
        {
            // TWO DIFFERENT QUESTIONS, chosen by the caller - see the parameter's documentation.
            // ffmpeg's arithmetic by default, because for every format ffmpeg reads APE tags from
            // its answer IS the meaning of the tag; the trailing walk only for an MP3, where
            // ffmpeg reads no APE tag at all and so has nothing to be wrong about.
            //
            // MAKING THE WALK UNCONDITIONAL WAS TRIED FIRST AND THE MATRIX CAUGHT IT. Two TTA
            // fixtures, ape-last and id3v1-last, exist precisely because ffmpeg's answer differs
            // between them, and stepping over the ID3v1 tag made us report APE values where
            // ffprobe reports ID3v1 ones. The lesson is narrower than "don't diverge": diverge
            // where the oracle is silent, never where it has spoken.
            long footerAt = stepOverTrailingTags
                ? FindFooter(stream, fileSize)
                : fileSize - FooterBytes;

            if (footerAt < 0)
                return false;

            // Everything below is relative to the end of the APE tag rather than the end of the
            // file, which for a tag that ends the file is the same number.
            long tagEnd = footerAt + FooterBytes;

            stream.Position = footerAt;

            Span<byte> footer = stackalloc byte[FooterBytes];
            if (!ReadExactly(stream, footer))
                return false;

            if (!footer[..8].SequenceEqual(Preamble))
                return false;

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(footer[8..]);
            if (version > Version)
                return false;

            uint tagBytes = BinaryPrimitives.ReadUInt32LittleEndian(footer[12..]);

            // UNSIGNED ARITHMETIC, DELIBERATELY. The C is
            // `if (tag_bytes - APE_TAG_FOOTER_BYTES > (1024 * 1024 * 16))` on a uint32_t, so a
            // tag_bytes below 32 WRAPS to near four billion and is refused by the same comparison
            // that catches an absurdly large one. Written as a signed subtraction it would pass,
            // and the seek below would then land inside the footer.
            //
            // A SAFETY GUARD THAT OUTPUT CANNOT DISTINGUISH, recorded rather than left looking
            // gated. Making this signed leaves the whole matrix green, and the structural reason
            // is that a too-small size forces the seek INTO the 32-byte footer: at most 31 bytes
            // remain, a field needs eight bytes of header plus a terminated key plus its value,
            // and the bytes actually there are the footer's own fixed fields. Every arrangement
            // tried ran off the end of the file and produced no tags - the same answer the refusal
            // gives. What changes is where the reader seeks, not what it returns, and ffmpeg's own
            // refusal of the crafted case was confirmed against ffprobe before this was written.
            // The line stays because it is in the C and because a guard that prevents a bad seek
            // is worth having whether or not a test can see it.
            if (tagBytes - (uint)FooterBytes > 1024 * 1024 * 16)
                return false;

            if (tagBytes > tagEnd - FooterBytes)
                return false;

            uint fields = BinaryPrimitives.ReadUInt32LittleEndian(footer[16..]);
            if (fields > 65536)
                return false;

            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(footer[20..]);
            if ((flags & FlagIsHeader) != 0)
                return false;

            // The seek happens BEFORE the header size is added, so reading starts at the first
            // field either way; the addition only moves where the TAG is reported to begin. Doing
            // it in the other order would start reading 32 bytes early, inside the header.
            stream.Position = tagEnd - tagBytes;

            if ((flags & FlagContainsHeader) != 0)
                tagBytes += (uint)HeaderBytes;

            tags.TagStart = tagEnd - tagBytes;

            tags.FieldsDeclared = (int)fields;

            for (uint i = 0; i < fields; i++)
            {
                if (!ReadField(stream, tags))
                    break;      // The C breaks out of the loop rather than failing the tag.
            }

            return tags.Tags.Count > 0 || tags.AttachedPicture is not null;
        }
        finally
        {
            stream.Position = position;
        }
    }

    /// <summary>ape_tag_read_field: one field - size, flags, a key, then the value.</summary>
    /// <remarks>
    /// THE KEY IS THE STRICT PART. It runs until a byte outside printable ASCII, and that byte must
    /// be the terminating NUL: anything else and the field is rejected, which in
    /// <see cref="TryRead"/> abandons the rest of the tag. A key of 1023 printable characters with
    /// no terminator is rejected by the same test, since the loop then ends on a valid character
    /// rather than on a NUL.
    /// </remarks>
    private static bool ReadField(Stream stream, ApeTags tags)
    {
        Span<byte> head = stackalloc byte[8];
        if (!ReadExactly(stream, head))
            return false;

        long size = BinaryPrimitives.ReadUInt32LittleEndian(head);
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);

        var key = new List<byte>(32);
        int c = -1;

        for (int i = 0; i < 1023; i++)
        {
            c = stream.ReadByte();
            if (c < 0)
                return false;
            if (c < 0x20 || c > 0x7E)
                break;

            key.Add((byte)c);
        }

        if (c != 0)
            return false;

        // AV_INPUT_BUFFER_PADDING_SIZE in the C; the check exists so the allocation below cannot
        // overflow, and the limit is kept rather than reasoned away.
        if (size > int.MaxValue - 64)
            return false;

        string keyText = Encoding.ASCII.GetString(key.ToArray());

        // THE VALUE IS READ ONCE, HERE, FOR BOTH KINDS OF ITEM. The binary branch used to walk the
        // stream itself, which meant the raw bytes were consumed and gone - and those raw bytes are
        // exactly what a rewrite has to carry forward to avoid destroying a cover it was not asked
        // to touch. Reading into a buffer and parsing from it costs an allocation the size of the
        // item, which a 16 MiB tag ceiling bounds, and buys a faithful carry.
        byte[] value = new byte[size];
        if (!ReadExactly(stream, value))
            return false;

        // Kept exactly as the file stores it, flags included, so WriteApeTag can put back an item
        // it was never asked about. See ApeItem.Value for why nothing is decoded first.
        tags.Items.Add(new ApeItem(keyText, flags, value));

        if ((flags & FlagIsBinary) != 0)
        {
            ReadBinaryField(tags, keyText, value);
            return true;
        }

        // APE SPECIFIES UTF-8, unlike ID3v1, which specifies nothing - so there is no encoding
        // heuristic here and invalid bytes become U+FFFD, which is also what ffprobe prints for
        // them. Id3v1.DecodeText guesses between UTF-8 and Windows-1252 precisely because that
        // format declares no encoding and the guess is the only way to read real files; importing
        // that guess into a format that does declare one would be adding a heuristic for no reason.
        tags.Tags[keyText] = Encoding.UTF8.GetString(TruncateAtNul(value));

        return true;
    }

    /// <summary>
    /// A binary field: a filename, then the bytes. Cover art arrives this way.
    /// </summary>
    /// <remarks>
    /// ffmpeg gives each binary field its own stream, puts the filename in that stream's metadata,
    /// and - when the filename looks like an image - attaches the rest as a picture. This port has
    /// no streams to make, so the filename goes in beside the text fields under the same key and an
    /// image becomes the attached picture.
    ///
    /// NARROWED, and recorded as such: the C asks `ff_guess_image2_codec(filename)`, which walks
    /// the whole image2 muxer list, and a non-image binary field becomes either extradata or an
    /// attachment stream. Neither has a consumer here, so the extensions below are the ones that
    /// carry album art in practice and anything else keeps its filename and drops its bytes.
    /// </remarks>
    private static void ReadBinaryField(ApeTags tags, string key, ReadOnlySpan<byte> value)
    {
        // avio_get_str over the item's value: up to its whole length, stopping after a NUL, and
        // counting the bytes it took rather than the length of the string.
        int consumed = 0;
        bool terminated = false;

        while (consumed < value.Length)
        {
            byte b = value[consumed];
            consumed++;

            if (b == 0)
            {
                terminated = true;
                break;
            }
        }

        int nameLength = terminated ? consumed - 1 : consumed;

        // `if (size <= ret)` - a field whose whole length was the filename has no payload, and the
        // C skips it with a warning rather than treating the absence as an error.
        if (value.Length <= consumed || !terminated)
        {
            if (nameLength > 0)
                tags.Tags[key] = Encoding.UTF8.GetString(value[..nameLength]);
            return;
        }

        string name = Encoding.UTF8.GetString(value[..nameLength]);
        tags.Tags[key] = name;

        ReadOnlySpan<byte> payload = value[consumed..];

        string? mime = GuessImageMime(name);
        if (mime is null)
        {
            // Not an image: ffmpeg keeps the bytes as extradata or an attachment, neither of which
            // this reader exposes. The bytes are dropped rather than silently attached as art - the
            // raw item is still carried on a rewrite, because ApeTags.Items holds it whatever it is.
            return;
        }

        byte[] picture = payload.ToArray();

        tags.AttachedPicture ??= picture;
        tags.AttachedPictureMimeType ??= mime;

        // EVERY picture, where AttachedPicture keeps only the first, and with the facts a summary
        // needs. THE MIME IS SNIFFED FROM THE BYTES rather than taken from the filename, which is
        // mov_read_covr's own pattern in this project: the extension decides WHETHER ffmpeg reads
        // the field as an image at all - so it stays the gate above, unchanged - and the bytes
        // decide WHICH image it is, because a file that calls a PNG '.jpg' is a real thing and the
        // declaration is the part that is wrong. THE TYPE COMES FROM THE KEY, since the APE
        // convention spells it there: 'Cover Art (Front)', 'Cover Art (Back)'. An unrecognised
        // spelling is Other rather than a guess at front cover.
        string sniffed = SniffImageMime(picture) ?? mime;

        tags.PictureSummaries.Add(new PictureSummary(
            PictureTypeForApeKey(key), sniffed, Description: null, picture.Length));

        tags.Pictures.Add(new EmbeddedPicture
        {
            Type = PictureTypeForApeKey(key),
            MimeType = sniffed,
            Description = null,
            Data = picture,
        });
    }

    /// <summary>
    /// The picture type an APE item key states, which is the only place APE states one.
    /// </summary>
    /// <remarks>
    /// There is no table for this in ffmpeg, because ffmpeg never needs the type: it makes an
    /// attachment stream and the key becomes that stream's title. The spellings below are the
    /// convention every tagger follows, matched case-insensitively and ignoring the spacing some
    /// write. ANYTHING UNRECOGNISED IS <see cref="PictureType.Other"/> - a 'Cover Art (Whatever)'
    /// is still cover art, but calling it a front cover would invent a fact the file did not state,
    /// which is the same decision an MP4's untyped <c>covr</c> gets.
    /// </remarks>
    internal static PictureType PictureTypeForApeKey(string key)
    {
        int open = key.IndexOf('(');
        int close = key.LastIndexOf(')');

        if (open < 0 || close < open)
            return PictureType.Other;

        string inside = key[(open + 1)..close].Trim();

        return inside.ToLowerInvariant() switch
        {
            "front" or "front cover" => PictureType.FrontCover,
            "back" or "back cover" => PictureType.BackCover,
            "artist" or "performer" => PictureType.Artist,
            "band" or "band logo" => PictureType.BandLogo,
            "composer" => PictureType.Composer,
            "conductor" => PictureType.Conductor,
            "lyricist" => PictureType.Lyricist,
            "media" => PictureType.Media,
            "leaflet" or "leaflet page" => PictureType.LeafletPage,
            "icon" => PictureType.FileIcon32,
            "illustration" => PictureType.Illustration,
            _ => PictureType.Other,
        };
    }

    /// <summary>What an image's own first bytes say it is, or null if they say nothing known.</summary>
    /// <remarks>
    /// Signatures only, in the order that makes each unambiguous. This exists because an APE
    /// binary item declares its type through a FILENAME, which is the least reliable declaration
    /// of any mechanism here - a tagger picks the extension, not the format.
    /// </remarks>
    internal static string? SniffImageMime(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 8 && data[..8].SequenceEqual("\u0089PNG\r\n\u001a\n"u8))
            return "image/png";

        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return "image/jpeg";

        if (data.Length >= 6 && (data[..6].SequenceEqual("GIF87a"u8)
                              || data[..6].SequenceEqual("GIF89a"u8)))
            return "image/gif";

        if (data.Length >= 2 && data[0] == 'B' && data[1] == 'M')
            return "image/bmp";

        if (data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8)
                              && data[8..12].SequenceEqual("WEBP"u8))
            return "image/webp";

        return null;
    }

    /// <summary>
    /// ff_guess_image2_codec, narrowed to the image types that appear as embedded art.
    /// </summary>
    private static string? GuessImageMime(string filename)
    {
        int dot = filename.LastIndexOf('.');
        if (dot < 0)
            return null;

        return filename[(dot + 1)..].ToLowerInvariant() switch
        {
            "jpg" or "jpeg" => "image/jpeg",
            "png" => "image/png",
            "gif" => "image/gif",
            "bmp" => "image/bmp",
            "webp" => "image/webp",
            "tif" or "tiff" => "image/tiff",
            _ => null,
        };
    }

    /// <summary>
    /// The value ends at its FIRST NUL, not at its last.
    /// </summary>
    /// <remarks>
    /// THIS WAS WRONG IN THE FIRST VERSION of this translation, and the sweep is what asked the
    /// question. The C reads `size` bytes, writes a NUL at `value[size]`, and hands the buffer to
    /// `av_dict_set` - which takes a C string, so the value ends at whichever NUL comes first. A
    /// NUL inside the field truncates it there and everything after it is discarded.
    ///
    /// The first version trimmed only TRAILING NULs, which is what the appended terminator looks
    /// like if you reason from the write rather than from the read. No fixture could tell the two
    /// apart, because ffmpeg's own APE writer emits exact-length values with no NUL at all, so the
    /// perturbation that removed the trimming stayed green - and chasing that is what turned up the
    /// difference. Confirmed against ffprobe: a field built as "Before\\0After" reads back as
    /// "Before", which is the row `tta-ape-interior-nul`.
    /// </remarks>
    private static ReadOnlySpan<byte> TruncateAtNul(byte[] value)
    {
        int nul = Array.IndexOf(value, (byte)0);
        return nul < 0 ? value : value.AsSpan(0, nul);
    }

    private static bool ReadExactly(Stream stream, Span<byte> buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = stream.Read(buffer[read..]);
            if (n <= 0)
                return false;
            read += n;
        }

        return true;
    }
}
