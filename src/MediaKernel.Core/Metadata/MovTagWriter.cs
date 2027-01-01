// Translated from the metadata half of libavformat/movenc.c: mov_write_string_tag,
// mov_write_string_data_tag, mov_write_trkn_tag and the ilst/meta/udta nesting around them.
//
// WHY MP4 IS THE DANGEROUS ONE, and the measurement that makes it safe.
//
// An MP4 tag lives at the bottom of a nest: moov > udta > meta > ilst > one atom per field. Every
// atom states its own length, so changing the tag changes four lengths, not one. And if `moov`
// sits BEFORE `mdat`, growing it pushes the media data later in the file - at which point every
// chunk offset in every track's `stco` or `co64` is wrong, and a file whose offsets are wrong does
// not play. That is the classic way a retagging tool destroys an audiobook.
//
// MEASURED IN THE USER'S LIBRARY, read-only, across all 55 MP4-family files:
//
//   every one is faststart - ftyp/moov/free/mdat, so moov DOES precede mdat
//   every one has exactly one `free` atom between moov and mdat
//   the smallest of those free atoms is 2,051 bytes; the median is 2,375
//
// That changes the problem completely. A `free` atom is slack - its whole purpose is to be
// reserved space - so a tag can grow into it, and as long as the total of moov plus free is
// unchanged, `mdat` DOES NOT MOVE AND NO OFFSET CHANGES AT ALL. iTunes left that room precisely
// so tags could be edited.
//
// And ffmpeg's own default layout is friendlier still: ftyp/free/mdat/moov, with moov LAST. There
// is nothing after it to push, so moov can grow by any amount with no offset consequences.
//
// So three cases, and only the third is refused:
//
//   moov is the last top-level atom      -> rewrite it at any size. Nothing follows it.
//   moov precedes mdat with free slack   -> absorb the delta in the free atom. mdat stays put.
//   neither                              -> mdat would have to move. REFUSED, loudly.
//
// The third is not a shrug. Moving mdat means rewriting every stco/co64 entry, and getting that
// wrong produces a file that looks fine until it is played. It deserves its own increment with
// its own gate, and until then a refusal is the honest answer: the file is left exactly as it was
// and the caller is told why.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MediaKernel.Core.Metadata;

/// <summary>One atom in an MP4 file: its type, where it starts, and how long it is.</summary>
public readonly record struct MovAtomSpan(string Type, long Offset, long Length, long PayloadOffset)
{
    public long End => Offset + Length;
}

/// <summary>Builds MP4 metadata atoms, as libavformat/movenc.c does.</summary>
public static class MovTagWriter
{
    /// <summary>
    /// mov_write_string_data_tag with long_style: the `data` sub-atom holding UTF-8 text.
    /// </summary>
    /// <remarks>
    /// Type 1 is UTF-8 and the locale is zero. The short style - a 16-bit length and a language
    /// code instead of a data atom - is for the `udta` text atoms QuickTime used, not for `ilst`,
    /// and this writer only produces `ilst`.
    /// </remarks>
    private static byte[] StringDataAtom(string value)
    {
        byte[] text = Encoding.UTF8.GetBytes(value);
        var atom = new List<byte>(16 + text.Length);

        atom.AddRange(BigEndian32(16 + text.Length));
        atom.AddRange("data"u8);
        atom.AddRange(BigEndian32(1));      // UTF-8
        atom.AddRange(BigEndian32(0));      // locale
        atom.AddRange(text);

        return atom.ToArray();
    }

