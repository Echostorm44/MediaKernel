// The two pieces a WAV or AIFF tag writer needs that no other container does: a RIFF LIST/INFO
// chunk, and a walk over a chunked file's top level.
//
// This is a translation of libavformat/riffenc.c's ff_riff_write_info and the two tables it
// consults: riff_tags, which fixes the ORDER and the set of chunks that may be written, and
// ff_riff_info_conv, which maps a generic tag name onto a four-character RIFF one. Neither is
// large and both are the whole behaviour, which is why they are copied rather than paraphrased.
//
// WHAT INFO CANNOT SAY is as important as what it can, because it decides what a WAV tag writer
// has to do beyond this file. There is no chunk for an album artist, a disc number, a composer or
// a picture: thirty-five chunk names and not one of them covers those four. So a WAV written with
// INFO alone loses exactly the fields a library groups by. See TagWriter.WriteWav for the second
// half of the answer.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MediaKernel.Core.Metadata;

/// <summary>Builds a RIFF <c>LIST</c>/<c>INFO</c> chunk, as <c>ff_riff_write_info</c> does.</summary>
public static class RiffInfoWriter
{
    /// <summary>
    /// <c>riff_tags</c>: every chunk ffmpeg will write, in the order it writes them.
    /// </summary>
    /// <remarks>
    /// The order is not cosmetic - it is the order the output appears in, because
    /// <c>ff_riff_write_info</c> walks this table rather than the metadata dictionary. That makes
    /// the chunk byte-comparable against ffmpeg's own output for the same values, which is the
    /// only check that can see the chunk's shape rather than its contents.
    /// <para>
    /// Note what the table does NOT contain: no album artist, no disc, no composer, no picture.
    /// The nine <c>IAS1</c>..<c>IAS9</c> slots are second-language strings and carry nothing a
    /// player shows.
    /// </para>
    /// </remarks>
    public static readonly string[] RiffTagOrder =
    [
        "IARL", "IART", "IAS1", "IAS2", "IAS3", "IAS4", "IAS5", "IAS6", "IAS7",
        "IAS8", "IAS9", "ICMS", "ICMT", "ICOP", "ICRD", "ICRP", "IDIM", "IDPI",
        "IENG", "IGNR", "IKEY", "ILGT", "ILNG", "IMED", "INAM", "IPLT", "IPRD",
        "IPRT", "ITRK", "ISBJ", "ISFT", "ISHP", "ISMP", "ISRC", "ISRF", "ITCH",
    ];

    /// <summary>
    /// <c>ff_riff_info_conv</c> in the direction <c>ff_metadata_conv</c> uses it here: a generic
    /// name to a RIFF chunk name.
    /// </summary>
    /// <remarks>
    /// <c>ff_riff_write_info</c> calls <c>ff_metadata_conv(&amp;s->metadata, ff_riff_info_conv,
    /// NULL)</c>, so the table is the <c>d_conv</c> argument and is read generic-to-native with
    /// the FIRST matching row winning. That matters for exactly one key: <c>track</c> appears
    /// twice, as <c>IPRT</c> and then <c>ITRK</c>, so a track number is written to IPRT and never
    /// to ITRK. Reversing the two would still read back correctly through our own reader and
    /// would differ from ffmpeg byte for byte.
    /// </remarks>
    public static string? ToRiffName(string genericKey) => genericKey switch
    {
        "artist" => "IART",
        "comment" => "ICMT",
        "copyright" => "ICOP",
        "date" => "ICRD",
        "genre" => "IGNR",
        "language" => "ILNG",
        "title" => "INAM",
        "album" => "IPRD",
        "track" => "IPRT",
        "encoder" => "ISFT",
        "timecode" => "ISMP",
        "encoded_by" => "ITCH",
        _ => null,
    };

