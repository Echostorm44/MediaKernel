// Translated from libavformat/id3v1.c: the genre table, get_string, parse_tag and ff_id3v2_read.
//
// The genre table is here rather than beside its first caller because it has two: ID3v1's genre
// byte and MP4's numeric `gnre` atom both resolve through it, and a second copy of a 192-entry
// table is a second copy that drifts.
//
// WHEN THIS IS READ AT ALL, WHICH IS THE PART A READER GETS WRONG
//
// ffmpeg does not merge ID3v1 with anything. Every call site reads one tag mechanism and then
// consults the other ONLY IF THE METADATA DICTIONARY IS STILL COMPLETELY EMPTY - mp3dec.c:401
// guards this with `if (!av_dict_count(s->metadata))`, aacdec.c reads ID3v1 first and APE only if
// nothing was found, and mpc.c does the same the other way round. So an ID3v2 tag carrying nothing
// but an encoder name suppresses a fully populated ID3v1 tag entirely. A reader that merges the
// two, or that lets the trailing tag win because it was read second, disagrees with ffmpeg on
// every file that has both - which, in the user's library, is 15,311 files out of 15,345.
//
// MEASURED IN THAT LIBRARY, read-only: 15,345 MP3s, every one with an ID3v2 tag, 15,311 with an
// ID3v1 tag as well, and NOT ONE with ID3v1 alone. So this function fires for none of them. It is
// translated anyway, because a corpus proves existence and never limits: files with only an ID3v1
// tag are ordinary everywhere outside this collection.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace MediaKernel.Core.Metadata;

/// <summary>ID3v1's genre numbers, which several other formats borrow.</summary>
public static class Id3v1
{
    /// <summary>
    /// The highest valid genre number, matching ID3v1_GENRE_MAX. The table has one more entry than
    /// this, because the numbers are zero-based.
    /// </summary>
    public const int GenreMax = 191;

    /// <summary>
    /// ff_id3v1_genre_str. The first 80 are ID3v1's own; the rest are Winamp's extension, which is
    /// as standard as the original in practice. Extracted mechanically from the C rather than
    /// typed, because a table this long transcribed by hand is a table with a typo in it - and a
    /// genre that is one off reads as a different genre rather than as an error.
    /// </summary>
    public static ReadOnlySpan<string> GenreStr => genreStr;

