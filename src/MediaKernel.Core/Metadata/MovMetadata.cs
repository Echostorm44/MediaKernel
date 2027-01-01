// Translated from the metadata half of libavformat/mov.c: mov_read_udta_string, mov_read_ilst,
// mov_read_keys, mov_read_custom, mov_read_meta, mov_read_covr and the four small parse helpers.
//
// WHY THIS REPLACES THE EARLIER PARSER RATHER THAN PATCHING IT
//
// The earlier MP4 metadata parser turned each atom's four type bytes into a string with
// Encoding.ASCII and compared that against keys like "(c)nam". ASCII maps every byte above 0x7F
// to '?', and the iTunes atoms are named with the copyright sign - 0xA9 - so the comparison could
// never match for any of them. Every title, artist, album, composer, genre and date in an iTunes
// file read back as null.
//
// The fix is not a different encoding. ffmpeg never makes a string out of the type at all: the
// atom type is a 32-bit integer, built by MKTAG from four raw bytes and compared as an integer,
// and MKTAG(0xa9,'n','a','m') is simply a number. A port that keeps the C's data layout cannot
// have this bug, which is the whole argument for translating rather than reconstructing - the
// shape of the original is load-bearing, and the string was never part of it.
//
// WHAT THE TWO LAYOUTS ARE, BECAUSE THE SAME ATOM MEANS TWO DIFFERENT THINGS
//
// A `udta` atom's payload depends on who wrote it, and `itunes_metadata` is the switch:
//
//   QuickTime: a 16-bit string length, a 16-bit language code, then the text - often in Mac OS
//              Roman rather than anything Unicode, which is what mov_read_mac_string is for.
//   iTunes:    a nested `data` atom carrying a 32-bit type - 1 UTF-8, 3 Mac, 21/22 signed and
//              unsigned big-endian integers of 1 to 4 bytes, 23 float32, 13/14/27 picture formats.
//
// ffmpeg sets the flag when it enters `ilst` and clears it on the way out, so the same function
// reads both. This keeps that.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace MediaKernel.Core.Metadata;

/// <summary>
/// Reads MP4/MOV/M4A/M4B metadata into the tag names ffmpeg normalises to, so one mapping layer
/// serves every container.
/// </summary>
public static class MovMetadata
{
    /// <summary>
    /// The result of a read: tags under ffmpeg's canonical names, plus the cover art if the file
    /// carried any.
    /// </summary>
    public sealed class MovTags
    {
        public Dictionary<string, string> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);
        public byte[]? AttachedPicture { get; set; }
        public string? AttachedPictureMimeType { get; set; }

        /// <summary>
        /// What the file declares about each `covr` picture, without the pictures.
        /// </summary>
        /// <remarks>
        /// AN MP4 DECLARES LESS ABOUT A PICTURE THAN ANY OTHER MECHANISM HERE. A `covr` atom has
        /// a data-type field saying JPEG or PNG and a length, and that is all: no picture type,
        /// no description, no dimensions. So these summaries carry
        /// <see cref="PictureType.Other"/> rather than a guess at front cover - a `covr` IS
        /// conventionally the front cover, but the file does not say so, and the one place that
        /// distinction matters is a scan trying to tell a cover from a 32x32 file icon.
        /// </remarks>
        public List<PictureSummary> PictureSummaries { get; } = new();

        /// <summary>
        /// Every `covr` picture in the file, payload included - what a WRITER needs rather than
        /// what a scan needs.
        /// </summary>
        /// <remarks>
        /// THE SUMMARIES ARE NOT A SUBSTITUTE, which is how this came to be missing. A caller
        /// asking "has this file got art?" is answered completely by
        /// <see cref="PictureSummaries"/>, so nothing went red - but a read-modify-write hands
        /// <see cref="MediaMetadata.Pictures"/> back to the writer, and with this empty an M4A
        /// retag had no picture to carry.
        ///
        /// EVERY picture, where <see cref="AttachedPicture"/> keeps only the first: an audiobook
        /// with a cover and a back cover has two here and one there. Each carries
        /// <see cref="PictureType.Other"/> for the reason the summaries do - a `covr` atom does
        /// not state a picture type, and inventing front cover for it would be a guess the file
        /// does not support.
        /// </remarks>
        public List<EmbeddedPicture> Pictures { get; } = new();

        /// <summary>
        /// Ratings from the two atoms libavformat has no code for, kept OUT of <see cref="Tags"/>.
        /// </summary>
        /// <remarks>
        /// Separate from the tag dictionary, and deliberately. <see cref="Tags"/> is checked
        /// against what ffprobe reports from the same bytes; a key in it that ffmpeg never
        /// produces turns that comparison into a list of differences to explain away rather than
        /// a verdict. Neither `rate` nor `Xtra` appears anywhere in libavformat, so they can only
        /// be read by departing from the C, and the departure is confined to a field the oracle
        /// does not look at.
        ///
        /// The freeform rating conventions are NOT here. `----:com.apple.iTunes:RATING` and a
        /// freeform `Rating` arrive through mov_read_custom, which ffmpeg does have, so they land
        /// in <see cref="Tags"/> like any other freeform field and are recognised afterwards by
        /// <see cref="TrackRatings"/>.
        /// </remarks>
        public List<TrackRating> Ratings { get; } = new();