    /// <summary>
    /// mov_write_covr: ONE `covr` atom holding one `data` sub-atom per picture (movenc.c:4724).
    /// </summary>
    /// <remarks>
    /// THE FORMAT IS A NUMBER, NOT A MIME TYPE, and that single fact is why embedded art needed a
    /// conversion policy at all. Where a `data` atom holding text carries type 1 for UTF-8, one
    /// holding a picture carries the format itself: 0xD for JPEG, 0xE for PNG, 0x1B for BMP
    /// (codec_cover_image_tags, movenc.c:2145). There is no string to put a MIME type in, so
    /// anything outside those three is not expressible here - a WebP cover cannot go into an MP4
    /// at all, however the bytes are labelled, and the choice is convert or refuse.
    ///
    /// AND THERE IS NO PICTURE TYPE FIELD. `covr` is a bare list: no front-versus-back, no
    /// description, no dimensions. So a set of pictures that ID3v2 and FLAC can label individually
    /// FLATTENS here, and their order is the only thing that survives. That is the container's
    /// limitation rather than this writer's, and it is worth stating plainly because it is the one
    /// place where writing all four formats from one MediaMetadata genuinely loses information.
    ///
    /// The C emits the `covr` header lazily - `if (!pos)` - so a file with no cover art gets no
    /// empty atom. Same here: an empty list returns nothing at all rather than an eight-byte
    /// `covr` that readers would have to tolerate.
    /// </remarks>
    private static byte[] CoverAtom(IReadOnlyList<PreparedPicture> pictures)
    {
        if (pictures.Count == 0)
            return [];

        var body = new List<byte>();

        foreach (PreparedPicture picture in pictures)
        {
            // 16 = the data atom's own header and its two 32-bit fields, exactly as the C writes
            // `avio_wb32(pb, 16 + trk->cover_image->size)`.
            body.AddRange(BigEndian32(16 + picture.Data.Length));
            body.AddRange("data"u8);
            body.AddRange(BigEndian32(CoverImageTag(picture.Format)));
            body.AddRange(BigEndian32(0));
            body.AddRange(picture.Data);
        }

        return [.. BigEndian32(8 + body.Count), .. "covr"u8, .. body];
    }

    /// <summary>
    /// codec_cover_image_tags: the numeric format flag a `covr` data atom carries (movenc.c:2145).
    /// </summary>
    /// <remarks>
    /// Three formats and no more. An unknown one THROWS rather than guessing at a flag: a `data`
    /// atom whose declared format does not match its payload is worse than no atom, because every
    /// player will try to decode it as the format claimed.
    /// </remarks>
    private static int CoverImageTag(PictureFormat format) => format switch
    {
        PictureFormat.Jpeg => 0xD,
        PictureFormat.Png => 0xE,
        PictureFormat.Bmp => 0x1B,

        _ => throw new NotSupportedException(
            $"MP4's covr atom names its format with a numeric flag and has one for JPEG, PNG and " +
            $"BMP only, so a {format} picture cannot be written to it. Reaching here means the " +
            "preparation step let through a format it should have converted or refused, which is " +
            "a fault in this writer rather than in the caller's picture."),
    };

    /// <summary>mov_write_string_tag: a named atom wrapping a `data` sub-atom.</summary>
    private static byte[] StringAtom(string name, string value)
    {
        byte[] data = StringDataAtom(value);
        byte[] type = AtomType(name);

        return [.. BigEndian32(8 + data.Length), .. type, .. data];
    }

    /// <summary>
    /// mov_write_trkn_tag: the track or disc number, which is NOT text.
    /// </summary>
    /// <remarks>
    /// A fixed 32-byte atom whose payload is eight zero bytes, then three 16-bit values - a zero,
    /// the number, the total - and a final zero. The C writes the size as a literal 32 and the
    /// inner size as 24, which is worth copying rather than computing: it makes the shape obvious
    /// and matches byte for byte.
    ///
    /// Note the total is written even when it is zero, because the field is fixed-width. A reader
    /// then sees a total of nothing, which is how "track 5" rather than "track 5 of 12" is
    /// expressed.
    /// </remarks>
    private static byte[] TrackNumberAtom(string name, int number, int total)
    {
        var atom = new List<byte>(32);

        atom.AddRange(BigEndian32(32));
        atom.AddRange(AtomType(name));
        atom.AddRange(BigEndian32(24));
        atom.AddRange("data"u8);
        atom.AddRange(BigEndian32(0));
        atom.AddRange(BigEndian32(0));
        atom.AddRange(BigEndian16(0));
        atom.AddRange(BigEndian16(number));
        atom.AddRange(BigEndian16(total));
        atom.AddRange(BigEndian16(0));

        return atom.ToArray();
    }

