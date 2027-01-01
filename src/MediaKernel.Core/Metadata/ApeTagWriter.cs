// A translation of ffmpeg's ff_ape_write_tag (libavformat/apetag.c:178).
//
// The whole tag is built in memory and returned, never streamed, because the header has to state
// a size the payload only reveals once every item is encoded - ffmpeg solves the same problem with
// avio_open_dyn_buf and then writes the header in front of it.
//
// THREE THINGS IN THIS FORMAT ARE EASY TO GET WRONG, and all three are settled by reading the C
// rather than the specification:
//
//   1. THE SIZE FIELD COUNTS THE FOOTER BUT NOT THE HEADER. `size += APE_TAG_FOOTER_BYTES` and
//      nothing adds the header's 32. A tag written with both is therefore 64 bytes longer than its
//      own size field claims, and a reader that trusts the field to mean "the whole tag" lands 32
//      bytes into the payload. ffmpeg's reader compensates explicitly, adding HEADER_BYTES back
//      when the CONTAINS_HEADER flag is set (apetag.c:162).
//
//   2. THE HEADER AND FOOTER DIFFER IN ONE BIT. Both carry CONTAINS_HEADER; only the header
//      carries IS_HEADER. Measured from ffmpeg's own output: 0xa0000000 at the front, 0x80000000
//      at the back. Writing the same flags at both ends produces a tag whose footer announces
//      itself as a header, and a reader scanning backwards from the end of the file then treats
//      the last 32 bytes as the start of a tag.
//
//   3. A NON-ASCII KEY IS SKIPPED, NOT ENCODED. ffmpeg logs a warning and continues, and `count`
//      counts what was written rather than what was offered - so the key filter and the count are
//      the same loop. Getting that wrong gives a count that disagrees with the payload, which is
//      the one inconsistency no reader can recover from.
//
// And if nothing survives the filter, `if (!count) goto end` writes NO TAG AT ALL - not an empty
// one. That is a real case rather than a defensive flourish: a caller whose every key is
// non-ASCII, or who passes no fields, must leave the file without an APE tag on it.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MediaKernel.Core.Metadata;

/// <summary>
/// Builds an APE tag, byte-for-byte as <c>ff_ape_write_tag</c> builds one.
/// </summary>
public static class ApeTagWriter
{
    /// <summary>
    /// Builds the complete tag - header, items and footer - or an empty span if nothing qualifies.
    /// </summary>
    /// <param name="fields">
    /// Key/value pairs in the order they are to be written. ORDER IS THE CALLER'S, deliberately:
    /// APE attaches no meaning to item order, ffmpeg writes its dictionary's insertion order, and
    /// a writer that imposed its own would make a byte-for-byte comparison against ffmpeg
    /// impossible for no gain.
    /// </param>
    /// <returns>
    /// The tag's bytes, to be appended to the audio - or an EMPTY array when no item survives the
    /// ASCII-key filter, which is ffmpeg's `if (!count)` path and means "write no tag" rather than
    /// "write an empty tag".
    /// </returns>
    public static byte[] BuildTag(IEnumerable<KeyValuePair<string, string>> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);

        // Each pair becomes a TEXT item - flags 0, the value as UTF-8 - which is the only kind
        // ff_ape_write_tag can produce, and therefore the only kind this overload may produce if
        // the byte-for-byte comparison against it is to keep meaning anything.
        var items = new List<ApeItem>();

        foreach ((string key, string value) in fields)
            items.Add(ApeItem.Text(key, value ?? string.Empty));