        /// <summary>
        /// Beats per minute from the `tmpo` atom, kept out of <see cref="Tags"/> for the same
        /// reason the ratings are.
        /// </summary>
        /// <remarks>
        /// `tmpo` is the odd one of the three atoms this file reads without a C function to
        /// translate, because ffmpeg is not merely silent about it - movenc.c has
        /// mov_write_tmpo_tag and WRITES one, from a metadata key spelled `tmpo`, while mov.c's
        /// read table has no entry at all. So the reference can produce a fixture it cannot
        /// itself read back, which is a better oracle than `rate` or `Xtra` get: the bytes under
        /// test are ffmpeg's own rather than ours.
        /// </remarks>
        public int? Bpm { get; set; }
    }

    // =============================================================================================
    // MKTAG, and the atom table that is a switch in the C
    // =============================================================================================

    /// <summary>
    /// MKTAG. The four bytes in the order they appear in the file, which is how avio_rl32 reads
    /// them - so the first character occupies the LOW byte.
    /// </summary>
    private static uint MkTag(int a, int b, int c, int d) =>
        (uint)(a | (b << 8) | (c << 16) | (d << 24));

    private enum ParseKind
    {
        Text,
        TrackOrDiscNumber,
        Int8NoPadding,
        Int8BypassPadding,
        Gnre,

        /// <summary>
        /// mov_metadata_loci: the 3GPP location atom, which produces a "location" tag in a format
        /// of its own and not a plain string.
        /// </summary>
        Loci,

        /// <summary>
        /// QuickTime highlights (<c>HMMT</c>), which are chapters rather than tags and so are read
        /// by the demuxer that owns the chapter list, not here. Reaching this is a bug: the atom
        /// table must not route an atom to a parser that does not exist.
        /// </summary>
        Unported,
    }

    private readonly record struct UdtaEntry(string? Key, ParseKind Parse, bool Raw);

    /// <summary>
    /// mov_read_udta_string's switch, in the C's own order and with its own keys.
    /// </summary>
    /// <remarks>
    /// DIVERGENCE, and a forced one: C# cannot use a computed value as a <c>case</c> label, so a
    /// hundred <c>case MKTAG(...)</c> arms cannot be written without a hundred named constants.
    /// A dictionary keyed by the same integer preserves the content and the order one for one and
    /// is built once. Nothing else about the function changes.
    /// </remarks>
    private static readonly Dictionary<uint, UdtaEntry> UdtaTable = BuildUdtaTable();

    private static Dictionary<uint, UdtaEntry> BuildUdtaTable()
    {
        var t = new Dictionary<uint, UdtaEntry>();

        void Text(int a, int b, int c, int d, string key) =>
            t[MkTag(a, b, c, d)] = new UdtaEntry(key, ParseKind.Text, false);
        void Raw(int a, int b, int c, int d, string key) =>
            t[MkTag(a, b, c, d)] = new UdtaEntry(key, ParseKind.Text, true);
        void Parsed(int a, int b, int c, int d, string key, ParseKind parse) =>
            t[MkTag(a, b, c, d)] = new UdtaEntry(key, parse, false);

        Raw('@', 'P', 'R', 'M', "premiere_version");
        Raw('@', 'P', 'R', 'Q', "quicktime_version");
        // XMP_ is gated on export_xmp in the C, which is an option we do not expose, so it is
        // absent here rather than silently always-on.
        Text('a', 'A', 'R', 'T', "album_artist");
        Parsed('a', 'k', 'I', 'D', "account_type", ParseKind.Int8NoPadding);
        Text('a', 'p', 'I', 'D', "account_id");
        Text('c', 'a', 't', 'g', "category");
        Parsed('c', 'p', 'i', 'l', "compilation", ParseKind.Int8NoPadding);
        Text('c', 'p', 'r', 't', "copyright");
        Text('d', 'e', 's', 'c', "description");
        Parsed('d', 'i', 's', 'k', "disc", ParseKind.TrackOrDiscNumber);
        Parsed('e', 'g', 'i', 'd', "episode_uid", ParseKind.Int8NoPadding);
        Raw('F', 'I', 'R', 'M', "firmware");
        Parsed('g', 'n', 'r', 'e', "genre", ParseKind.Gnre);
        Parsed('h', 'd', 'v', 'd', "hd_video", ParseKind.Int8NoPadding);
        Parsed('H', 'M', 'M', 'T', "hmmt", ParseKind.Unported);
        Text('k', 'e', 'y', 'w', "keywords");
        Text('l', 'd', 'e', 's', "synopsis");
        Parsed('l', 'o', 'c', 'i', "location", ParseKind.Loci);
        Text('m', 'a', 'n', 'u', "make");
        Text('m', 'o', 'd', 'l', "model");
        Text('n', 'a', 'm', 'e', "name");
        Parsed('p', 'c', 's', 't', "podcast", ParseKind.Int8NoPadding);
        Parsed('p', 'g', 'a', 'p', "gapless_playback", ParseKind.Int8NoPadding);
        Text('p', 'u', 'r', 'd', "purchase_date");
        Parsed('r', 't', 'n', 'g', "rating", ParseKind.Int8NoPadding);
        Text('s', 'o', 'a', 'a', "sort_album_artist");
        Text('s', 'o', 'a', 'l', "sort_album");
        Text('s', 'o', 'a', 'r', "sort_artist");
        Text('s', 'o', 'c', 'o', "sort_composer");
        Text('s', 'o', 'n', 'm', "sort_name");
        Text('s', 'o', 's', 'n', "sort_show");
        Parsed('s', 't', 'i', 'k', "media_type", ParseKind.Int8NoPadding);
        Parsed('t', 'r', 'k', 'n', "track", ParseKind.TrackOrDiscNumber);
        Text('t', 'v', 'e', 'n', "episode_id");
        Parsed('t', 'v', 'e', 's', "episode_sort", ParseKind.Int8BypassPadding);
        Text('t', 'v', 'n', 'n', "network");
        Text('t', 'v', 's', 'h', "show");
        Parsed('t', 'v', 's', 'n', "season_number", ParseKind.Int8BypassPadding);

        // The copyright-sign family. These are the ones the earlier parser could never match, and
        // they are most of what a music or audiobook file actually carries.
        Text(0xa9, 'A', 'R', 'T', "artist");
        Text(0xa9, 'P', 'R', 'D', "producer");
        Text(0xa9, 'a', 'l', 'b', "album");
        Text(0xa9, 'a', 'u', 't', "artist");
        Text(0xa9, 'c', 'h', 'p', "chapter");
        Text(0xa9, 'c', 'm', 't', "comment");
        Text(0xa9, 'c', 'o', 'm', "composer");
        Text(0xa9, 'c', 'p', 'y', "copyright");
        Text(0xa9, 'd', 'a', 'y', "date");
        Text(0xa9, 'd', 'i', 'r', "director");
        Text(0xa9, 'd', 'i', 's', "disclaimer");
        Text(0xa9, 'e', 'd', '1', "edit_date");
        Text(0xa9, 'e', 'n', 'c', "encoder");
        Text(0xa9, 'f', 'm', 't', "original_format");
        Text(0xa9, 'g', 'e', 'n', "genre");
        Text(0xa9, 'g', 'r', 'p', "grouping");
        Text(0xa9, 'h', 's', 't', "host_computer");
        Text(0xa9, 'i', 'n', 'f', "comment");
        Text(0xa9, 'l', 'y', 'r', "lyrics");
        Text(0xa9, 'm', 'a', 'k', "make");
        Text(0xa9, 'm', 'o', 'd', "model");
        Text(0xa9, 'n', 'a', 'm', "title");
        Text(0xa9, 'o', 'p', 'e', "original_artist");
        Text(0xa9, 'p', 'r', 'd', "producer");
        Text(0xa9, 'p', 'r', 'f', "performers");
        Text(0xa9, 'r', 'e', 'q', "playback_requirements");
        Text(0xa9, 's', 'r', 'c', "original_source");
        Text(0xa9, 's', 't', '3', "subtitle");
        Text(0xa9, 's', 'w', 'r', "encoder");
        Text(0xa9, 't', 'o', 'o', "encoder");
        Text(0xa9, 't', 'r', 'k', "track");
        Text(0xa9, 'u', 'r', 'l', "URL");
        Text(0xa9, 'w', 'r', 'n', "warning");
        Text(0xa9, 'w', 'r', 't', "composer");
        Text(0xa9, 'x', 'y', 'z', "location");

        return t;
    }

    private static readonly uint TagData = MkTag('d', 'a', 't', 'a');
    private static readonly uint TagCovr = MkTag('c', 'o', 'v', 'r');
    private static readonly uint TagMean = MkTag('m', 'e', 'a', 'n');
    private static readonly uint TagName = MkTag('n', 'a', 'm', 'e');
    private static readonly uint TagMdta = MkTag('m', 'd', 't', 'a');
    private static readonly uint TagHdlr = MkTag('h', 'd', 'l', 'r');
    private static readonly uint TagMoov = MkTag('m', 'o', 'o', 'v');
    private static readonly uint TagUdta = MkTag('u', 'd', 't', 'a');
    private static readonly uint TagMeta = MkTag('m', 'e', 't', 'a');
    private static readonly uint TagIlst = MkTag('i', 'l', 's', 't');
    private static readonly uint TagKeys = MkTag('k', 'e', 'y', 's');
    private static readonly uint TagTrak = MkTag('t', 'r', 'a', 'k');
    private static readonly uint TagMdia = MkTag('m', 'd', 'i', 'a');
    private static readonly uint TagCustom = MkTag('-', '-', '-', '-');
    private static readonly uint TagMdir = MkTag('m', 'd', 'i', 'r');

    // Neither of these is in mov.c. See MovTags.Ratings for why they are read anyway, and why
    // what they produce is kept out of the tag dictionary.
    private static readonly uint TagRate = MkTag('r', 'a', 't', 'e');
    private static readonly uint TagXtra = MkTag('X', 't', 'r', 'a');
    private static readonly uint TagTmpo = MkTag('t', 'm', 'p', 'o');

    // =============================================================================================
    // The reader, mirroring the avio calls the C uses
    // =============================================================================================

    private sealed class MovIo(Stream stream)
    {
        private readonly byte[] scratch = new byte[8];

        public long Tell => stream.Position;
        public long Length => stream.Length;
        public bool Eof => stream.Position >= stream.Length;

        public void Seek(long position) => stream.Position = position;
        public void Skip(long count) => stream.Position += count;

        public int R8()
        {
            int b = stream.ReadByte();
            return b < 0 ? 0 : b;
        }

        public uint Rb16() => (uint)((R8() << 8) | R8());
        public uint Rb24() => (uint)((R8() << 16) | (R8() << 8) | R8());

        public uint Rb32()
        {
            Fill(4);
            return BinaryPrimitives.ReadUInt32BigEndian(scratch);
        }

        public uint Rl32()
        {
            Fill(4);
            return BinaryPrimitives.ReadUInt32LittleEndian(scratch);
        }

        public ulong Rb64()
        {
            Fill(8);
            return BinaryPrimitives.ReadUInt64BigEndian(scratch);
        }

        public byte[] ReadBytes(int count)
        {
            byte[] buffer = new byte[count];
            int read = 0;
            while (read < count)
            {
                int got = stream.Read(buffer, read, count - read);
                if (got <= 0) break;
                read += got;
            }
            return read == count ? buffer : buffer[..read];
        }

        private void Fill(int count)
        {
            Array.Clear(scratch, 0, count);
            int read = 0;
            while (read < count)
            {
                int got = stream.Read(scratch, read, count - read);
                if (got <= 0) break;
                read += got;
            }
        }
    }

    private readonly record struct MovAtom(uint Type, long Size);

    private sealed class MovContext
    {
        public MovTags Result { get; set; } = new();
        public bool ItunesMetadata;
        public bool FoundHdlrMdta;
        public string?[]? MetaKeys;
        public int MetaKeysCount;
    }

    // =============================================================================================
    // Entry point
    // =============================================================================================

    /// <summary>
    /// Reads the tags from an MP4-family file. Returns false when the stream is not one, which is
    /// a different outcome from "is one and carries no tags" - the caller needs to tell those
    /// apart, because the second is a fact about the file and the first is a wrong guess about it.
    /// </summary>
    public static bool TryRead(Stream stream, out MovTags tags)
    {
        tags = new MovTags();

        if (!stream.CanSeek)
            return false;

        var pb = new MovIo(stream);
        var c = new MovContext();
        bool sawMoov = false;

        pb.Seek(0);

        // The top level, walked explicitly: `moov` is the only box with metadata in it, and it can
        // sit after `mdat`, which for an audiobook means gigabytes further on.
        while (!pb.Eof && pb.Tell + 8 <= pb.Length)
        {
            long atomStart = pb.Tell;
            long size = pb.Rb32();
            uint type = pb.Rl32();
            long headerSize = 8;

            if (size == 1)
            {
                size = (long)pb.Rb64();
                headerSize = 16;
            }
            else if (size == 0)
            {
                size = pb.Length - atomStart;
            }

            if (size < headerSize || atomStart + size > pb.Length)
                break;

            if (type == TagMoov)
            {
                sawMoov = true;
                MovReadDefault(pb, new MovAtom(type, size - headerSize), c);
            }

            pb.Seek(atomStart + size);
        }

        if (!sawMoov)
            return false;

        tags = c.Result;
        return true;
    }

    /// <summary>
    /// The entries of an <c>ilst</c>, each with what the reader makes of it alone.
    /// </summary>
    /// <param name="stream">The file.</param>
    /// <param name="meta">
    /// The atoms beside the <c>ilst</c>, which are needed because a QuickTime file's entries are
    /// numbered and only the <c>keys</c> atom says what the numbers mean.
    /// </param>
    /// <param name="ilst">The <c>ilst</c> itself.</param>
    internal static List<IlstEntry> ReadIlstEntries(Stream stream, List<MovAtomSpan> meta,
                                                    MovAtomSpan ilst)
    {
        var pb = new MovIo(stream);
        var c = new MovContext();

        foreach (MovAtomSpan atom in meta)
        {
            if (atom.Type is "hdlr" or "keys")
            {
                pb.Seek(atom.Offset);
                MovReadDefault(pb, new MovAtom(TagMeta, atom.Length), c);
            }
        }

        c.ItunesMetadata = true;
        var entries = new List<IlstEntry>();

        foreach (MovAtomSpan atom in MovTagWriter.ReadAtoms(stream, ilst.PayloadOffset, ilst.End))
        {
            c.Result = new MovTags();
            pb.Seek(atom.Offset);

            if (atom.Type != "covr")
                MovReadDefault(pb, new MovAtom(TagIlst, atom.Length), c);

            pb.Seek(atom.Offset);
            entries.Add(new IlstEntry(atom.Type, pb.ReadBytes((int)atom.Length), c.Result));
        }

        return entries;
    }

    /// <summary>
    /// mov_read_default, narrowed to the metadata subtree.
    /// </summary>
    /// <remarks>
    /// DIVERGENCE, recorded in the port checklist: the C's version is table-driven over every atom
    /// the demuxer understands, and this is the metadata half of that file rather than the
    /// demuxer. The container set is explicit - rather than "recurse into anything unrecognised" -
    /// so an atom whose payload happens to look like a run of atoms cannot be walked into. The
    /// extended 64-bit size, the size-zero "to the end" form and the eight-byte minimum are
    /// translated as they stand, because those are what keep a walk aligned.
    /// </remarks>
    private static void MovReadDefault(MovIo pb, MovAtom atom, MovContext c)
    {
        long end = pb.Tell + atom.Size;

        while (pb.Tell + 8 <= end && !pb.Eof)
        {
            long atomStart = pb.Tell;
            long size = pb.Rb32();
            uint type = pb.Rl32();
            long headerSize = 8;

            if (size == 1)
            {
                size = (long)pb.Rb64();
                headerSize = 16;
            }
            else if (size == 0)
            {
                size = end - atomStart;
            }

            if (size < headerSize || atomStart + size > end)
                break;

            long payload = size - headerSize;

            if (type == TagMeta)
            {
                MovReadMeta(pb, new MovAtom(type, payload), c);
            }
            else if (type == TagIlst)
            {
                MovReadIlst(pb, new MovAtom(type, payload), c);
            }
            else if (type == TagKeys)
            {
                MovReadKeys(pb, new MovAtom(type, payload), c);
            }
            else if (type == TagHdlr)
            {
                MovReadHdlr(pb, new MovAtom(type, payload), c);
            }
            else if (type == TagUdta || type == TagTrak || type == TagMdia)
            {
                MovReadDefault(pb, new MovAtom(type, payload), c);
            }
            else if (type == TagCustom)
            {
                MovReadCustom(pb, new MovAtom(type, payload), c);
            }
            else if (type == TagRate && c.ItunesMetadata)
            {
                // Gated on the iTunes flag so this can only fire inside `ilst`. `rate` is also a
                // legal field elsewhere in an MP4 with an entirely different meaning - a playback
                // or data rate - and reading one of those as a star rating would invent a rating
                // out of a speed.
                MovReadRate(pb, new MovAtom(type, payload), c);
            }
            else if (type == TagTmpo && c.ItunesMetadata)
            {
                MovReadTmpo(pb, new MovAtom(type, payload), c);
            }
            else if (type == TagXtra)
            {
                MovReadXtra(pb, new MovAtom(type, payload), c);
            }
            else if (c.ItunesMetadata || UdtaTable.ContainsKey(type))
            {
                // Inside `ilst` every child is a tag, whether or not the table names it - an
                // unnamed one may still be resolvable through the `keys` table.
                MovReadUdtaString(pb, new MovAtom(type, payload), c);
            }

            pb.Seek(atomStart + size);
        }
    }

    /// <summary>
    /// mov_read_meta. Scans forward for `hdlr` and then rewinds eight bytes before recursing.
    /// </summary>
    /// <remarks>
    /// The rewind is the point of the function, not an optimisation: `meta` is a full box in some
    /// files and a plain container in others, so its payload may or may not open with a
    /// version-and-flags word. Finding `hdlr` locates the first real child whatever the case, and
    /// stepping back over its own size and type hands the walker a correctly aligned start. A
    /// reader that assumes either layout gets every child of half the files in the world wrong.
    /// </remarks>
    private static void MovReadMeta(MovIo pb, MovAtom atom, MovContext c)
    {
        long size = atom.Size;

        while (size > 8)
        {
            if (pb.Eof) return;

            uint tag = pb.Rl32();
            size -= 4;

            if (tag == TagHdlr)
            {
                pb.Seek(pb.Tell - 8);
                MovReadDefault(pb, new MovAtom(atom.Type, size + 8), c);
                return;
            }
        }
    }

    /// <summary>
    /// The handler box. Only one thing matters here for metadata: whether the handler is `mdir`,
    /// which says the tags are iTunes-shaped, or `mdta`, which says their names come out of the
    /// `keys` table rather than from the atom types.
    /// </summary>
    private static void MovReadHdlr(MovIo pb, MovAtom atom, MovContext c)
    {
        if (atom.Size < 12) return;

        pb.Skip(4);                 // version and flags
        pb.Rl32();                  // component type
        uint subtype = pb.Rl32();   // component subtype

        if (subtype == TagMdta)
            c.FoundHdlrMdta = true;
    }

    /// <summary>mov_read_ilst: set itunes_metadata for the subtree, then clear it.</summary>
    private static void MovReadIlst(MovIo pb, MovAtom atom, MovContext c)
    {
        c.ItunesMetadata = true;
        MovReadDefault(pb, atom, c);
        c.ItunesMetadata = false;
    }

    /// <summary>
    /// mov_read_keys: the `mdta` key table, which names the tags that `ilst` then refers to by
    /// index.
    /// </summary>
    /// <remarks>
    /// The array holds count+1 entries and the keys are one-based, because index zero is the
    /// "no key" value rather than the first key. Translated as such: an off-by-one here renames
    /// every tag in the file to its neighbour, which is the kind of wrongness that still looks
    /// like data.
    /// </remarks>
    private static void MovReadKeys(MovIo pb, MovAtom atom, MovContext c)
    {
        if (atom.Size < 8) return;

        long size = atom.Size;
        pb.Skip(4);
        uint count = pb.Rb32();
        size -= 8;

        if (count >= int.MaxValue / 8)
            return;

        c.MetaKeysCount = (int)count + 1;
        c.MetaKeys = new string?[c.MetaKeysCount];

        for (uint i = 1; i <= count; i++)
        {
            long keySize = pb.Rb32();
            uint type = pb.Rl32();

            if (keySize < 8 || keySize > size)
                return;

            size -= keySize;
            keySize -= 8;

            if (type != TagMdta)
            {
                pb.Skip(keySize);
                continue;
            }

            byte[] bytes = pb.ReadBytes((int)keySize);
            c.MetaKeys[i] = Encoding.UTF8.GetString(bytes);
        }
    }

    /// <summary>
    /// mov_read_udta_string. The function this whole stage turns on.
    /// </summary>
    /// <remarks>
    /// The C reaches its two retry paths with a <c>goto</c>; here that is the <c>for</c> loop,
    /// which is the restructuring this project's translation patterns allow. There are exactly two
    /// reasons to go round again: a QuickTime string whose declared length does not fit the atom,
    /// which is re-read raw, and a second `data` atom after cover art.
    /// </remarks>
    private static void MovReadUdtaString(MovIo pb, MovAtom atom, MovContext c)
    {
        string? key = null;
        var parse = ParseKind.Text;
        bool raw = false;

        if (UdtaTable.TryGetValue(atom.Type, out UdtaEntry entry))
        {
            key = entry.Key;
            parse = entry.Parse;
            raw = entry.Raw;
        }

        // Both of these `return` in the C's switch rather than falling through to the string
        // handling below, because neither produces a plain string.
        if (parse == ParseKind.Loci)
        {
            MovMetadataLoci(c, pb, atom.Size);
            return;
        }

        if (parse == ParseKind.Unported)
            return;

        long atomSize = atom.Size;
        uint dataType = 0;
        ushort langcode = 0;
        string language = "";
        long strSize;

        for (int attempt = 0; ; attempt++)
        {
            if (c.ItunesMetadata && atomSize > 8)
            {
                long dataSize = pb.Rb32();
                uint tag = pb.Rl32();

                if (tag != TagData || dataSize > atomSize || dataSize < 16)
                    return;

                dataType = pb.Rb32();
                pb.Rb32();                  // unknown
                strSize = dataSize - 16;
                atomSize -= 16;

                if (key is null && c.FoundHdlrMdta && c.MetaKeys is not null)
                {
                    // The atom type IS the index here, and it was read little-endian while the
                    // number is big-endian - so the C byte-swaps it back rather than re-reading.
                    uint index = BinaryPrimitives.ReverseEndianness(atom.Type);
                    if (index < (uint)c.MetaKeysCount && index > 0)
                        key = c.MetaKeys[index];
                }

                if (atom.Type == TagCovr ||
                    string.Equals(key, "com.apple.quicktime.artwork", StringComparison.Ordinal))
                {
                    MovReadCovr(pb, (int)dataType, (int)strSize, c);
                    atomSize -= strSize;
                    if (atomSize > 8)
                        continue;
                    return;
                }
            }
            else if (atomSize > 4 && key is not null && !c.ItunesMetadata && !raw)
            {
                strSize = pb.Rb16();        // string length

                if (strSize > atomSize)
                {
                    // The length is not a length. ffmpeg re-reads the whole payload as raw bytes
                    // rather than giving up, because this layout is common enough in old files to
                    // be worth a second attempt - and one attempt only, which the flag enforces.
                    raw = true;
                    pb.Seek(pb.Tell - 2);
                    continue;
                }

                langcode = (ushort)pb.Rb16();
                MovLangToIso639(langcode, out language);
                atomSize -= 4;
            }
            else
            {
                strSize = atomSize;
            }

            break;
        }

        if (key is null)
            return;
        if (atomSize < 0 || strSize >= int.MaxValue / 2)
            return;

        if (parse != ParseKind.Text)
        {
            switch (parse)
            {
                case ParseKind.TrackOrDiscNumber:
                    MovMetadataTrackOrDiscNumber(pb, (int)strSize, key, c);
                    break;
                case ParseKind.Int8BypassPadding:
                    MovMetadataInt8BypassPadding(pb, key, c);
                    break;
                case ParseKind.Int8NoPadding:
                    MovMetadataInt8NoPadding(pb, key, c);
                    break;
                case ParseKind.Gnre:
                    MovMetadataGnre(pb, key, c);
                    break;
                default:
                    // Unknown input fails loudly. Reaching here means a table entry names a parse
                    // kind that this switch does not handle, which is a mistake in this file.
                    throw new InvalidOperationException(
                        $"MovMetadata: no parser for kind {parse} on atom key '{key}'.");
            }
            return;
        }

        string? value;

        if (!raw && (dataType == 3 || (dataType == 0 && (langcode < 0x400 || langcode == 0x7fff))))
        {
            // Mac OS Roman, not UTF-8. A QuickTime-era file with no data type and a classic
            // language code is Mac-encoded, and reading it as UTF-8 turns every accented
            // character into a replacement character.
            value = MovReadMacString(pb, (int)strSize);
        }
        else if (dataType == 21)
        {
            // Big-endian signed integer, one to four bytes, and the width is the only thing that
            // says which. The sign extension is explicit for the same reason it is in the C.
            int val = strSize switch
            {
                1 => (sbyte)pb.R8(),
                2 => (short)pb.Rb16(),
                3 => ((int)(pb.Rb24() << 8)) >> 8,
                4 => (int)pb.Rb32(),
                _ => 0,
            };
            value = val.ToString(CultureInfo.InvariantCulture);
        }
        else if (dataType == 22)
        {
            uint val = strSize switch
            {
                1 => (uint)pb.R8(),
                2 => pb.Rb16(),
                3 => pb.Rb24(),
                4 => pb.Rb32(),
                _ => 0,
            };
            value = val.ToString(CultureInfo.InvariantCulture);
        }
        else if (dataType == 23 && strSize >= 4)
        {
            float val = BitConverter.UInt32BitsToSingle(pb.Rb32());

            // "%f" in C is six decimal places, always. ToString("F6") is the same thing, and the
            // difference matters because this value is compared against what ffmpeg printed.
            value = val.ToString("F6", CultureInfo.InvariantCulture);
        }
        else if (dataType > 1 && dataType != 4)
        {
            // Type 1 is UTF-8 and type 4 is "UTF-8 sort". Anything else here - UTF-16, a picture,
            // something unknown - is NOT returned as text, which is ffmpeg's decision and so is
            // ours: handing back the bytes of a UTF-16 string as though they were UTF-8 produces
            // a value that looks like data and is not.
            return;
        }
        else
        {
            byte[] bytes = pb.ReadBytes((int)strSize);

            // Trailing NULs are part of the stored field, not part of the value.
            int length = bytes.Length;
            while (length > 0 && bytes[length - 1] == 0) length--;

            value = Encoding.UTF8.GetString(bytes, 0, length);
        }

        if (value is null)
            return;

        SetTag(c, key, value);

        if (language.Length > 0 && language != "und")
            SetTag(c, $"{key}-{language}", value);
    }

    /// <summary>
    /// av_dict_set with the default flags: the FIRST value for a key wins, which matters because
    /// several atom types map to the same key - three different atoms all mean "encoder".
    /// </summary>
    private static void SetTag(MovContext c, string key, string value) =>
        c.Result.Tags.TryAdd(key, value);

    /// <summary>
    /// mov_metadata_track_or_disc_number. Two bytes of padding, the number, then the total if the
    /// field is long enough to hold one.
    /// </summary>
    /// <remarks>
    /// The total is the part a reader loses by accident. "5" and "5/12" are different values and
    /// a library that shows "track 5" where the file says "5 of 12" has thrown away the only thing
    /// that makes a disc orderable.
    /// </remarks>
    private static void MovMetadataTrackOrDiscNumber(MovIo pb, int len, string key, MovContext c)
    {
        pb.Rb16();                          // unknown
        short current = (short)pb.Rb16();
        short total = 0;
        if (len >= 6)
            total = (short)pb.Rb16();

        SetTag(c, key, total == 0
            ? current.ToString(CultureInfo.InvariantCulture)
            : $"{current}/{total}");
    }

    /// <summary>mov_metadata_int8_bypass_padding: three padding bytes, then the value.</summary>
    private static void MovMetadataInt8BypassPadding(MovIo pb, string key, MovContext c)
    {
        pb.R8();
        pb.R8();
        pb.R8();
        SetTag(c, key, pb.R8().ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>mov_metadata_int8_no_padding: the value, with no padding.</summary>
    private static void MovMetadataInt8NoPadding(MovIo pb, string key, MovContext c) =>
        SetTag(c, key, pb.R8().ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// mov_metadata_gnre: the numeric genre, resolved through ID3v1's table.
    /// </summary>
    /// <remarks>
    /// The number is one-based, so it indexes the table at genre-1, and a number outside the table
    /// is dropped rather than clamped - clamping would file the track under whatever genre happens
    /// to sit at the end of the list.
    /// </remarks>
    private static void MovMetadataGnre(MovIo pb, string key, MovContext c)
    {
        pb.R8();                            // unknown
        short genre = (short)pb.R8();

        if (genre < 1 || genre > Id3v1.GenreMax)
            return;

        string? name = Id3v1.Genre(genre - 1);
        if (name is not null)
            SetTag(c, key, name);
    }

    /// <summary>
    /// The upper half of Mac OS Roman. mac_to_unicode, unchanged.
    /// </summary>
    private static ReadOnlySpan<char> MacToUnicode =>
    [
        'Ä', 'Å', 'Ç', 'É', 'Ñ', 'Ö', 'Ü', 'á',
        'à', 'â', 'ä', 'ã', 'å', 'ç', 'é', 'è',
        'ê', 'ë', 'í', 'ì', 'î', 'ï', 'ñ', 'ó',
        'ò', 'ô', 'ö', 'õ', 'ú', 'ù', 'û', 'ü',
        '†', '°', '¢', '£', '§', '•', '¶', 'ß',
        '®', '©', '™', '´', '¨', '≠', 'Æ', 'Ø',
        '∞', '±', '≤', '≥', '¥', 'µ', '∂', '∑',
        '∏', 'π', '∫', 'ª', 'º', 'Ω', 'æ', 'ø',
        '¿', '¡', '¬', '√', 'ƒ', '≈', '∆', '«',
        '»', '…', ' ', 'À', 'Ã', 'Õ', 'Œ', 'œ',
        '–', '—', '“', '”', '‘', '’', '÷', '◊',
        'ÿ', 'Ÿ', '⁄', '€', '‹', '›', 'ﬁ', 'ﬂ',
        '‡', '·', '‚', '„', '‰', 'Â', 'Ê', 'Á',
        'Ë', 'È', 'Í', 'Î', 'Ï', 'Ì', 'Ó', 'Ô',
        '', 'Ò', 'Ú', 'Û', 'Ù', 'ı', 'ˆ', '˜',
        '¯', '˘', '˙', '˚', '¸', '˝', '˛', 'ˇ',
    ];

    /// <summary>
    /// mov_read_mac_string. Bytes below 0x80 pass through; the rest index the table above.
    /// </summary>
    private static string MovReadMacString(MovIo pb, int len)
    {
        var builder = new StringBuilder(len);

        for (int i = 0; i < len; i++)
        {
            int ch = pb.R8();
            if (ch < 0x80)
            {
                if (ch != 0) builder.Append((char)ch);
            }
            else
            {
                builder.Append(MacToUnicode[ch - 0x80]);
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// mov_read_covr. The declared type is a hint and the bytes are the truth.
    /// </summary>
    /// <remarks>
    /// ffmpeg takes 0xd as JPEG, 0xe as PNG and 0x1b as BMP, and then - for anything but BMP -
    /// overrides that from the PNG signature, because files get the field wrong. Kept, including
    /// the order: trust the declaration enough to reject an unknown one, then believe the bytes.
    /// </remarks>
    private static void MovReadCovr(MovIo pb, int type, int len, MovContext c)
    {
        string? mime = type switch
        {
            0xd => "image/jpeg",
            0xe => "image/png",
            0x1b => "image/bmp",
            _ => null,
        };

        if (mime is null || len <= 0)
        {
            pb.Skip(len);
            return;
        }

        byte[] picture = pb.ReadBytes(len);

        if (picture.Length >= 8 && mime != "image/bmp")
        {
            mime = BinaryPrimitives.ReadUInt64BigEndian(picture) == 0x89504e470d0a1a0aUL
                ? "image/png"
                : "image/jpeg";
        }

        // EVERY picture is summarised, where only the FIRST one's bytes are kept below - an
        // audiobook with a cover and a back cover reports two summaries and one AttachedPicture.
        // The MIME recorded is the one the BYTES say, not the one the atom declared, since the
        // sniff above has already corrected a `covr` whose declared type disagrees with its
        // signature.
        c.Result.PictureSummaries.Add(new PictureSummary(
            PictureType.Other, mime, Description: null, picture.Length));

        // The first picture wins, which is av_dict_set's behaviour for everything else here.
        c.Result.AttachedPicture ??= picture;
        c.Result.AttachedPictureMimeType ??= mime;

        // And the whole picture, for a writer rather than a player. See MovTags.Pictures: every
        // one of them, with the MIME the BYTES say rather than the one the atom declared, so a
        // `covr` that calls a PNG a JPEG is carried as the PNG it is.
        c.Result.Pictures.Add(new EmbeddedPicture
        {
            Type = PictureType.Other,
            MimeType = mime,
            Description = null,
            Data = picture,
        });
    }

    /// <summary>
    /// mov_read_custom: the `----` freeform atoms, where MusicBrainz ids and iTunSMPB live.
    /// </summary>
    /// <remarks>
    /// `mean`, `name` and `data` may arrive in any order and there are at most three of them, so
    /// the C reads exactly three times and assigns by tag. A second occurrence of the same one
    /// stops the loop rather than overwriting. `cdec` is dropped deliberately.
    /// </remarks>
    private static void MovReadCustom(MovIo pb, MovAtom atom, MovContext c)
    {
        long end = pb.Tell + atom.Size;
        string? mean = null, key = null, val = null;

        for (int i = 0; i < 3; i++)
        {
            if (end - pb.Tell <= 12)
                break;

            long len = pb.Rb32();
            uint tag = pb.Rl32();
            pb.Skip(4);                     // flags

            if (len < 12 || len - 12 > end - pb.Tell)
                break;
            len -= 12;

            int slot;
            if (tag == TagMean) slot = 0;
            else if (tag == TagName) slot = 1;
            else if (tag == TagData && len > 4)
            {
                pb.Skip(4);
                len -= 4;
                slot = 2;
            }
            else break;

            if (slot == 0 && mean is not null) break;
            if (slot == 1 && key is not null) break;
            if (slot == 2 && val is not null) break;

            byte[] bytes = pb.ReadBytes((int)len);
            int length = bytes.Length;
            while (length > 0 && bytes[length - 1] == 0) length--;
            string text = Encoding.UTF8.GetString(bytes, 0, length);

            if (slot == 0) mean = text;
            else if (slot == 1) key = text;
            else val = text;
        }

        if (mean is not null && key is not null && val is not null &&
            !string.Equals(key, "cdec", StringComparison.Ordinal))
        {
            SetTag(c, key, val);
        }

        pb.Seek(end);
    }

    // =============================================================================================
    // THE TWO ATOMS LIBAVFORMAT HAS NO CODE FOR
    //
    // Everything above this line is a translation of mov.c. These two are not, because there is
    // nothing in mov.c to translate: libavformat carries no handler for `rate` and none for
    // `Xtra`, so a rating stored in either is invisible to ffmpeg and ffprobe. That has two
    // consequences worth stating before the code.
    //
    // FFPROBE IS NOT AN ORACLE HERE. It is one for every other field this file reads, and that is
    // the usual reason to trust this parser. For these two the reference cannot read the bytes at
    // all, so a gate that compares against it would compare nothing against nothing and pass. The
    // ratings these produce are therefore kept out of the tag dictionary - see MovTags.Ratings -
    // and gated against hand-built atoms whose contents are fixed by construction, plus the real
    // corpus files that carry them.
    //
    // `Xtra` IS TRANSLATED FROM ExifTool AND THEN CHECKED AGAINST WINDOWS ITSELF.
    // The atom is undocumented by Microsoft, so ReadXtraValue and the entry walker in ExifTool's
    // lib/Image/ExifTool/Microsoft.pm are what the parser below follows - they are the only
    // reference implementation of it. The entry framing can be read straight off a real file and
    // is big-endian like the rest of an MP4. The byte order of the value PAYLOAD cannot: the one
    // file in this corpus that carries a rating carries a zero, which reads the same either way.
    //
    // ExifTool states the answer in a comment beside the switch that does it - "all dumb
    // Microsoft values are little-endian inside a big-endian-format file" - and that is a
    // citation rather than a measurement, so it was measured. Windows invented this atom and
    // Windows can be asked: an `Xtra` entry hand-built into a generated MP4 and handed to the
    // shell's own Rating property reads back
    //
    //     VARTYPE 19, 8 bytes, little-endian, 1 / 75 / 99  ->  1 Star / 4 Stars / 5 Stars
    //     VARTYPE 19, 8 bytes, BIG-endian, 75              ->  Unrated
    //     VARTYPE  3, 4 bytes, little-endian, 75           ->  Unrated
    //
    // which settles the byte order, and settles it falsifiably: the wrong order is not merely
    // undocumented, it is visibly wrong to the program that wrote the format. The third row is
    // the surprise and it matters for the corpus - see MovReadXtra.
    // =============================================================================================

    /// <summary>
    /// The `rate` atom inside `ilst`: the native MP4 star rating, as MusicBee writes it.
    /// </summary>
    /// <remarks>
    /// Published as an integer from 0 to 100, and that is how the convention is described, but it
    /// is NOT what the corpus holds. All seven MP4s here that carry `rate` carry it as UTF-8 text
    /// reading "-1", and all seven were written by the same FAAC 1.26.1 toolchain in 2007 - which
    /// makes those seven an encoder's template rather than evidence of a player storing stars.
    /// Both encodings are read, because a corpus proves existence and never limits, and the value
    /// is handed on as the file states it: "-1" means unrated and converting it to a star count
    /// here would require this parser to decide what the scale is.
    /// </remarks>
    private static void MovReadRate(MovIo pb, MovAtom atom, MovContext c)
    {
        long end = pb.Tell + atom.Size;
        string? raw = ReadDataChildAsText(pb, atom);

        if (!string.IsNullOrEmpty(raw))
            c.Result.Ratings.Add(new TrackRating(RatingMechanism.Mp4Rate, raw));

        pb.Seek(end);
    }

    /// <summary>
    /// The `tmpo` atom inside `ilst`: beats per minute, which ffmpeg writes and cannot read.
    /// </summary>
    /// <remarks>
    /// movenc.c's mov_write_tmpo_tag writes a 16-bit big-endian integer in a `data` atom of type
    /// 21, from a metadata key spelled `tmpo`; mov.c's read table has no entry, so ffprobe
    /// reports nothing for a file ffmpeg itself produced. That asymmetry is what makes this the
    /// best-gated of the three unreadable atoms - `ffmpeg -metadata tmpo=120` builds a fixture
    /// whose bytes are the reference's own, so the test is not checking this project's writer
    /// against this project's reader.
    ///
    /// A value that is not an integer is dropped rather than carried as text: unlike `rate`,
    /// where "-1" is a meaningful statement in the convention, a tempo is a number and nothing
    /// else, and <see cref="MediaMetadata.Bpm"/> is typed accordingly.
    /// </remarks>
    private static void MovReadTmpo(MovIo pb, MovAtom atom, MovContext c)
    {
        long end = pb.Tell + atom.Size;
        string? raw = ReadDataChildAsText(pb, atom);

        if (raw is not null
            && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int beats))
        {
            c.Result.Bpm ??= beats;
        }

        pb.Seek(end);
    }

    /// <summary>
    /// The `data` child of an iTunes-style atom, rendered as text, or null if there is not one.
    /// </summary>
    /// <remarks>
    /// ONE READER FOR BOTH ATOMS THIS FILE ADDS, because the alternative is the same fifteen
    /// lines of header checks twice and two chances to get the bounds different. The header is
    /// the one mov_read_udta_string reads for an iTunes atom: a size, the `data` tag, a 32-bit
    /// type and a 32-bit locale, sixteen bytes in all. The integer branches mirror that
    /// function's, sign extension included, so an atom read here and an atom read there cannot
    /// disagree about what type 21 at three bytes means.
    ///
    /// The stream is left wherever reading stopped; both callers seek to the atom's end
    /// afterwards, which is what keeps the walk aligned whichever branch was taken.
    /// </remarks>
    private static string? ReadDataChildAsText(MovIo pb, MovAtom atom)
    {
        long end = pb.Tell + atom.Size;

        if (end - pb.Tell < 16)
            return null;

        long dataSize = pb.Rb32();
        uint tag = pb.Rl32();

        if (tag != TagData || dataSize < 16 || dataSize > atom.Size)
            return null;

        uint dataType = pb.Rb32();
        pb.Rb32();                          // locale
        long payload = dataSize - 16;

        if (payload <= 0 || payload > end - pb.Tell)
            return null;

        return dataType switch
        {
            // Type 1 is UTF-8 and type 0 is "implicit", which for this atom means the same bytes.
            0 or 1 => DecodeUtf8Trimmed(pb.ReadBytes((int)payload)),

            // Signed big-endian, one to four bytes, sign-extended by width exactly as the
            // integer branch of mov_read_udta_string does it. A negative value is kept: -1 is
            // what "unrated" looks like to `rate`, and clamping it to zero would turn "no
            // opinion" into a real rating of nothing.
            21 => ReadSignedBigEndian(pb, payload).ToString(CultureInfo.InvariantCulture),
            22 => ReadUnsignedBigEndian(pb, payload).ToString(CultureInfo.InvariantCulture),

            _ => null,
        };
    }

    /// <summary>
    /// The `Xtra` atom: Windows Media Player's and Explorer's own metadata, carried beside the
    /// iTunes atoms rather than in them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The entry walker and the value decoder are translated from ExifTool's ProcessXtra and
    /// ReadXtraValue. One entry is a 32-bit size INCLUDING itself, a 32-bit name length, the
    /// name, and then the value block: a 32-bit count and then that many values, each a 32-bit
    /// length that counts its own four bytes and the two type bytes as well - so the data is
    /// length minus six - and a 16-bit OLE VARTYPE. ExifTool's bound on a whole entry is
    /// <c>tagLen + 18 &gt; size</c>, those eighteen bytes being every fixed field of a
    /// single-value entry, and it is translated rather than re-derived.
    /// </para>
    /// <para>
    /// Only the rating is taken. Every other name an Xtra atom can carry - WM/SubTitle, WM/Mood,
    /// WM/Category, the Zune ids - is a tag, and a tag ffmpeg does not report; putting those in
    /// the dictionary would break the comparison that makes the rest of this file trustworthy,
    /// and inventing a second dictionary for them is a thing to do when something asks for one.
    /// </para>
    /// <para>
    /// TWO WIDTHS EXIST, AND ONLY ONE OF THEM IS A RATING WINDOWS WILL READ. ExifTool declares
    /// SharedUserRating as int64u and decodes VARTYPE 19 at eight bytes, which is what Windows
    /// writes and what Windows reads back as stars. The one file in this corpus that carries the
    /// field states VARTYPE 3 - VT_I4 - at four bytes, beside a ZuneCollectionID, and handing
    /// Windows that shape with a perfectly good value in it produces "Unrated": the shell does
    /// not recognise the four-byte form at all. So that entry was written by something other
    /// than Windows, and it is not a rating Windows would ever show.
    /// </para>
    /// <para>
    /// Both widths are read anyway, because the file does state a value and dropping it would be
    /// this code deciding the file is wrong. The mechanism is what it is - the value is handed on
    /// as stated, and the one in the corpus is 0, so nothing turns on it. Any other type or width
    /// is left alone rather than read at a guessed one: a rating invented from a misread type is
    /// worse than a missing one.
    /// </para>
    /// </remarks>
    private static void MovReadXtra(MovIo pb, MovAtom atom, MovContext c)
    {
        long end = pb.Tell + atom.Size;

        while (end - pb.Tell >= 8)
        {
            long entryStart = pb.Tell;
            long size = pb.Rb32();

            // ExifTool stops the walk on either of these rather than trying to resynchronise, and
            // so does this: a size that does not fit means the rest of the atom is not entries.
            if (size < 8 || entryStart + size > end)
                break;

            long nameLength = pb.Rb32();
            if (nameLength < 0 || nameLength + 18 > size)
                break;

            string name = DecodeUtf8Trimmed(pb.ReadBytes((int)nameLength)) ?? "";

            long valueCount = pb.Rb32();
            long valuesEnd = entryStart + size;

            for (long v = 0; v < valueCount && valuesEnd - pb.Tell >= 6; v++)
            {
                long valueLength = pb.Rb32();
                int valueType = (int)pb.Rb16();

                // Minus six: the length counts itself and the type.
                long dataLength = valueLength - 6;
                if (dataLength < 0 || dataLength > valuesEnd - pb.Tell)
                    break;

                byte[] data = pb.ReadBytes((int)dataLength);

                if (!string.Equals(name, "WM/SharedUserRating", StringComparison.Ordinal))
                    continue;

                // LITTLE-endian, inside a big-endian container. See the block comment above.
                string? raw = (valueType, data.Length) switch
                {
                    (19, 8) => BinaryPrimitives.ReadUInt64LittleEndian(data)
                                               .ToString(CultureInfo.InvariantCulture),
                    (3, 4) => BinaryPrimitives.ReadInt32LittleEndian(data)
                                              .ToString(CultureInfo.InvariantCulture),
                    _ => null,
                };

                if (raw is not null)
                {
                    c.Result.Ratings.Add(new TrackRating(
                        RatingMechanism.WindowsSharedUserRating, raw, Owner: name));
                }
            }

            pb.Seek(valuesEnd);
        }

        pb.Seek(end);
    }

    /// <summary>UTF-8 with the trailing NULs dropped, which are padding and not the value.</summary>
    private static string? DecodeUtf8Trimmed(byte[] bytes)
    {
        int length = bytes.Length;
        while (length > 0 && bytes[length - 1] == 0) length--;
        return Encoding.UTF8.GetString(bytes, 0, length);
    }

    /// <summary>
    /// A big-endian signed integer whose width is one to four bytes, sign-extended by that width.
    /// </summary>
    private static int ReadSignedBigEndian(MovIo pb, long width) => width switch
    {
        1 => (sbyte)pb.R8(),
        2 => (short)pb.Rb16(),
        3 => ((int)(pb.Rb24() << 8)) >> 8,
        4 => (int)pb.Rb32(),
        _ => 0,
    };

    /// <summary>A big-endian unsigned integer, one to four bytes wide.</summary>
    private static uint ReadUnsignedBigEndian(MovIo pb, long width) => width switch
    {
        1 => (uint)pb.R8(),
        2 => pb.Rb16(),
        3 => pb.Rb24(),
        4 => pb.Rb32(),
        _ => 0,
    };

    /// <summary>
    /// mov_metadata_loci (mov.c:274). The 3GPP location atom, rendered into the same text form as
    /// the <c>©xyz</c> field so a caller sees one "location" whichever atom carried it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Three things here are easy to get wrong and each would be invisible in a round trip through
    /// our own writer, which is why this is gated against what ffprobe reads from the same bytes.
    /// </para>
    /// <para>
    /// THE FILE ORDER IS LONGITUDE, LATITUDE, ALTITUDE; THE TEXT ORDER IS LATITUDE FIRST. The C
    /// reads them in the first order and formats them in the second, and nothing about the result
    /// reveals the swap unless the two differ in sign or magnitude.
    /// </para>
    /// <para>
    /// The fixed-point division is by <c>(float)(1 &lt;&lt; 16)</c>, so the quotient is SINGLE
    /// precision before it is widened for formatting. Dividing in double would print digits the C
    /// does not.
    /// </para>
    /// <para>
    /// The widths are <c>%+08.4f</c> and <c>%+09.4f</c>: sign always, zero-padded to eight and
    /// nine characters, which with four decimals and the point leaves two and three integer
    /// digits. A latitude of 37.7749 is "+37.7749" and a longitude of -122.4194 is "-122.4194" -
    /// both exactly at width, which is the arrangement that makes a missing pad invisible in the
    /// common case and obvious in Europe.
    /// </para>
    /// </remarks>
    private static void MovMetadataLoci(MovContext c, MovIo pb, long len)
    {
        const string key = "location";

        if (len < 4 + 2 + 1 + 1 + 4 + 4 + 4)
            return; // "loci too short"

        pb.Skip(4); // version + flags
        uint langcode = pb.Rb16();
        MovLangToIso639(langcode, out string language);
        len -= 6;

        len -= AvioGetStr(pb, len, 100, out string place);

        if (len < 1)
            return; // "place name too long"

        pb.Skip(1); // role
        len -= 1;

        if (len < 12)
            return; // "loci too short"

        float longitude = (int)pb.Rb32() / (float)(1 << 16);
        float latitude = (int)pb.Rb32() / (float)(1 << 16);
        float altitude = (int)pb.Rb32() / (float)(1 << 16);

        // snprintf(buf, "%+08.4f%+09.4f", latitude, longitude), then the altitude if it is not
        // zero, then "/" and the place name.
        var text = new StringBuilder();
        text.Append(SignedFixedWidth(latitude, "00.0000"));
        text.Append(SignedFixedWidth(longitude, "000.0000"));

        if (altitude != 0)
            text.Append(SignedFixedWidth(altitude, "0.000000")); // "%+f" is six decimals

        text.Append('/').Append(place);

        string value = text.ToString();

        if (language.Length > 0 && language != "und")
            SetTag(c, $"{key}-{language}", value);

        SetTag(c, key, value);
    }

    /// <summary>
    /// printf's <c>%+0W.Pf</c>: an explicit sign, then the magnitude zero-padded by the format.
    /// </summary>
    /// <remarks>
    /// Written out because .NET has no format specifier that forces a leading "+" on a positive
    /// number while zero-padding the integer part: "+00.0000" would emit a literal plus for a
    /// negative value too. The sign is taken from the value rather than from the formatted text so
    /// that a negative number too small to show in the chosen precision still prints as negative,
    /// which is what printf does.
    /// </remarks>
    private static string SignedFixedWidth(float value, string magnitudeFormat) =>
        (value < 0 ? "-" : "+")
        + Math.Abs(value).ToString(magnitudeFormat, CultureInfo.InvariantCulture);

    /// <summary>
    /// avio_get_str (aviobuf.c:98): a NUL-terminated string of at most
    /// <paramref name="bufferSize"/> - 1 characters, reading no more than
    /// <paramref name="maxLen"/> bytes. Returns the BYTES CONSUMED, including the terminator.
    /// </summary>
    /// <remarks>
    /// The return value is the point. The caller subtracts it from its remaining length, so a
    /// reader that returned the string's length instead would be off by one for every string and
    /// would mis-split every field after it. And when the string is longer than the buffer, the
    /// excess is still read and discarded rather than left in the stream - truncating the value
    /// without consuming its bytes would desynchronise the parse.
    /// </remarks>
    private static int AvioGetStr(MovIo pb, long maxLen, int bufferSize, out string value)
    {
        long limit = Math.Min(bufferSize - 1, maxLen);
        var bytes = new List<byte>();
        long i;

        for (i = 0; i < limit; i++)
        {
            int b = pb.R8();

            if (b == 0)
            {
                value = Encoding.UTF8.GetString(bytes.ToArray());
                return (int)(i + 1);
            }

            bytes.Add((byte)b);
        }

        value = Encoding.UTF8.GetString(bytes.ToArray());

        for (; i < maxLen; i++)
        {
            if (pb.R8() == 0)
                return (int)(i + 1);
        }

        return (int)maxLen;
    }

    /// <summary>
    /// ff_mov_lang_to_iso639.
    /// </summary>
    /// <remarks>
    /// Two encodings in one field. From 0x400 up (and not 0x7fff) it is three five-bit letters
    /// offset by 0x60, packed most significant first; below that it is an index into an old Apple
    /// table. Only the packed form is translated here - the Apple table is a hundred-odd entries
    /// that nothing in the matrix reaches, so it returns false rather than guessing, and the
    /// language suffix is simply absent for those files.
    /// </remarks>
    private static bool MovLangToIso639(uint code, out string language)
    {
        language = "";

        if (code >= 0x400 && code != 0x7fff)
        {
            Span<char> to = stackalloc char[3];
            for (int i = 2; i >= 0; i--)
            {
                to[i] = (char)(0x60 + (code & 0x1f));
                code >>= 5;
            }
            language = new string(to);
            return true;
        }

        return false;
    }
}