    /// <summary>movenc's order, then the fields it has no atom for in the order iTunes lists them.</summary>
    private static readonly (string Atom, string[] Fields)[] IlstFields =
    [
        ("©nam", ["title"]), ("©ART", ["artist"]), ("aART", ["album_artist"]),
        ("©wrt", ["composer"]), ("©alb", ["album"]), ("©day", ["date"]), ("©cmt", ["comment"]),
        ("©gen", ["genre"]), ("cprt", ["copyright"]), ("©too", ["encoder"]),
        ("desc", ["description"]), ("trkn", ["track"]), ("disk", ["disc"]),
        ("©grp", CanonicalTags.GroupingKeys), ("©lyr", ["lyrics"]), ("ldes", ["synopsis"]),
        ("sonm", CanonicalTags.SortTitleKeys), ("soar", CanonicalTags.SortArtistKeys),
        ("soal", CanonicalTags.SortAlbumKeys), ("soaa", CanonicalTags.SortAlbumArtistKeys),
        ("soco", CanonicalTags.SortComposerKeys), ("tmpo", CanonicalTags.BpmKeys),
        ("cpil", CanonicalTags.CompilationKeys),
    ];

    /// <summary>Where a field goes among the ones being added.</summary>
    internal static int IlstOrder(string field)
    {
        int at = Array.FindIndex(IlstFields,
            f => f.Fields.Contains(field, StringComparer.OrdinalIgnoreCase));
        return at < 0 ? IlstFields.Length : at;
    }

    /// <summary>
    /// The atom for one field, in the shape of the one it replaces when there is one.
    /// </summary>
    /// <remarks>
    /// A field with no atom of its own becomes a freeform one, which is where iTunes, Mp3tag and
    /// Picard keep such fields. They used to be dropped without a word.
    /// </remarks>
    internal static byte[]? FieldAtom(string field, string value, IlstEntry? replaced)
    {
        // A numbered entry means whatever the file's own key table says, so it is not rebuilt here.
        if (replaced is not null && replaced.Type.Any(c => c < ' '))
            return null;

        if (replaced?.Type == "----")
            return FreeformAtom(field, value, FreeformMean(replaced.Bytes));

        int order = IlstOrder(field);
        string? type = order < IlstFields.Length ? IlstFields[order].Atom : replaced?.Type;

        switch (type)
        {
            case null:
                return FreeformAtom(field, value, FreeformMeanOfItunes);

            case "trkn" or "disk":
            {
                var pair = new List<byte>();
                AddPair(pair, type, new Dictionary<string, string> { [field] = value }, field);
                return pair.Count > 0 ? [.. pair] : null;
            }

            case "tmpo":
                return ushort.TryParse(value, out ushort beats)
                    ? IntegerAtom(type, BigEndian16(beats))
                    : FreeformAtom("BPM", value, FreeformMeanOfItunes);

            case "cpil" or "pgap" or "pcst" or "stik" or "rtng" or "hdvd" or "akID" or "egid":
                return byte.TryParse(value, out byte number) ? IntegerAtom(type, [number]) : null;

            case "tves" or "tvsn":
                return int.TryParse(value, out int episode)
                    ? IntegerAtom(type, BigEndian32(episode))
                    : null;

            default:
                return StringAtom(type, value);
        }
    }

    private const string FreeformMeanOfItunes = "com.apple.iTunes";

    /// <summary>A named atom holding a big-endian integer, which is data type 21.</summary>
    private static byte[] IntegerAtom(string type, byte[] value) =>
        Wrap(type, Wrap("data", [.. BigEndian32(21), .. BigEndian32(0), .. value]));

    private static byte[] FreeformAtom(string name, string value, string mean) =>
        Wrap("----",
        [
            .. Wrap("mean", [.. BigEndian32(0), .. Encoding.UTF8.GetBytes(mean)]),
            .. Wrap("name", [.. BigEndian32(0), .. Encoding.UTF8.GetBytes(name)]),
            .. StringDataAtom(value),
        ]);

    /// <summary>Whose name a freeform atom carries, so that a changed value stays theirs.</summary>
    private static string FreeformMean(byte[] atom)
    {
        using var stream = new MemoryStream(atom);

        return Find(ReadAtoms(stream, 8, atom.Length), "mean") is { } mean && mean.Length > 12
            ? Encoding.UTF8.GetString(atom, (int)mean.PayloadOffset + 4, (int)mean.Length - 12)
            : FreeformMeanOfItunes;
    }

