// Ogg page construction and the comment packets that go in it - a translation of ogg_write_page
// and ogg_write_vorbiscomment (libavformat/oggenc.c:128 and :305).
//
// THE COMMENT PAYLOAD IS ALREADY WRITTEN AND SHARED WITH FLAC. A Vorbis comment is the same
// structure wherever it appears - vendor string, count, then "KEY=value" entries, all
// little-endian - so VorbisCommentWriter.BuildComments produces it and this file only wraps it.
// What differs between the containers is the framing around that payload, and the framing is where
// every mistake lives:
//
//   VORBIS    a 7-byte prefix of 0x03 then "vorbis", the payload, then A FRAMING BIT - one byte
//             holding 1. ogg_write_vorbiscomment is called with offset 7 and framing_bit 1.
//   OPUS      an 8-byte "OpusTags" prefix, the payload, and NO framing bit. Offset 8, framing 0.
//
// Getting the framing bit backwards produces a packet one byte adrift in one direction and a
// Vorbis stream no decoder will accept in the other, and nothing about the payload looks wrong.
//
// THE CRC IS THE PART WORTH BEING CAREFUL ABOUT, for three separate reasons.
//
//   1. IT IS NOT THE COMMON CRC-32. Ogg uses AV_CRC_32_IEEE, which is MSB-first over polynomial
//      0x04C11DB7 with no input or output reflection, initial value 0 and no final xor. The
//      familiar zlib/PNG CRC-32 is the REFLECTED variant (AV_CRC_32_IEEE_LE, 0xEDB88320) with an
//      initial value of all ones and a final complement. Reaching for the usual one produces a
//      number that is wrong in every byte.
//
//   2. THE FIELD IS ZEROED WHILE ITS OWN PAGE IS CHECKSUMMED. ffmpeg writes four zero bytes where
//      the CRC will go, runs the CRC over the header and then the payload, and only then overwrites
//      those four bytes. A checksum computed over a page that already contains a checksum cannot
//      be verified by anyone.
//
//   3. IT IS STORED BIG-ENDIAN WHERE EVERY OTHER FIELD IS LITTLE-ENDIAN. `bytestream_put_be32`
//      for the CRC, `le32` and `le64` for the granule, serial and sequence. That looks like a bug
//      in the C and is not: the MSB-first table produces a value whose big-endian store is the
//      byte order the Ogg specification asks for. Verified against real ffmpeg output rather than
//      reasoned about, because this is exactly the kind of thing reasoning gets backwards.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MediaKernel.Core.Metadata;

/// <summary>
/// Builds Ogg pages and the Vorbis/Opus comment packets they carry.
/// </summary>
public static class OggTagWriter
{
    /// <summary>The fixed part of an Ogg page header, before the segment table.</summary>
    public const int PageHeaderBytes = 27;

    /// <summary>The most segments one page can describe, and so its lacing table's limit.</summary>
    public const int MaxSegments = 255;

    /// <summary>
    /// The Ogg CRC: MSB-first over 0x04C11DB7, no reflection, init 0, no final xor.
    /// </summary>
    /// <remarks>
    /// A direct translation of what <c>av_crc_get_table(AV_CRC_32_IEEE)</c> builds. The table is
    /// generated once rather than written out, which is what libavutil does too
    /// (DECLARE_CRC_INIT_TABLE_ONCE at crc.c:341) - a 1KB literal would be a thousand opportunities
    /// for a typo that only shows up on one input in four billion.
    ///
    /// There is a published test vector for this exact function, and the gate uses it:
    /// oggdec.c:367 records that <c>av_crc(AV_CRC_32_IEEE, 0, "OggS", 4)</c> is 0x4fa9b05f.
    /// </remarks>
    public static uint Crc(ReadOnlySpan<byte> data, uint seed = 0)
    {
        uint[] table = CrcTable;
        uint crc = seed;

        // av_crc's scalar loop, unchanged - and note it is the LOW byte that indexes the table and
        // the accumulator that shifts DOWN, which looks like the reflected CRC and is not. The
        // direction lives in the table, not here. See BuildCrcTable.
        foreach (byte b in data)
            crc = table[(byte)(crc ^ b)] ^ (crc >> 8);

        return crc;
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    /// <summary>
    /// <c>av_crc_init</c>'s table for the non-little-endian case, byte swap included.
    /// </summary>
    /// <remarks>
    /// THE BYTE SWAP ON EACH ENTRY IS THE WHOLE TRICK, and leaving it out is how this was wrong
    /// the first time. libavutil builds the entry MSB-first and then stores
    /// <c>av_bswap32(c)</c> (crc.c:370), which lets ONE update loop - the low-byte, shift-down
    /// one in av_crc - serve both the reflected and the unreflected variants. The table decides
    /// which CRC is computed; the loop never changes.
    ///
    /// A textbook MSB-first implementation instead - shift the accumulator up, index by the high
    /// byte - is self-consistent and produces the BYTE-REVERSED value at every input. That is
    /// exactly what it did here: 0x5fb0a94f for "OggS" against ffmpeg's 0x4fa9b05f, and a
    /// byte-reversal on all five pages of a real file. Self-consistently wrong is the hardest
    /// kind to spot, which is why the gate checks a published vector rather than only internal
    /// agreement.
    ///
    /// Translated rather than reasoned about, after reasoning about it got it backwards.
    /// </remarks>
    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];