        return BuildTagFromItems(items);
    }

    /// <summary>
    /// The same tag from items typed by their flags, so a BINARY item can be written.
    /// </summary>
    /// <param name="items">
    /// The items in the order they are to be written, each carrying its own flags and its value as
    /// raw bytes.
    /// </param>
    /// <remarks>
    /// <b>FFmpeg has no reference for this and cannot have one.</b> <c>ff_ape_write_tag</c> builds
    /// a tag from an AVDictionary, which has nowhere to put a payload, so it writes
    /// <c>avio_wl32(pb, 0)</c> for every item's flags and can only ever emit text. Writing a binary
    /// item is a divergence by necessity rather than by preference, and it is what cover art in an
    /// APE tag requires: a binary item's value is a NUL-terminated filename followed by the image.
    ///
    /// <b>The emit loop is here and the string overload delegates to it</b>, rather than the other
    /// way round, so that there is exactly one place that lays out an item. The overload above is
    /// the <c>ape-write</c> gate's byte-for-byte reference against ffmpeg's own output, and two
    /// loops would be two chances for the referenced one to drift from the one that does the work.
    ///
    /// Every rule of the string path still applies: a non-ASCII key is skipped and not counted, and
    /// no surviving item means no tag at all rather than an empty one.
    /// </remarks>
    public static byte[] BuildTagFromItems(IEnumerable<ApeItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        using var payload = new MemoryStream();
        int count = 0;

        foreach (ApeItem item in items)
        {
            // `if (!string_is_ascii(e->key)) continue;` - skipped, and so not counted either.
            if (string.IsNullOrEmpty(item.Key) || !IsWritableKey(item.Key))
                continue;

            // The length is a BYTE count. For a text item that matters because APE values are
            // UTF-8, so a value with any character above U+007F is longer than its string length -
            // measuring the string would under-declare the item and desynchronise every item after
            // it. For a binary item the value already IS bytes, filename and payload together.
            byte[] valueBytes = item.Value;

            Span<byte> head = stackalloc byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(head[..4], (uint)valueBytes.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(head[4..], item.Flags);
            payload.Write(head);

            // `avio_put_str` - the key, then its terminator. ASCII by the filter above, so one
            // byte per character.
            payload.Write(Encoding.ASCII.GetBytes(item.Key));
            payload.WriteByte(0);

            payload.Write(valueBytes);
            count++;
        }

        if (count == 0)
            return [];

        byte[] payloadBytes = payload.ToArray();

        // `size = avio_get_dyn_buf(...); size += APE_TAG_FOOTER_BYTES;` - see note 1 above.
        int size = payloadBytes.Length + ApeTag.FooterBytes;

        byte[] tag = new byte[ApeTag.HeaderBytes + payloadBytes.Length + ApeTag.FooterBytes];
        var span = tag.AsSpan();

        WriteBlock(span[..ApeTag.HeaderBytes], size, count, isHeader: true);
        payloadBytes.CopyTo(span[ApeTag.HeaderBytes..]);
        WriteBlock(span[(ApeTag.HeaderBytes + payloadBytes.Length)..], size, count,
                   isHeader: false);

        return tag;
    }

    /// <summary>
    /// Writes one 32-byte APETAGEX block, which is the header and the footer bar a single bit.
    /// </summary>
    private static void WriteBlock(Span<byte> destination, int size, int count, bool isHeader)
    {
        "APETAGEX"u8.CopyTo(destination);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..12], ApeTag.Version);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..16], (uint)size);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[16..20], (uint)count);

        // See note 2: CONTAINS_HEADER on both, IS_HEADER on the header alone.
        uint flags = FlagContainsHeader | (isHeader ? FlagIsHeader : 0);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[20..24], flags);

        // `ffio_fill(s->pb, 0, 8)` - eight reserved bytes, and the array arrives zeroed, so this
        // is where they would be written if they were ever anything else.
        destination[24..32].Clear();
    }

    /// <summary>
    /// ffmpeg's <c>string_is_ascii</c>: every byte printable ASCII, and the string non-empty.
    /// </summary>
    /// <remarks>
    /// The C walks while the character is in 0x20..0x7e and then returns whether it stopped on the
    /// terminator, so a key containing ANY byte outside that range fails - including a tab or a
    /// newline, which are ASCII but not printable. Translated as the same range check rather than
    /// as char.IsAscii, which would accept both.
    /// </remarks>
    private static bool IsWritableKey(string key)
    {
        foreach (char c in key)
            if (c < 0x20 || c > 0x7e)
                return false;

        return true;
    }

    private const uint FlagContainsHeader = 1u << 31;
    private const uint FlagIsHeader = 1 << 29;
}