    /// <summary>The <c>rate</c> atom, whose value is text.</summary>
    internal static byte[] RateAtom(string value) => StringAtom("rate", value);

    /// <summary>The <c>covr</c> atom, or nothing when there are no pictures.</summary>
    internal static byte[] Cover(IReadOnlyList<PreparedPicture> pictures) =>
        pictures.Count > 0 ? CoverAtom(pictures) : [];

    private static void AddPair(List<byte> body, string name,
                                IReadOnlyDictionary<string, string> tags, string key)
    {
        if (!tags.TryGetValue(key, out string? value) || value.Length == 0)
            return;

        int slash = value.IndexOf('/');
        string first = slash < 0 ? value : value[..slash];

        int total = 0;
        if (slash >= 0 && slash + 1 < value.Length)
            int.TryParse(value[(slash + 1)..].Trim(), out total);

        // "/1" is a total without a number, which the atom has room for.
        if (!int.TryParse(first.Trim(), out int number) && first.Trim().Length > 0)
            return;
        if (number == 0 && total == 0)
            return;

        body.AddRange(TrackNumberAtom(name, number, total));
    }

    /// <summary>
    /// The atom type as four bytes. 0xA9 IS A BYTE, not a character.
    /// </summary>
    /// <remarks>
    /// This is the writing side of the `0xA9` bug Stage 1 was built to end. The reader's fault was
    /// turning the atom type into a string with an ASCII encoder, which maps 0xA9 to '?' so no
    /// copyright-sign atom could ever match. Latin-1 is used here because it maps every code point
    /// below 256 to the byte of the same value, which for these four-character names is exactly
    /// the identity - and ASCII would make the same mistake in the other direction.
    /// </remarks>
    private static byte[] AtomType(string name)
    {
        if (name.Length != 4)
            throw new ArgumentException($"'{name}' is not a four-character atom type.", nameof(name));

        return Encoding.Latin1.GetBytes(name);
    }

    /// <summary>
    /// Walks the atoms directly inside a container, by offset and length.
    /// </summary>
    /// <remarks>
    /// Seeking by the declared length rather than scanning for the next recognisable type, which
    /// is the lesson recorded as "seek to the box end": arithmetic on a remainder trusts whatever
    /// wrote the file, and a desynchronised walk loses a whole track silently.
    ///
    /// The 64-bit form matters here and not only in theory: a size of 1 means the real length is
    /// an eight-byte value after the type, and audiobook `mdat` atoms are the usual reason a file
    /// needs one.
    /// </remarks>
    public static List<MovAtomSpan> ReadAtoms(Stream stream, long start, long end)
    {
        var atoms = new List<MovAtomSpan>();
        long position = start;

        while (position + 8 <= end)
        {
            stream.Position = position;

            Span<byte> header = stackalloc byte[8];
            if (stream.Read(header) < 8)
                break;

            long length = (uint)((header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3]);
            string type = Encoding.Latin1.GetString(header[4..]);
            long payload = position + 8;

            if (length == 1)
            {
                Span<byte> extended = stackalloc byte[8];
                if (stream.Read(extended) < 8)
                    break;

                length = 0;
                for (int i = 0; i < 8; i++)
                    length = (length << 8) | extended[i];

                payload = position + 16;
            }
            else if (length == 0)
            {
                // "to the end of the container", which is legal for the last atom.
                length = end - position;
            }

            if (length < 8 || position + length > end)
                break;

            atoms.Add(new MovAtomSpan(type, position, length, payload));
            position += length;
        }

        return atoms;
    }

    /// <summary>Finds a child atom by type, or null.</summary>
    public static MovAtomSpan? Find(List<MovAtomSpan> atoms, string type)
    {
        foreach (MovAtomSpan atom in atoms)
            if (atom.Type == type)
                return atom;

        return null;
    }

    /// <summary>An atom of the given type wrapping a payload, with its length filled in.</summary>
    public static byte[] Wrap(string type, byte[] payload) =>
        [.. BigEndian32(8 + payload.Length), .. AtomType(type), .. payload];