    // A static field rather than a collection expression in the property: a span of a REFERENCE
    // type cannot be built from one (it has no readonly data section to point at), and writing
    // `=> new[] { ... }` would allocate all 192 strings' array on every single access. The span
    // over a static field costs nothing.
    private static readonly string[] genreStr =
    [
        "Blues", "Classic Rock", "Country", "Dance", "Disco", "Funk", "Grunge", "Hip-Hop",
        "Jazz", "Metal", "New Age", "Oldies", "Other", "Pop", "R&B", "Rap", "Reggae", "Rock",
        "Techno", "Industrial", "Alternative", "Ska", "Death Metal", "Pranks", "Soundtrack",
        "Euro-Techno", "Ambient", "Trip-Hop", "Vocal", "Jazz+Funk", "Fusion", "Trance",
        "Classical", "Instrumental", "Acid", "House", "Game", "Sound Clip", "Gospel", "Noise",
        "AlternRock", "Bass", "Soul", "Punk", "Space", "Meditative", "Instrumental Pop",
        "Instrumental Rock", "Ethnic", "Gothic", "Darkwave", "Techno-Industrial", "Electronic",
        "Pop-Folk", "Eurodance", "Dream", "Southern Rock", "Comedy", "Cult", "Gangsta", "Top 40",
        "Christian Rap", "Pop/Funk", "Jungle", "Native American", "Cabaret", "New Wave",
        "Psychedelic", "Rave", "Showtunes", "Trailer", "Lo-Fi", "Tribal", "Acid Punk",
        "Acid Jazz", "Polka", "Retro", "Musical", "Rock & Roll", "Hard Rock", "Folk",
        "Folk-Rock", "National Folk", "Swing", "Fast Fusion", "Bebop", "Latin", "Revival",
        "Celtic", "Bluegrass", "Avantgarde", "Gothic Rock", "Progressive Rock",
        "Psychedelic Rock", "Symphonic Rock", "Slow Rock", "Big Band", "Chorus",
        "Easy Listening", "Acoustic", "Humour", "Speech", "Chanson", "Opera", "Chamber Music",
        "Sonata", "Symphony", "Booty Bass", "Primus", "Porn Groove", "Satire", "Slow Jam",
        "Club", "Tango", "Samba", "Folklore", "Ballad", "Power Ballad", "Rhythmic Soul",
        "Freestyle", "Duet", "Punk Rock", "Drum Solo", "A Cappella", "Euro-House", "Dance Hall",
        "Goa", "Drum & Bass", "Club-House", "Hardcore Techno", "Terror", "Indie", "BritPop",
        "Negerpunk", "Polsk Punk", "Beat", "Christian Gangsta Rap", "Heavy Metal", "Black Metal",
        "Crossover", "Contemporary Christian", "Christian Rock", "Merengue", "Salsa",
        "Thrash Metal", "Anime", "Jpop", "Synthpop", "Abstract", "Art Rock", "Baroque",
        "Bhangra", "Big Beat", "Breakbeat", "Chillout", "Downtempo", "Dub", "EBM", "Eclectic",
        "Electro", "Electroclash", "Emo", "Experimental", "Garage", "Global", "IDM", "Illbient",
        "Industro-Goth", "Jam Band", "Krautrock", "Leftfield", "Lounge", "Math Rock",
        "New Romantic", "Nu-Breakz", "Post-Punk", "Post-Rock", "Psytrance", "Shoegaze",
        "Space Rock", "Trop Rock", "World Music", "Neoclassical", "Audiobook", "Audio Theatre",
        "Neue Deutsche Welle", "Podcast", "Indie Rock", "G-Funk", "Dubstep", "Garage Rock",
        "Psybient"
    ];

    /// <summary>
    /// The genre for a number, or null when it is out of range. Null rather than "Unknown":
    /// inventing a value for a byte we could not interpret is how a library ends up with a
    /// thousand tracks genuinely filed under "Unknown". ffmpeg drops it, and so does this.
    /// </summary>
    public static string? Genre(int index) =>
        index >= 0 && index <= GenreMax ? GenreStr[index] : null;

    /// <summary>ID3v1_TAG_SIZE. The block is this long, always, with no length field anywhere.</summary>
    public const int TagSize = 128;

    /// <summary>
    /// ff_id3v1_read: the 128 bytes at the end of the file, if they begin with "TAG".
    /// </summary>
    /// <remarks>
    /// The caller decides WHETHER to call this - see the note at the top of this file. ffmpeg's
    /// guard is that the metadata dictionary is still empty, and it is the caller's because only
    /// the caller knows what else has been read.
    /// </remarks>
    public static bool TryRead(Stream stream, out Id3v1Tags tags)
    {
        tags = new Id3v1Tags();

        if (!stream.CanSeek || stream.Length <= TagSize)
            return false;

        long position = stream.Position;
        try
        {
            stream.Position = stream.Length - TagSize;

            byte[] buf = new byte[TagSize];
            int read = 0;
            while (read < TagSize)
            {
                int n = stream.Read(buf, read, TagSize - read);
                if (n <= 0)
                    break;
                read += n;
            }

            // The C compares `ret == ID3v1_TAG_SIZE` and parses nothing on a short read.
            return read == TagSize && ParseTag(buf, tags);
        }
        finally
        {
            stream.Position = position;
        }
    }