    /// <summary>
    /// The whole <c>LIST....INFO</c> chunk for these tags, or an empty array when none of them
    /// has a RIFF name.
    /// </summary>
    /// <remarks>
    /// Empty rather than a chunk with no children, because <c>ff_riff_write_info</c> returns
    /// early on <c>riff_has_valid_tags</c> with the comment "writing empty LIST is not nice and
    /// may cause problems".
    /// <para>
    /// A key that already looks like a RIFF chunk name is taken as one, which is
    /// <c>ff_metadata_conv</c>'s behaviour rather than an extra rule: a key matching no generic
    /// name is left alone, and the writer then looks it up in <see cref="RiffTagOrder"/> by exact
    /// name. That is how a file's own <c>IENG</c> or <c>ISRC</c> survives a round trip.
    /// </para>
    /// </remarks>
    public static byte[] Build(IReadOnlyDictionary<string, string> genericTags)
    {
        ArgumentNullException.ThrowIfNull(genericTags);

        // The rename first, exactly as ff_metadata_conv runs before the writer looks anything up.
        // Ordinal and case-sensitive on the way out, because ff_riff_write_info's lookup is
        // AV_DICT_MATCH_CASE and "iart" is not a chunk ffmpeg would find.
        var renamed = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach ((string key, string value) in genericTags)
        {
            if (string.IsNullOrEmpty(value))
                continue;

            string name = ToRiffName(key) ?? key;
            renamed.TryAdd(name, value);
        }

        using var body = new MemoryStream();

        foreach (string tag in RiffTagOrder)
        {
            if (!renamed.TryGetValue(tag, out string? value))
                continue;

            WriteInfoTag(body, tag, value);
        }

        if (body.Length == 0)
            return [];

        byte[] children = body.ToArray();
        byte[] chunk = new byte[12 + children.Length];

        // "LIST", the size of everything after the size field - which includes the "INFO" form
        // type - then "INFO".
        WriteFourCc(chunk, 0, "LIST");
        WriteUInt32Le(chunk, 4, (uint)(4 + children.Length));
        WriteFourCc(chunk, 8, "INFO");
        children.CopyTo(chunk, 12);

        return chunk;
    }

    /// <summary>
    /// <c>ff_riff_write_info_tag</c>: a four-character name, a length, the string, its terminator,
    /// and a pad byte when that comes out odd.
    /// </summary>
    /// <remarks>
    /// THE DECLARED LENGTH INCLUDES THE NUL AND THE PAD BYTE DOES NOT. ffmpeg writes
    /// <c>len = strlen(str) + 1</c> and then <c>avio_put_str</c>, which emits the terminator, and
    /// only then pads to an even boundary without counting the pad. A reader adds the pad back
    /// from the parity of the size - <c>chunk_size += (chunk_size &amp; 1)</c> in
    /// <c>ff_read_riff_info</c> - so counting it here would skip a byte of the next chunk's name
    /// and desynchronise the whole list.
    /// <para>
    /// The string is written as the bytes the caller's text encodes to in Latin-1, because that
    /// is what a RIFF INFO chunk is specified to hold and what ffmpeg writes: <c>avio_put_str</c>
    /// copies the dictionary's UTF-8 bytes verbatim, so a non-ASCII value is already outside the
    /// specification however it is written. UTF-8 is used here for exactly that reason - to agree
    /// with ffmpeg byte for byte rather than with the specification.
    /// </para>
    /// </remarks>
    private static void WriteInfoTag(Stream into, string tag, string value)
    {
        byte[] text = Encoding.UTF8.GetBytes(value);
        if (text.Length == 0)
            return;

        uint declared = (uint)text.Length + 1;

        Span<byte> header = stackalloc byte[8];
        WriteFourCc(header, 0, tag);
        WriteUInt32Le(header, 4, declared);

        into.Write(header);
        into.Write(text);
        into.WriteByte(0);

        if ((declared & 1) != 0)
            into.WriteByte(0);
    }

    private static void WriteFourCc(Span<byte> into, int at, string fourCc)
    {
        for (int i = 0; i < 4; i++)
            into[at + i] = (byte)fourCc[i];
    }