        for (uint i = 0; i < 256; i++)
        {
            uint entry = i << 24;

            for (int bit = 0; bit < 8; bit++)
            {
                // `c = (c << 1) ^ ((poly << (32 - bits)) & (((int32_t) c) >> 31))` with bits = 32,
                // so the shift on the polynomial is zero and the mask is an ARITHMETIC shift of a
                // signed value: all ones when the top bit was set, zero otherwise.
                uint mask = (uint)((int)entry >> 31);
                entry = (entry << 1) ^ (Polynomial & mask);
            }

            table[i] = BinaryPrimitives.ReverseEndianness(entry);
        }

        return table;
    }

    /// <summary>
    /// Builds one complete Ogg page - header, lacing table, payload and checksum.
    /// </summary>
    /// <param name="payload">
    /// The page's data, which must be describable by at most 255 lacing values - see
    /// <see cref="SegmentPayload"/> for what that limits it to.
    /// </param>
    /// <param name="headerType">
    /// The flags byte: 0x01 continued packet, 0x02 beginning of stream, 0x04 end of stream.
    /// </param>
    /// <param name="granulePosition">
    /// The stream's position at the end of this page. A header page carries 0, and ffmpeg writes
    /// -1 for a page that completes no packet.
    /// </param>
    public static byte[] BuildPage(ReadOnlySpan<byte> payload, byte headerType,
                                   long granulePosition, uint serialNumber,
                                   uint pageSequenceNumber)
    {
        byte[] lacing = SegmentPayload(payload.Length);

        if (lacing.Length > MaxSegments)
        {
            throw new ArgumentException(
                $"A payload of {payload.Length} bytes needs {lacing.Length} lacing values, and a " +
                $"page can describe at most {MaxSegments}. Split it across pages before calling " +
                "this.", nameof(payload));
        }

        return BuildPage(payload, lacing, headerType, granulePosition, serialNumber,
                         pageSequenceNumber);
    }

    /// <summary>
    /// Builds a page from an explicit lacing table, for a payload that is not one whole packet.
    /// </summary>
    /// <param name="lacing">
    /// The lacing values, which must sum to the payload's length. REQUIRED SEPARATELY BECAUSE A
    /// PAGE'S SEGMENTATION IS NOT RECOVERABLE FROM ITS LENGTH: a page carrying two packets of 40
    /// and 50 bytes laces as [40, 50], and a page continuing a packet from the previous page ends
    /// on 255 rather than terminating. Both are indistinguishable from a 90-byte single packet if
    /// only the total is known, so a writer re-paginating a real stream has to be told.
    /// </param>
    /// <remarks>
    /// This overload is what makes the gate's strongest claim possible - re-emitting every page of
    /// a file ffmpeg wrote and requiring the result to be byte-identical. With only the
    /// length-derived overload, any multi-packet page would re-lace differently and the comparison
    /// would fail for a reason that has nothing to do with the writer.
    /// </remarks>
    public static byte[] BuildPage(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> lacing,
                                   byte headerType, long granulePosition, uint serialNumber,
                                   uint pageSequenceNumber)
    {
        byte[] page = new byte[PageHeaderBytes + lacing.Length + payload.Length];
        WritePage(page, payload, lacing, headerType, granulePosition, serialNumber,
                  pageSequenceNumber);
        return page;
    }

    /// <summary>
    /// Writes a page into <paramref name="destination"/> and returns the number of bytes written.
    /// </summary>
    /// <remarks>
    /// The allocating <see cref="BuildPage(ReadOnlySpan{byte}, ReadOnlySpan{byte}, byte, long,
    /// uint, uint)"/> is a wrapper over this. File surgery re-emits every page of a file that may
    /// be hours long, and a page is up to 65,307 bytes, so it rents one buffer and calls this -
    /// but there is only ONE implementation of a page, because two would eventually disagree and
    /// the gate only watches one of them.
    /// </remarks>
    public static int WritePage(Span<byte> destination, ReadOnlySpan<byte> payload,
                                ReadOnlySpan<byte> lacing, byte headerType, long granulePosition,
                                uint serialNumber, uint pageSequenceNumber)
    {
        if (lacing.Length > MaxSegments)
        {
            throw new ArgumentException(
                $"A page can describe at most {MaxSegments} segments, not {lacing.Length}.",
                nameof(lacing));
        }

        int laced = 0;
        foreach (byte value in lacing)
            laced += value;

        if (laced != payload.Length)
        {
            throw new ArgumentException(
                $"The lacing values sum to {laced} and the payload is {payload.Length} bytes. A " +
                "page whose table disagrees with its data is unreadable, and the disagreement is " +
                "invisible to everything except a reader that trusts the table.", nameof(lacing));
        }

        int total = PageHeaderBytes + lacing.Length + payload.Length;

        if (destination.Length < total)
        {
            throw new ArgumentException(
                $"A page of {total} bytes does not fit in {destination.Length}.",
                nameof(destination));
        }

        Span<byte> span = destination[..total];

        "OggS"u8.CopyTo(span);
        span[4] = 0;                 // stream structure version
        span[5] = headerType;
        BinaryPrimitives.WriteInt64LittleEndian(span[6..14], granulePosition);
        BinaryPrimitives.WriteUInt32LittleEndian(span[14..18], serialNumber);
        BinaryPrimitives.WriteUInt32LittleEndian(span[18..22], pageSequenceNumber);

        // The CRC field is left ZERO while the page is checksummed - see note 2 in the file header.
        span[22..26].Clear();

        span[26] = (byte)lacing.Length;
        lacing.CopyTo(span[PageHeaderBytes..]);
        payload.CopyTo(span[(PageHeaderBytes + lacing.Length)..]);

        // BIG-ENDIAN, where every other field above is little-endian. See note 3.
        BinaryPrimitives.WriteUInt32BigEndian(span[22..26], Crc(span));

        return total;
    }

    /// <summary>
    /// The lacing values describing a payload of this length.
    /// </summary>
    /// <remarks>
    /// Ogg describes a packet's length as a run of bytes each 0..255 that sum to it, where any
    /// value below 255 TERMINATES the packet. So a length that is an exact multiple of 255 needs a
    /// trailing ZERO to say "this packet ends here" - without it the packet is declared to
    /// continue into the next page, and a reader waits for a continuation that never comes.
    ///
    /// That trailing zero is the classic Ogg bug and it is unreachable by accident: it only
    /// happens at 255, 510, 765 bytes and so on, so a writer that omits it works on almost every
    /// input. The gate has a payload sized to hit it.
    /// </remarks>
    public static byte[] SegmentPayload(int payloadLength)
    {
        if (payloadLength < 0)
            throw new ArgumentOutOfRangeException(nameof(payloadLength));

        int full = payloadLength / 255;
        int remainder = payloadLength % 255;

        // A remainder of zero still needs its own terminating value, which is that zero.
        byte[] lacing = new byte[full + 1];

        for (int i = 0; i < full; i++)
            lacing[i] = 255;

        lacing[full] = (byte)remainder;
        return lacing;
    }

    /// <summary>
    /// Builds a Vorbis comment PACKET, framed for the codec that will carry it.
    /// </summary>
    /// <param name="tags">The comments, written by the same code that writes FLAC's.</param>
    /// <param name="codec">Which framing to apply - the one thing that differs between them.</param>
    /// <param name="vendor">
    /// The vendor string. ffmpeg writes "ffmpeg" under AVFMT_FLAG_BITEXACT and LIBAVFORMAT_IDENT
    /// otherwise, so a byte comparison against its output has to be told which to expect.
    /// </param>
    public static byte[] BuildCommentPacket(IEnumerable<KeyValuePair<string, string>> tags,
                                            OggCommentCodec codec, string vendor)
    {
        ArgumentNullException.ThrowIfNull(tags);

        byte[] payload = VorbisCommentWriter.BuildComments(tags, vendor);

        return codec switch
        {
            // 0x03 then "vorbis", the payload, then the framing bit.
            OggCommentCodec.Vorbis =>
                [0x03, .. "vorbis"u8, .. payload, 1],

            // "OpusTags", the payload, and nothing after it.
            OggCommentCodec.Opus =>
                [.. "OpusTags"u8, .. payload],

            _ => throw new ArgumentOutOfRangeException(
                nameof(codec),
                $"No comment framing is defined for '{codec}'. Every codec carried in Ogg frames " +
                "its comment header differently, and guessing produces a packet that looks " +
                "right and no decoder accepts."),
        };
    }

    private const uint Polynomial = 0x04C1_1DB7;
}

/// <summary>Which codec's framing a comment packet carries.</summary>
public enum OggCommentCodec
{
    /// <summary>A 0x03 "vorbis" prefix and a trailing framing bit.</summary>
    Vorbis,

    /// <summary>An "OpusTags" prefix and no framing bit.</summary>
    Opus,
}
