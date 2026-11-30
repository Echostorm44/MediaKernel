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

        using var payload = new MemoryStream();
        int count = 0;

        foreach ((string key, string value) in fields)
        {
            // `if (!string_is_ascii(e->key)) continue;` - skipped, and so not counted either.
            if (string.IsNullOrEmpty(key) || !IsWritableKey(key))
                continue;

            // `val_len = strlen(e->value)` is a BYTE count, and APE values are UTF-8, so a value
            // with any character above U+007F is longer than its string length. Measuring the
            // string would under-declare the item and desynchronise every item after it.
            byte[] valueBytes = Encoding.UTF8.GetBytes(value ?? string.Empty);

            Span<byte> head = stackalloc byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(head[..4], (uint)valueBytes.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(head[4..], 0);   // item flags: ffmpeg writes 0
            payload.Write(head);

            // `avio_put_str` - the key, then its terminator. ASCII by the filter above, so one
            // byte per character.
            payload.Write(Encoding.ASCII.GetBytes(key));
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
