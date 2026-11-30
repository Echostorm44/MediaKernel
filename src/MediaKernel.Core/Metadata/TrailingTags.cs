// What sits between the end of the audio and the end of the file.
//
// THERE ARE THREE TRAILING MECHANISMS AND THEY STACK, which this project learned from the user's
// library rather than from a specification. A read-only scan of 6,537 APE-tagged files found:
//
//   6,466 (98.9%)  [audio][APE][ID3v1]           - the APE footer ends 128 bytes before EOF
//      48          [audio][APE][Lyrics3v2][ID3v1] - 80 bytes of Lyrics3 between them
//      23          [audio][APE]                   - the APE tag ends at EOF
//
// So the overwhelming convention is that an APE tag precedes an ID3v1 tag, and that a Lyrics3v2
// tag can sit between the two.
//
// FFMPEG CANNOT READ THE COMMON CASE, which is worth stating because it decides what "correct"
// means here. `ff_ape_parse_tag` takes `avio_size(pb)` and seeks to exactly `file_size - 32`
// looking for the footer (apetag.c:122). It never steps over an ID3v1 tag, so it finds the APE tag
// in 23 of those 6,537 files and misses 6,466. That is not a bug being worked around: ffmpeg's MP3
// demuxer never calls ff_ape_parse_tag at all, so for an MP3 the question never arises on its side.
// It does arise on ours, because our reader DOES find these tags and a writer has to put them back
// where every other program expects them.
//
// WHY THIS TYPE EXISTS AT ALL. TagWriter previously modelled the trailing region as ID3v1 and
// nothing else - `audioEnd = hadId3v1 ? length - 128 : length` - which meant an APE tag and a
// Lyrics3v2 tag were copied along with the audio as though they were part of it. That is the right
// OUTCOME, since both survive verbatim, but it is reached by accident, and an accident cannot be
// relied on by the code that comes next. 6,216 files in the library carry MP3GAIN_UNDO, which is
// the information needed to take a destructive volume change back; losing it to a retag would be
// irreversible.

using System;
using System.Buffers.Binary;
using System.IO;

namespace MediaKernel.Core.Metadata;

/// <summary>
/// The extents of the tags trailing a file's audio, located from the end backwards.
/// </summary>
public sealed class TrailingTags
{
    /// <summary>The offset one past the last byte of audio - where the trailing tags begin.</summary>
    public long AudioEnd { get; init; }

    /// <summary>The APE tag's offset and length, or null when there is none.</summary>
    public (long Start, int Length)? Ape { get; init; }

    /// <summary>The Lyrics3v2 tag's offset and length, or null when there is none.</summary>
    public (long Start, int Length)? Lyrics3 { get; init; }

    /// <summary>The ID3v1 tag's offset, or null when there is none. Always 128 bytes.</summary>
    public long? Id3v1Start { get; init; }

    /// <summary>
    /// Everything after the audio that is NOT the APE tag, in file order - to be preserved.
    /// </summary>
    /// <remarks>
    /// The reason a writer needs this rather than just an offset: replacing an APE tag means
    /// writing audio, then the new tag, then whatever followed the old one. Truncating at the APE
    /// tag's start and appending would take the Lyrics3v2 and ID3v1 tags with it, which for the 48
    /// files in the library with all three would silently discard the lyrics and the ID3v1 fields.
    /// </remarks>
    public (long Start, long Length)? AfterApe { get; init; }