    /// <summary>
    /// The name Windows stores a star rating under, inside `Xtra`.
    /// </summary>
    public const string SharedUserRatingName = "WM/SharedUserRating";

    /// <summary>
    /// An `Xtra` atom carrying <paramref name="value"/> as the rating, keeping every other entry
    /// the file already had.
    /// </summary>
    /// <remarks>
    /// <para>
    /// THIS IS THE RATING CONVENTION THIS WRITER PUTS IN AN MP4, and the choice is the user's
    /// rather than this code's. Four conventions can carry one - `rate` inside `ilst`, a freeform
    /// `----:com.apple.iTunes:RATING`, `rtng` (which is not a rating at all) and this - and only
    /// this one is displayed by the operating system the files live on. It was measured, not
    /// assumed: an entry hand-built at VARTYPE 19 in eight little-endian bytes reads back through
    /// the Windows shell as stars, and the same value at VARTYPE 3 in four bytes reads back
    /// "Unrated". So eight bytes at type 19 is what is written here, and nothing else.
    /// </para>
    /// <para>
    /// EVERY OTHER ENTRY IS COPIED BYTE FOR BYTE RATHER THAN RE-ENCODED. An `Xtra` atom holds
    /// whatever Windows Media Player and the Zune software put in it - WM/SubTitle, WM/Mood, a
    /// ZuneCollectionID holding a 16-byte VT_CLSID GUID - and this writer understands exactly one
    /// of those names. Re-serialising an entry whose value type it cannot decode would be
    /// inventing bytes; splicing the old entry's declared span through unchanged cannot.
    /// </para>
    /// <para>
    /// A WALK THAT CANNOT BE TRUSTED IS REFUSED, NOT REPAIRED. If an entry's declared size does
    /// not fit the atom the old entries are not copied at all and the write throws, because the
    /// alternative is writing a file whose `Xtra` is half the old one and half new - and the
    /// reader, following ExifTool, stops its walk at the first bad size and would simply not see
    /// the rating that was just written.
    /// </para>
    /// </remarks>
    /// <param name="existing">The whole old `Xtra` atom including its header, or empty for none.</param>
    /// <param name="value">The rating, 0 to 99, as Windows scales it.</param>
    public static byte[] XtraAtom(ReadOnlySpan<byte> existing, ulong value)
    {
        if (value > 99)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value,
                "A Windows shared user rating runs from 0 to 99 - the shell writes 0, 1, 25, 50, "
                + "75 and 99 for zero through five stars - and a wider value would be stored "
                + "faithfully and then displayed as something nobody chose.");
        }

        var body = new List<byte>();

        if (!existing.IsEmpty)
            body.AddRange(XtraEntriesOtherThanTheRating(existing));

        // The entry: its own size, the name length, the name, one value, and that value's length
        // (which counts its own four bytes and the two type bytes, so eight bytes of data makes
        // fourteen), the VARTYPE, and the data LITTLE-endian inside this big-endian container.
        byte[] name = Encoding.ASCII.GetBytes(SharedUserRatingName);
        int entrySize = 4 + 4 + name.Length + 4 + 4 + 2 + 8;

        body.AddRange(BigEndian32(entrySize));
        body.AddRange(BigEndian32(name.Length));
        body.AddRange(name);
        body.AddRange(BigEndian32(1));
        body.AddRange(BigEndian32(4 + 2 + 8));
        body.AddRange(BigEndian16(19));

        byte[] little = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(little, value);
        body.AddRange(little);

        return Wrap("Xtra", body.ToArray());
    }

    /// <summary>
    /// The old atom's entries, verbatim, with any <c>WM/SharedUserRating</c> entry left out.
    /// </summary>
    /// <remarks>
    /// The framing is the one MovMetadata.MovReadXtra reads, and deliberately the same bounds:
    /// an entry is a 32-bit size including itself, a 32-bit name length, the name, and then the
    /// value block. Nothing inside the value block is parsed here - only the entry's declared
    /// span, because that is all a verbatim copy needs - but the name must be read to know
    /// whether to drop the entry, and ExifTool's <c>nameLength + 18 &gt; size</c> bound is what
    /// says a name length is believable.
    /// </remarks>
    private static List<byte> XtraEntriesOtherThanTheRating(ReadOnlySpan<byte> atom)
    {
        if (atom.Length < 8)
        {
            throw new ArgumentException(
                $"An Xtra atom is at least its own eight-byte header and this one is "
                + $"{atom.Length} bytes. Refusing to rewrite a rating into an atom that cannot "
                + "be walked.", nameof(atom));
        }

        var kept = new List<byte>();
        int at = 8;

        while (atom.Length - at >= 8)
        {
            int entryStart = at;
            int size = ReadBigEndian32(atom, at);
            int nameLength = ReadBigEndian32(atom, at + 4);

            if (size < 8 || entryStart + size > atom.Length || nameLength < 0
                || nameLength + 18 > size)
            {
                throw new InvalidDataException(
                    $"The Xtra atom's entry at byte {entryStart} declares a size of {size} and a "
                    + $"name length of {nameLength}, which do not fit the {atom.Length}-byte "
                    + "atom. The reader stops its walk at exactly this point, so writing a "
                    + "rating after it would store a rating nothing can read. The file has not "
                    + "been modified.");
            }

            string name = Encoding.UTF8.GetString(
                atom.Slice(at + 8, nameLength)).TrimEnd('\0');

            if (!string.Equals(name, SharedUserRatingName, StringComparison.Ordinal))
                kept.AddRange(atom.Slice(entryStart, size));

            at = entryStart + size;
        }

        return kept;
    }
    /// <summary>A `free` atom of a given total length, which is slack and nothing else.</summary>
    public static byte[] FreeAtom(int totalLength)
    {
        if (totalLength < 8)
            throw new ArgumentOutOfRangeException(nameof(totalLength), totalLength,
                "A free atom still needs its own eight-byte header.");

        return [.. BigEndian32(totalLength), .. "free"u8, .. new byte[totalLength - 8]];
    }

    /// <summary>
    /// A `meta` atom containing an `hdlr` that says "iTunes metadata" and then the ilst.
    /// </summary>
    /// <remarks>
    /// `meta` is the awkward level: it carries a four-byte VERSION AND FLAGS word before its
    /// children, which `udta` and `ilst` do not, and a writer that omits it produces a meta whose
    /// first child appears to start four bytes early.
    ///
    /// The `hdlr` is not optional in practice. movenc writes one declaring the handler type
    /// `mdir` with the manufacturer `appl`, and players that look for it - iTunes among them -
    /// ignore an `ilst` that arrives without it. Its own payload is a version/flags word, the
    /// predefined zero, the handler type, the manufacturer, two reserved words and an empty name.
    /// </remarks>
    public static byte[] MetaAtom(byte[] ilst)
    {
        var hdlr = new List<byte>();
        hdlr.AddRange(BigEndian32(0));          // version and flags
        hdlr.AddRange(BigEndian32(0));          // predefined
        hdlr.AddRange("mdir"u8);                // handler type: metadata
        hdlr.AddRange("appl"u8);                // manufacturer
        hdlr.AddRange(BigEndian32(0));          // reserved flags
        hdlr.AddRange(BigEndian32(0));          // reserved flags mask
        hdlr.Add(0);                            // an empty, NUL-terminated name

        var body = new List<byte>();
        body.AddRange(BigEndian32(0));          // meta's own version and flags
        body.AddRange(Wrap("hdlr", hdlr.ToArray()));
        body.AddRange(ilst);

        return Wrap("meta", body.ToArray());
    }

    /// <summary>One track's chunk offset table, located inside a moov atom held in memory.</summary>
    /// <param name="IsSixtyFour">True for `co64`, false for `stco` - eight bytes per entry or four.</param>
    public readonly record struct ChunkOffsetTable(bool IsSixtyFour, int EntriesAt, int Count)
    {
        /// <summary>The bytes this table's entries occupy.</summary>
        public int EntryBytes => Count * (IsSixtyFour ? 8 : 4);
    }

    /// <summary>
    /// Finds every chunk offset table in a moov atom, following the only path they live on.
    /// </summary>
    /// <remarks>
    /// THE WALK IS RESTRICTED TO moov &gt; trak &gt; mdia &gt; minf &gt; stbl ON PURPOSE. A generic
    /// recursive walk would descend into leaf atoms whose payloads are not atoms at all, and a run
    /// of sample data that happens to read as a plausible length and the four bytes "stco" would
    /// then be treated as a table and have a delta added to it. The path is written down in the
    /// specification; following it is both safer and shorter than guessing which atoms are
    /// containers.
    /// </remarks>
    public static List<ChunkOffsetTable> FindChunkOffsetTables(ReadOnlySpan<byte> moov)
    {
        var tables = new List<ChunkOffsetTable>();

        // moov's payload begins after its own eight-byte header.
        foreach ((string type, int payloadAt, int payloadEnd) in Children(moov, 8, moov.Length))
        {
            if (type != "trak")
                continue;

            foreach ((string mdiaType, int mdiaAt, int mdiaEnd) in Children(moov, payloadAt, payloadEnd))
            {
                if (mdiaType != "mdia")
                    continue;

                foreach ((string minfType, int minfAt, int minfEnd) in Children(moov, mdiaAt, mdiaEnd))
                {
                    if (minfType != "minf")
                        continue;

                    foreach ((string stblType, int stblAt, int stblEnd) in Children(moov, minfAt, minfEnd))
                    {
                        if (stblType != "stbl")
                            continue;

                        foreach ((string leaf, int leafAt, int leafEnd) in Children(moov, stblAt, stblEnd))
                        {
                            if (leaf is not ("stco" or "co64"))
                                continue;

                            // version and flags, then a 32-bit entry count, then the entries.
                            int count = ReadBigEndian32(moov, leafAt + 4);
                            int entriesAt = leafAt + 8;
                            int entryBytes = count * (leaf == "co64" ? 8 : 4);

                            if (count < 0 || entriesAt + entryBytes > leafEnd)
                            {
                                throw new InvalidDataException(
                                    $"A {leaf} atom declares {count} entries, which do not fit in " +
                                    $"the {leafEnd - entriesAt} bytes it has. The table cannot be " +
                                    "rewritten without knowing where it ends.");
                            }

                            tables.Add(new ChunkOffsetTable(leaf == "co64", entriesAt, count));
                        }
                    }
                }
            }
        }

        return tables;
    }

    /// <summary>
    /// Adds <paramref name="delta"/> to every chunk offset that points past the old moov.
    /// </summary>
    /// <remarks>
    /// WHICH OFFSETS MOVE IS THE WHOLE QUESTION, and the rule here is that EVERY chunk offset must
    /// be past the end of the old moov, or the file is refused. Everything after the old moov has
    /// been displaced by exactly delta, so every one of those gets delta and the file is correct.
    ///
    /// The two cases that rule excludes are worth naming, because the first could have been
    /// handled and deliberately is not. A file with media on BOTH sides of its moov -
    /// ftyp/mdat/moov/mdat, which a QuickTime edit can produce - has offsets that must not move at
    /// all beside offsets that must, and skipping the ones below the moov would be right. It is
    /// refused anyway, because no file reachable from here has that layout, so the skip would be
    /// UNTESTED CODE ON THE ONE PATH IN THIS WRITER THAT CAN MAKE A FILE UNPLAYABLE. A refusal
    /// that is wrong costs the user a message; a silent skip that is wrong costs them the file.
    /// The second case is simply a corrupt file: an offset INSIDE the moov, where media cannot be.
    ///
    /// The 32-bit case is refused rather than promoted, for the same reason. A `stco` entry that no
    /// longer fits in 32 bits needs the atom replaced by a `co64`, which makes moov bigger, which
    /// moves mdat further, which can push another entry over - ffmpeg resolves exactly that loop in
    /// compute_moov_size (movenc.c:8596) by recomputing and adjusting a second time. Reaching it
    /// honestly needs a file whose media runs past 4 GB, and this project forbids creating one.
    /// What IS gated is that the arithmetic refuses rather than wrapping, because a wrapped offset
    /// is a small number that looks perfectly reasonable and addresses the wrong end of the file.
    /// </remarks>
    public static int ShiftChunkOffsets(Span<byte> moov, long delta, long oldMoovOffset,
                                        long oldMoovEnd)
    {
        List<ChunkOffsetTable> tables = FindChunkOffsetTables(moov);
        int shifted = 0;

        foreach (ChunkOffsetTable table in tables)
        {
            for (int i = 0; i < table.Count; i++)
            {
                int at = table.EntriesAt + (i * (table.IsSixtyFour ? 8 : 4));
                long offset = table.IsSixtyFour
                    ? ReadBigEndian64(moov, at)
                    : (uint)ReadBigEndian32(moov, at);

                if (offset < oldMoovEnd)
                {
                    throw new InvalidDataException(
                        $"A chunk offset points to byte {offset}, which is not past the moov atom " +
                        $"ending at {oldMoovEnd}. Either the file carries media on both sides of " +
                        "its moov - in which case some offsets must move and some must not, and " +
                        "no file this writer can reach is laid out that way, so the code to tell " +
                        "them apart would be untested - or the offset is inside the moov, where " +
                        "media cannot be. Refused either way, with the file unmodified.");
                }

                long moved = offset + delta;

                if (!table.IsSixtyFour && moved > uint.MaxValue)
                {
                    throw new NotSupportedException(
                        $"Moving the media data would put a chunk at byte {moved}, past the " +
                        "4 GB a 32-bit stco entry can address. The table would have to become a " +
                        "co64, which makes moov larger, which moves the media further still - so " +
                        "the file needs remuxing rather than retagging. The file has not been " +
                        "modified.");
                }

                if (moved < 0)
                {
                    throw new InvalidDataException(
                        $"Moving the media data would put a chunk at byte {moved}.");
                }

                if (table.IsSixtyFour)
                    WriteBigEndian64(moov, at, moved);
                else
                    WriteBigEndian32(moov, at, (uint)moved);

                shifted++;
            }
        }

        return shifted;
    }

    /// <summary>
    /// The atoms directly inside a byte range, as (type, payload start, payload end).
    /// </summary>
    /// <remarks>
    /// A 64-bit length (the 1 sentinel) is read, because a `mdat` uses one routinely and there is
    /// no rule saying a `moov` child may not. A length of 0 - "to the end of the container" - is
    /// also honoured, as ReadAtoms does for a file.
    /// </remarks>
    private static IEnumerable<(string Type, int PayloadAt, int PayloadEnd)> Children(
        ReadOnlySpan<byte> buffer, int start, int end)
    {
        // Collected rather than yielded, because a span cannot be captured by an iterator.
        var children = new List<(string, int, int)>();
        int at = start;

        while (at + 8 <= end)
        {
            long length = (uint)ReadBigEndian32(buffer, at);
            string type = Encoding.Latin1.GetString(buffer.Slice(at + 4, 4));
            int payloadAt = at + 8;

            if (length == 1)
            {
                if (at + 16 > end)
                    break;

                length = ReadBigEndian64(buffer, at + 8);
                payloadAt = at + 16;
            }
            else if (length == 0)
            {
                length = end - at;
            }

            if (length < 8 || at + length > end)
                break;

            children.Add((type, payloadAt, at + (int)length));
            at += (int)length;
        }

        return children;
    }

    private static int ReadBigEndian32(ReadOnlySpan<byte> buffer, int at) =>
        (buffer[at] << 24) | (buffer[at + 1] << 16) | (buffer[at + 2] << 8) | buffer[at + 3];

    private static long ReadBigEndian64(ReadOnlySpan<byte> buffer, int at)
    {
        long value = 0;

        for (int i = 0; i < 8; i++)
            value = (value << 8) | buffer[at + i];

        return value;
    }

    private static void WriteBigEndian32(Span<byte> buffer, int at, uint value)
    {
        buffer[at] = (byte)(value >> 24);
        buffer[at + 1] = (byte)(value >> 16);
        buffer[at + 2] = (byte)(value >> 8);
        buffer[at + 3] = (byte)value;
    }

    private static void WriteBigEndian64(Span<byte> buffer, int at, long value)
    {
        for (int i = 0; i < 8; i++)
            buffer[at + i] = (byte)(value >> (56 - (8 * i)));
    }

    private static byte[] BigEndian32(int value) =>
    [
        (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value,
    ];

    private static byte[] BigEndian16(int value) => [(byte)(value >> 8), (byte)value];
}