/// <summary>One APE tag item: its key, its flags and its value as the file stores it.</summary>
/// <remarks>
/// <para>
/// <b>The flags are the point of this type.</b> An APE item's flags say whether its value is UTF-8
/// text, a binary payload or an external locator, and a writer built from a string dictionary
/// cannot say anything but "text". <see cref="ApeTag"/> has always READ the binary marker; this is
/// what lets the writer emit one, which is what cover art needs and what carrying an item the
/// caller never saw requires.
/// </para>
/// <para>
/// <b><see cref="Value"/> is the item's value exactly as it appears in the file</b>, not a decoded
/// form. For a text item that is the UTF-8 bytes. For a binary item it is the NUL-terminated
/// filename followed by the payload - both halves, because that whole run is what the item's length
/// field counts. Keeping it raw is what makes a carried item byte-identical: there is nothing to
/// re-encode and so nothing to re-encode wrongly.
/// </para>
/// </remarks>
public readonly record struct ApeItem(string Key, uint Flags, byte[] Value)
{
    /// <summary>A UTF-8 text item - flags 0, which is every item ffmpeg's writer can produce.</summary>
    public static ApeItem Text(string key, string value)
        => new(key, 0, Encoding.UTF8.GetBytes(value));

    /// <summary>
    /// A binary item: the filename, a NUL, then the payload, with the binary flag set.
    /// </summary>
    /// <remarks>
    /// The filename is not decoration. ffmpeg decides whether a binary field is an image by asking
    /// <c>ff_guess_image2_codec</c> about this name, so an item whose filename has no image
    /// extension is a field ffmpeg will not read as art - which means the extension here is part of
    /// the contract with every other reader, not a label for a human.
    /// </remarks>
    public static ApeItem Binary(string key, string filename, byte[] payload)
    {
        byte[] name = Encoding.UTF8.GetBytes(filename);
        byte[] value = new byte[name.Length + 1 + payload.Length];

        name.CopyTo(value, 0);
        value[name.Length] = 0;
        payload.CopyTo(value, name.Length + 1);

        return new ApeItem(key, ApeTag.FlagIsBinary, value);
    }

    /// <summary>Whether this item's value is a binary payload rather than text.</summary>
    public bool IsBinary => (Flags & ApeTag.FlagIsBinary) != 0;
}