    /// <summary>
    /// Locates the trailing tags. Never throws for a malformed file - it reports what it is sure of.
    /// </summary>
    /// <remarks>
    /// Located from the END BACKWARDS, in the order the mechanisms stack, because that is the only
    /// direction in which each one's extent is discoverable: ID3v1 is a fixed 128 bytes, Lyrics3v2
    /// states its length in the six digits before its terminator, and an APE footer states its own
    /// size. Scanning forwards would mean finding these signatures inside the audio, which is
    /// exactly how a false positive becomes a truncated file.
    /// </remarks>
    public static TrailingTags Locate(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        long length = stream.Length;
        long cursor = length;

        // --- ID3v1: the last 128 bytes, beginning "TAG" ------------------------------------------
        long? id3v1Start = null;
        if (cursor >= Id3v1.TagSize && StartsWith(stream, cursor - Id3v1.TagSize, "TAG"u8))
        {
            id3v1Start = cursor - Id3v1.TagSize;
            cursor = id3v1Start.Value;
        }

        // --- Lyrics3v2: "LYRICS200" preceded by six digits giving the length ---------------------
        (long Start, int Length)? lyrics3 = null;
        if (cursor >= Lyrics3TerminatorBytes + Lyrics3SizeDigits
            && StartsWith(stream, cursor - Lyrics3TerminatorBytes, "LYRICS200"u8))
        {
            long sizeAt = cursor - Lyrics3TerminatorBytes - Lyrics3SizeDigits;
            Span<byte> digits = stackalloc byte[Lyrics3SizeDigits];
            stream.Position = sizeAt;

            if (ReadExactly(stream, digits) && TryParseDigits(digits, out int bodyBytes))
            {
                // The six digits count "LYRICSBEGIN" and the fields, and exclude themselves and
                // the terminator - measured against a real file: a body of 65 with 6 + 9 around it
                // is 80 bytes on disk, and 80 + 128 of ID3v1 is the 208 the library scan saw.
                int total = bodyBytes + Lyrics3SizeDigits + Lyrics3TerminatorBytes;
                long start = cursor - total;

                if (start >= 0 && StartsWith(stream, start, "LYRICSBEGIN"u8))
                {
                    lyrics3 = (start, total);
                    cursor = start;
                }
            }
        }

        // --- APE: a footer whose flags LACK IS_HEADER --------------------------------------------
        (long Start, int Length)? ape = null;
        if (cursor >= ApeTag.FooterBytes
            && StartsWith(stream, cursor - ApeTag.FooterBytes, "APETAGEX"u8))
        {
            long footerAt = cursor - ApeTag.FooterBytes;
            Span<byte> footer = stackalloc byte[ApeTag.FooterBytes];
            stream.Position = footerAt;

            if (ReadExactly(stream, footer))
            {
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(footer[12..16]);
                uint flags = BinaryPrimitives.ReadUInt32LittleEndian(footer[20..24]);

                // A footer carrying IS_HEADER is not a footer - ffmpeg rejects it outright with
                // "APE Tag is a header" (apetag.c:155), and so does this.
                bool isHeader = (flags & FlagIsHeader) != 0;

                // The size field counts the payload and the footer, never the header, so the
                // header's 32 bytes are added back when the flags say one is present - the same
                // correction ffmpeg makes at apetag.c:162.
                long total = size + ((flags & FlagContainsHeader) != 0 ? ApeTag.HeaderBytes : 0);

                if (!isHeader && size >= ApeTag.FooterBytes && total <= cursor
                    && total <= int.MaxValue)
                {
                    long start = cursor - total;

                    // Every one of the library's 6,537 APE tags carries a header, so this is the
                    // normal case rather than the careful one; a tag without one simply starts at
                    // its payload.
                    bool plausible = (flags & FlagContainsHeader) == 0
                                     || StartsWith(stream, start, "APETAGEX"u8);

                    if (plausible)
                    {
                        ape = (start, (int)total);
                        cursor = start;
                    }
                }
            }
        }

        (long, long)? afterApe = null;
        if (ape is { } found)
        {
            long after = found.Start + found.Length;
            if (after < length)
                afterApe = (after, length - after);
        }

        return new TrailingTags
        {
            AudioEnd = cursor,
            Ape = ape,
            Lyrics3 = lyrics3,
            Id3v1Start = id3v1Start,
            AfterApe = afterApe,
        };
    }

    /// <summary>Whether the bytes at an offset are a given signature.</summary>
    private static bool StartsWith(Stream stream, long offset, ReadOnlySpan<byte> signature)
    {
        if (offset < 0 || offset + signature.Length > stream.Length)
            return false;

        Span<byte> buffer = stackalloc byte[16];
        Span<byte> window = buffer[..signature.Length];

        stream.Position = offset;
        return ReadExactly(stream, window) && window.SequenceEqual(signature);
    }

    private static bool ReadExactly(Stream stream, Span<byte> destination)
    {
        int read = 0;
        while (read < destination.Length)
        {
            int got = stream.Read(destination[read..]);
            if (got <= 0)
                return false;

            read += got;
        }

        return true;
    }

    /// <summary>
    /// Parses Lyrics3v2's six ASCII digits, rejecting anything that is not all digits.
    /// </summary>
    /// <remarks>
    /// Written out rather than handed to int.Parse because the field is fixed-width ASCII with no
    /// sign and no whitespace, and a parse that accepted " 1234" or "-0080" would compute an
    /// extent from bytes that are not a Lyrics3 size at all - which is how a signature found by
    /// chance inside audio becomes a truncation.
    /// </remarks>
    private static bool TryParseDigits(ReadOnlySpan<byte> digits, out int value)
    {
        value = 0;

        foreach (byte b in digits)
        {
            if (b < (byte)'0' || b > (byte)'9')
                return false;

            value = value * 10 + (b - '0');
        }

        return value > 0;
    }

    private const int Lyrics3TerminatorBytes = 9;    // "LYRICS200"
    private const int Lyrics3SizeDigits = 6;

    private const uint FlagContainsHeader = 1u << 31;
    private const uint FlagIsHeader = 1 << 29;
}