    /// <summary>parse_tag: the fixed layout, which has no length fields and no encoding field.</summary>
    private static bool ParseTag(byte[] buf, Id3v1Tags tags)
    {
        if (buf[0] != 'T' || buf[1] != 'A' || buf[2] != 'G')
            return false;

        GetString(tags, "title", buf, 3, 30);
        GetString(tags, "artist", buf, 33, 30);
        GetString(tags, "album", buf, 63, 30);
        GetString(tags, "date", buf, 93, 4);
        GetString(tags, "comment", buf, 97, 30);

        // ID3v1.1's track number, and the condition is the whole of it. The comment field is 30
        // bytes in v1.0 and 28 bytes plus a NUL plus a track byte in v1.1, and the ONLY thing
        // distinguishing them is whether byte 125 is zero. A reader that takes byte 126 whenever
        // it is non-zero reads the 30th character of a v1.0 comment as a track number - measured
        // here as the fixture `mp3-id3v1-no-track`, whose comment ends "XY" and whose track must
        // therefore be absent, not 89.
        if (buf[125] == 0 && buf[126] != 0)
            tags.Tags["track"] = buf[126].ToString(CultureInfo.InvariantCulture);

        // Byte 0 IS a genre - "Blues" - and not "unset". 0xFF is the convention for unknown and
        // lands above the table, so it is dropped by the range check rather than by a special
        // case, exactly as in the C.
        int genre = buf[127];
        if (genre <= GenreMax)
            tags.Tags["genre"] = GenreStr[genre];

        return true;
    }

    /// <summary>
    /// get_string: one fixed-width field, trimmed of its trailing spaces and dropped if empty.
    /// </summary>
    /// <remarks>
    /// Three behaviours, all of them load-bearing and all confirmed against ffprobe:
    ///
    /// The field ends at the first NUL, and the rest of the fixed width is ignored - "Before\0After"
    /// is the string "Before".
    ///
    /// A TRAILING RUN of spaces is removed and nothing else is. The C tracks the first space of the
    /// current run and resets that marker on any non-space, so leading spaces survive ("  Leading
    /// Kept") and interior ones do ("Two  Inner  Spaces"); a field of nothing but spaces trims to
    /// empty. Padding a short field with spaces is as common in the wild as padding it with NULs,
    /// which is why this exists at all.
    ///
    /// An empty result is NOT stored. That is the `if (*str)` at the end of the C, and it is the
    /// difference between a field this file does not have and a field it says is blank.
    ///
    /// NO FIXTURE CAN CATCH THAT LAST ONE, and it stays because it is in the C rather than because
    /// it is reachable: storing the empty string here changes nothing, since
    /// <see cref="CanonicalTags.Apply"/> skips any value of length zero on its way in, so the field
    /// is dropped one layer later either way. The perturbation that removes it is green and will
    /// stay green. It is kept because this is a translation and the line is in `get_string`; a line
    /// this port INVENTED and could not gate would be deleted instead, which is what happened to
    /// the stream rewind in MetadataReader.TryAllParsers.
    /// </remarks>
    private static void GetString(Id3v1Tags tags, string key, byte[] buf, int offset, int size)
    {
        int length = 0;
        int firstTrailingSpace = -1;

        for (int i = 0; i < size; i++)
        {
            byte c = buf[offset + i];
            if (c == 0)
                break;

            if (c == ' ')
            {
                if (firstTrailingSpace < 0)
                    firstTrailingSpace = length;
            }
            else
            {
                firstTrailingSpace = -1;
            }

            length++;
        }

        if (firstTrailingSpace >= 0)
            length = firstTrailingSpace;

        if (length == 0)
            return;

        tags.Tags[key] = DecodeText(buf, offset, length);
    }