    private static void WriteUInt32Le(Span<byte> into, int at, uint value)
    {
        into[at] = (byte)value;
        into[at + 1] = (byte)(value >> 8);
        into[at + 2] = (byte)(value >> 16);
        into[at + 3] = (byte)(value >> 24);
    }
}

/// <summary>One top-level chunk of a RIFF or IFF file.</summary>
/// <param name="Id">The four-character name, as written.</param>
/// <param name="Offset">Where the name starts.</param>
/// <param name="DataSize">The declared size, which excludes the eight-byte header and the pad byte.</param>
/// <param name="TotalSize">Header, data and pad byte - what to skip to reach the next chunk.</param>
public readonly record struct ChunkedFileEntry(string Id, int Offset, int DataSize, int TotalSize)
{
    /// <summary>Where this chunk's payload starts.</summary>
    public int DataOffset => Offset + 8;
}

/// <summary>
/// Walks the top level of a RIFF (WAV) or IFF (AIFF) file, which is the same structure twice with
/// the size field's byte order reversed.
/// </summary>
/// <remarks>
/// A SINGLE WALKER FOR BOTH, because the one thing that differs is the endianness of a 32-bit
/// length and writing it twice is writing the odd-chunk padding rule twice. That rule is the part
/// worth getting right: a chunk whose declared size is odd is followed by ONE pad byte that the
/// size does not count, in both formats, and a walker that forgets it reads the pad as the first
/// character of the next chunk's name and finds nothing after the first odd chunk in the file.
/// </remarks>
public static class ChunkedFileWalker
{
    /// <summary>
    /// Every top-level chunk after the twelve-byte container header, in file order.
    /// </summary>
    /// <remarks>
    /// Stops rather than throws at the first chunk that does not fit. A file whose last chunk is
    /// truncated is a real thing - an interrupted copy - and the chunks before it are still
    /// readable; the caller decides whether a short file is writable, and
    /// <see cref="TagWriter"/> refuses it rather than rewriting from a partial walk.
    /// </remarks>
    public static List<ChunkedFileEntry> TopLevel(ReadOnlySpan<byte> file, bool bigEndian)
    {
        var chunks = new List<ChunkedFileEntry>();

        int at = 12;

        while (at + 8 <= file.Length)
        {
            string id = Id(file.Slice(at, 4));
            uint declared = bigEndian
                ? (uint)((file[at + 4] << 24) | (file[at + 5] << 16) | (file[at + 6] << 8) | file[at + 7])
                : (uint)(file[at + 4] | (file[at + 5] << 8) | (file[at + 6] << 16) | (file[at + 7] << 24));

            if (declared > int.MaxValue - 9)
                break;

            int size = (int)declared;
            int total = 8 + size + (size & 1);

            if (at + 8 + size > file.Length)
                break;

            chunks.Add(new ChunkedFileEntry(id, at, size, total));
            at += total;
        }

        return chunks;
    }

    /// <summary>A four-character name as text, byte for byte.</summary>
    /// <remarks>
    /// Latin-1 and not <see cref="Encoding.ASCII"/>, deliberately: ASCII maps every byte above
    /// 0x7F to '?', which is the exact mechanism of this tree's longest-lived metadata bug - MP4
    /// atom types compared as ASCII strings, so the copyright sign became '?' and no iTunes atom
    /// could ever match. A chunk name is four bytes, not four characters, and this keeps them
    /// distinguishable.
    /// </remarks>
    public static string Id(ReadOnlySpan<byte> fourBytes) =>
        string.Create(4, (fourBytes[0], fourBytes[1], fourBytes[2], fourBytes[3]),
                      static (span, b) =>
                      {
                          span[0] = (char)b.Item1;
                          span[1] = (char)b.Item2;
                          span[2] = (char)b.Item3;
                          span[3] = (char)b.Item4;
                      });
}