/// <summary>
/// The APE key spellings this project recognises that FFmpeg does not.
/// </summary>
/// <remarks>
/// <para>
/// <b>A DELIBERATE DIVERGENCE, DECIDED BY THE USER ON 2026-12-16</b>, and the only one in the APE
/// path. <c>apetag.c</c> has no <c>AVMetadataConv</c> in either direction: <c>ff_ape_write_tag</c>
/// writes an AVDictionary's keys verbatim and <c>ape_tag_read_field</c> reads them verbatim, so a
/// field only survives a round trip through FFmpeg if the caller already spelled it the way the
/// file does. That is faithful and it is unhelpful: <c>Album Artist</c> is what foobar2000 writes,
/// it is what a user means by an album artist, and under FFmpeg's rules it arrives as an
/// unrecognised custom tag while <c>album_artist</c> - which almost no APE file actually
/// contains - is the only spelling that populates the field.
/// </para>
/// <para>
/// <b>Read and write are two halves of one rule, and only doing the first half duplicates the
/// field.</b> CustomTags carries everything the mapping layer did not recognise and the writer puts
/// it back under those same names, so translating on read while writing the canonical name would
/// emit BOTH <c>Album Artist</c> and <c>album_artist</c> - a file with the album artist stated
/// twice, which is worse than not mapping it at all. So the write side asks what the file already
/// calls the field and uses that name, which is the rule <c>ToCanonical</c> already follows for the
/// sort fields and BPM for exactly the same reason.
/// </para>
/// <para>
/// <b>The table is deliberately tiny.</b> One entry, for the one spelling that is both common in
/// real files and unambiguous. Every other APE key this project has met already is either the
/// canonical name or a field with no canonical name at all, and guessing at more would be inventing
/// a convention rather than following one.
/// </para>
/// </remarks>
public static class ApeKeyConversion
{
    /// <summary>The foreign spellings, mapped to the canonical name they mean.</summary>
    private static readonly Dictionary<string, string> ToCanonicalName =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Album Artist"] = "album_artist",
        };

    /// <summary>
    /// The APEv2 specification's own name for the date. Written to and not renamed on reading:
    /// ffprobe reports the item as <c>Year</c>, and so do we.
    /// </summary>
    public const string YearKey = "Year";

    /// <summary>
    /// The tag dictionary with any foreign spelling renamed to the canonical name it means.
    /// </summary>
    /// <remarks>
    /// A COPY, because <see cref="ApeTags.Tags"/> is the verbatim view and other readers of it -
    /// the rating reader, and anybody comparing against ffprobe - must keep seeing what the file
    /// actually says. An existing canonical key WINS: a tag holding both spellings keeps the
    /// canonical one rather than having it overwritten by the foreign one, because the alternative
    /// depends on dictionary order and would be a different answer on a different day.
    /// </remarks>
    public static Dictionary<string, string> Rename(IReadOnlyDictionary<string, string> tags)
    {
        var renamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach ((string key, string value) in tags)
        {
            string name = ToCanonicalName.GetValueOrDefault(key, key);

            if (!renamed.ContainsKey(name) || string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
                renamed[name] = value;
        }

        return renamed;
    }

    /// <summary>
    /// Every name to WRITE a canonical field under, given what the file already calls it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The write half of the rule above. If the existing tag spells the field the foreign way, the
    /// new value goes back under THAT key, so a foobar2000 file edited here stays a foobar2000
    /// file. A file that does not mention the field gets the canonical name, which is what every
    /// other container here would write.
    /// </para>
    /// <para>
    /// <b>EVERY SPELLING THE FILE USES, NOT THE FIRST ONE, AND THAT IS A FIX FOR A REAL DEFECT.</b>
    /// A tag can hold <i>both</i> <c>Album Artist</c> and <c>album_artist</c> - files touched by
    /// two different taggers do - and returning one name let the other go stale: the named spelling
    /// was rewritten, the unnamed one was carried byte for byte at its old value, and the reader
    /// then preferred the canonical one. An edit to the album artist VANISHED WITHOUT A WORD, which
    /// is the failure this writer's own documentation calls the worst available to it. Reported by
    /// the Sweet session from a planted fixture, reproduced here before anything was changed:
    /// <c>Album Artist=Y, album_artist=X</c> read back as X.
    /// </para>
    /// <para>
    /// <b>Updating every spelling rather than collapsing them to one</b> is the same answer ID3v2
    /// already gives for two frames sharing a canonical name: a changed value is written to each of
    /// them. Collapsing would DELETE an item the caller never asked to delete, which is the rule
    /// this whole file exists to uphold - and it would do it silently, to a key the caller may not
    /// even know is there.
    /// </para>
    /// </remarks>
    public static List<string> NamesToWrite(string canonicalKey, IEnumerable<string> existingKeys)
    {
        var names = new List<string>();

        foreach (string existing in existingKeys)
        {
            bool means = ToCanonicalName.TryGetValue(existing, out string? canonical)
                && string.Equals(canonical, canonicalKey, StringComparison.OrdinalIgnoreCase);

            means |= canonicalKey.Equals("date", StringComparison.OrdinalIgnoreCase)
                && existing.Equals(YearKey, StringComparison.OrdinalIgnoreCase);

            // The canonical spelling itself counts: a tag holding both must have both updated, and
            // the canonical one is the spelling the reader prefers.
            bool isCanonical = string.Equals(existing, canonicalKey, StringComparison.OrdinalIgnoreCase);

            if ((means || isCanonical) && !names.Contains(existing, StringComparer.OrdinalIgnoreCase))
                names.Add(existing);
        }

        if (names.Count == 0)
            names.Add(canonicalKey);

        return names;
    }
}