    /// <summary>
    /// The bytes of an ID3v1 field as text: UTF-8 when they are valid UTF-8, Windows-1252
    /// otherwise.
    /// </summary>
    /// <remarks>
    /// A DELIBERATE DIVERGENCE FROM FFMPEG, and the one place in the tag readers where ffprobe
    /// cannot be the oracle. ID3v1 has no encoding field, and ffmpeg's `get_string` copies raw
    /// bytes into the dictionary with no conversion at all - so a Latin-1 byte ends up in a string
    /// labelled UTF-8, and ffprobe's JSON writer replaces it with U+FFFD on the way out. The
    /// information is gone by the time the oracle can be asked; it emits EF BF BD and cannot tell
    /// us what the byte was. Matching that output would mean deliberately producing mojibake.
    ///
    /// WINDOWS-1252 RATHER THAN ISO-8859-1, and this is measured rather than chosen. Of 15,311
    /// ID3v1 tags in the user's library, 1,547 contain non-ASCII text and 1,534 of those are not
    /// valid UTF-8. The dominant byte is 0x92, and it is always an apostrophe: "Let\u0092s Stay
    /// Together", "Can\u0092t Get Enough". The same files' ID3v2 tags hold E2 80 99 - U+2019 - in
    /// that exact position, which is what proves the encoding rather than suggesting it. 0x92 is
    /// U+2019 in Windows-1252 and an invisible C1 control character in ISO-8859-1, so decoding
    /// these as ISO-8859-1 would put a control character where the apostrophe belongs in 1,534
    /// files. The two encodings agree on every byte from 0xA0 up and differ only across
    /// 0x80-0x9F, which is precisely where this library lives.
    ///
    /// UTF-8 FIRST, because 13 of those tags are valid UTF-8 and taggers do write it here despite
    /// the specification. The risk is stated rather than hidden: a Windows-1252 pair CAN be
    /// accidentally valid UTF-8, which needs a byte in C2-DF followed by one in 80-BF - in this
    /// text an accented capital followed by punctuation. When that happens the field decodes to
    /// the wrong characters. It is a heuristic, it is the one in this file, and it sits here
    /// instead of in a parser so there is one place to change it.
    /// </remarks>
    private static string DecodeText(byte[] buf, int offset, int length)
    {
        var span = new ReadOnlySpan<byte>(buf, offset, length);

        try
        {
            return Utf8Strict.GetString(span);
        }
        catch (DecoderFallbackException)
        {
            return Windows1252(span);
        }
    }

    // Throws rather than substituting, which is the whole point: the exception IS the detection.
    private static readonly UTF8Encoding Utf8Strict = new(encoderShouldEmitUTF8Identifier: false,
                                                          throwOnInvalidBytes: true);

    /// <summary>
    /// Windows-1252 without taking a dependency on <c>System.Text.Encoding.CodePages</c>.
    /// </summary>
    /// <remarks>
    /// Code page 1252 is not built into .NET and the package that provides it is neither
    /// AOT-friendly nor consistent with this project being a pure managed port with no extra
    /// dependencies. It does not need to be: 1252 is ISO-8859-1 with 27 of the 32 positions in
    /// 0x80-0x9F filled in, so the whole difference is the table below and everything else is the
    /// byte's own value. The five positions 1252 leaves undefined - 0x81, 0x8D, 0x8F, 0x90, 0x9D -
    /// pass through as themselves, which is what .NET's own 1252 decoder does with them.
    /// </remarks>
    private static string Windows1252(ReadOnlySpan<byte> bytes)
    {
        var chars = new char[bytes.Length];

        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            chars[i] = b is >= 0x80 and <= 0x9F ? Cp1252Upper[b - 0x80] : (char)b;
        }

        return new string(chars);
    }

    private static readonly char[] Cp1252Upper =
    [
        '€', '\u0081', '‚', 'ƒ', '„', '…', '†', '‡',
        'ˆ', '‰', 'Š', '‹', 'Œ', '\u008D', 'Ž', '\u008F',
        '\u0090', '‘', '’', '“', '”', '•', '–', '—',
        '˜', '™', 'š', '›', 'œ', '\u009D', 'ž', 'Ÿ',
    ];
}

/// <summary>What an ID3v1 block carried, under ffmpeg's canonical tag names.</summary>
public sealed class Id3v1Tags
{
    public Dictionary<string, string> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);
}
