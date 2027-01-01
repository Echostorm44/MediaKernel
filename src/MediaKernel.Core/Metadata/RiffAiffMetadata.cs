// Translated from ff_read_riff_info (libavformat/riffdec.c) with ff_riff_info_conv (riff.c), and
// from the metadata chunks of get_aiff_header (aiffdec.c) with get_meta.
//
// WAV and AIFF are the same idea twice with the endianness swapped, and both carry their tags two
// ways at once. A WAV has a LIST/INFO chunk of four-character codes - IART, INAM, IPRD - and may
// also carry a whole ID3v2 tag in an `id3 ` chunk. An AIFF has NAME, AUTH, "(c) " and ANNO chunks
// and may also carry an `ID3 ` chunk, which ffmpeg writes at the END of the file. Reading one and
// stopping reports a subset; reading only the first four kilobytes finds neither.
//
// Chunk sizes are little-endian in RIFF and big-endian in AIFF, and BOTH pad an odd-sized chunk to
// an even boundary with a byte the size does not count. That pad byte is the whole ballgame: miss
// it once and every chunk after the first odd one is read from the wrong offset, which is the same
// failure as reading a box's remainder instead of seeking to its end.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MediaKernel.Core.Metadata;

/// <summary>Reads RIFF/WAVE and AIFF tags into ffmpeg's canonical names.</summary>
public static class RiffAiffMetadata
{
    /// <summary>A parsed RIFF or AIFF header.</summary>
    public sealed class RiffTags
    {
        public Dictionary<string, string> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);
        public byte[]? AttachedPicture { get; set; }
        public string? AttachedPictureMimeType { get; set; }

        /// <summary>What the file declares about each picture, without the pictures. See PictureSummary.</summary>
        public List<PictureSummary> PictureSummaries { get; } = new();

        /// <summary>
        /// EVERY picture, with its bytes, when the payloads were read at all - all of them rather
        /// than the first, which is what a read-modify-write needs. See
        /// <c>Id3v2Metadata.Id3Tags.Pictures</c>.
        /// </summary>
        public List<EmbeddedPicture> Pictures { get; } = new();

        /// <summary>The lyrics frames of the ID3v2 tag, with the language and timing they state.</summary>
        public List<UnsynchronisedLyrics> UnsynchronisedLyrics { get; } = new();

        /// <inheritdoc cref="UnsynchronisedLyrics"/>
        public List<SynchronisedLyrics> SynchronisedLyrics { get; } = new();
    }

    /// <summary>ff_riff_info_conv, from libavformat/riff.c.</summary>
    /// <remarks>
    /// Two different codes both mean "track" - IPRT and ITRK - because the convention was never
    /// settled. Both are in ffmpeg's table and both are here.
    /// </remarks>
    private static readonly (string From, string To)[] RiffInfoConv =
    [
        ("IART", "artist"), ("ICMT", "comment"), ("ICOP", "copyright"), ("ICRD", "date"),
        ("IGNR", "genre"), ("ILNG", "language"), ("INAM", "title"), ("IPRD", "album"),
        ("IPRT", "track"), ("ITRK", "track"), ("ISFT", "encoder"), ("ISMP", "timecode"),
        ("ITCH", "encoded_by"),
    ];

    // =============================================================================================
    // Entry point
    // =============================================================================================

    /// <summary>
    /// Reads the tags from a RIFF/WAVE or AIFF file. Returns false when the stream is neither.
    /// </summary>
    public static bool TryRead(Stream stream, out RiffTags tags)
    {
        tags = new RiffTags();

        if (!stream.CanSeek || stream.Length < 12)
            return false;

        stream.Position = 0;
        Span<byte> header = stackalloc byte[12];
        if (!ReadExactly(stream, header))
            return false;

        string riff = Encoding.ASCII.GetString(header[..4]);
        string form = Encoding.ASCII.GetString(header[8..12]);

        var result = new RiffTags();

        if (riff == "RIFF" && form is "WAVE" or "wave")
        {
            WalkChunks(stream, result, bigEndian: false);
            ApplyConv(result, RiffInfoConv);
        }
        else if (riff == "FORM" && form is "AIFF" or "AIFC")
        {
            WalkChunks(stream, result, bigEndian: true);
        }
        else
        {
            return false;
        }

        tags = result;
        return true;
    }

    /// <summary>
    /// Walks the top-level chunks and dispatches the ones that carry metadata.
    /// </summary>
    private static void WalkChunks(Stream stream, RiffTags result, bool bigEndian)
    {
        while (stream.Position + 8 <= stream.Length)
        {
            long chunkStart = stream.Position;

            Span<byte> head = stackalloc byte[8];
            if (!ReadExactly(stream, head))
                return;

            string id = Encoding.ASCII.GetString(head[..4]);
            long size = bigEndian
                ? BinaryPrimitives.ReadUInt32BigEndian(head[4..])
                : BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);

            long bodyStart = chunkStart + 8;
            if (size < 0 || bodyStart + size > stream.Length)
                size = stream.Length - bodyStart;

            switch (id)
            {
                case "LIST":
                case "list":
                {
                    // A LIST names its own type in its first four bytes, and only INFO holds tags.
                    if (size >= 4)
                    {
                        Span<byte> listType = stackalloc byte[4];
                        if (ReadExactly(stream, listType) &&
                            Encoding.ASCII.GetString(listType) == "INFO")
                            FfReadRiffInfo(stream, size - 4, result);
                    }
                    break;
                }

                case "id3 ":
                case "ID3 ":
                {
                    // A whole ID3v2 tag inside a chunk - the same object a bare MP3 carries, read
                    // by the same translation.
                    if (Id3v2Metadata.TryRead(stream, out Id3v2Metadata.Id3Tags id3))
                    {
                        foreach ((string key, string value) in id3.Tags)
                            result.Tags.TryAdd(key, value);
                        result.AttachedPicture ??= id3.AttachedPicture;
                        result.AttachedPictureMimeType ??= id3.AttachedPictureMimeType;

                        if (result.PictureSummaries.Count == 0)

                            result.PictureSummaries.AddRange(id3.PictureSummaries);

                        // And the pictures themselves, so a read-modify-write of a WAV or AIFF
                        // puts back every picture it found rather than the first one called a
                        // front cover - the same addition as the ID3v2 and FLAC paths.
                        if (result.Pictures.Count == 0)
                            result.Pictures.AddRange(id3.Pictures);

                        if (result.UnsynchronisedLyrics.Count == 0)
                            result.UnsynchronisedLyrics.AddRange(id3.UnsynchronisedLyrics);
                        if (result.SynchronisedLyrics.Count == 0)
                            result.SynchronisedLyrics.AddRange(id3.SynchronisedLyrics);
                    }
                    break;
                }

                // AIFF's four metadata chunks. The keys are ffmpeg's: note that AUTH becomes
                // "author" and NOT "artist" - there is no AIFF conversion table, so an AIFF
                // carrying only an AUTH chunk reports an "author" tag and no artist at all. That
                // is ffmpeg's behaviour, and matching it matters more than improving on it.
                case "NAME":
                    GetMeta(stream, "title", size, result);
                    break;
                case "AUTH":
                    GetMeta(stream, "author", size, result);
                    break;
                case "(c) ":
                    GetMeta(stream, "copyright", size, result);
                    break;
                case "ANNO":
                    GetMeta(stream, "comment", size, result);
                    break;
            }

            // Always from this chunk's own start, and always over the pad byte. Both RIFF and AIFF
            // round an odd chunk up to an even boundary without counting the extra byte in the
            // size.
            stream.Position = bodyStart + size + (size & 1);
        }
    }

    /// <summary>
    /// ff_read_riff_info: the INFO sub-chunks, each a four-character code and a value.
    /// </summary>
    /// <remarks>
    /// A zero chunk code is skipped rather than stored, as in the C - it is padding, and a tag
    /// named with four NUL bytes is not a tag. The odd-size rounding is applied to the size before
    /// it is used, which is what ffmpeg's <c>chunk_size += (chunk_size &amp; 1)</c> does.
    /// </remarks>
    private static void FfReadRiffInfo(Stream stream, long size, RiffTags result)
    {
        long start = stream.Position;
        long end = start + size;

        while (stream.Position >= 0 && stream.Position <= end - 8)
        {
            long cur = stream.Position;

            Span<byte> head = stackalloc byte[8];
            if (!ReadExactly(stream, head))
                return;

            uint chunkCode = BinaryPrimitives.ReadUInt32LittleEndian(head[..4]);
            long chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);

            if (chunkSize > end || end - chunkSize < cur || chunkSize == uint.MaxValue)
                return;

            chunkSize += chunkSize & 1;

            if (chunkCode == 0)
            {
                if (chunkSize != 0)
                    stream.Position += chunkSize;
                else
                    return;         // zero code and zero size: nothing left to read
                continue;
            }

            // AV_WL32 into a four-byte buffer: the code is stored little-endian, so the four
            // characters come back out in file order.
            Span<byte> keyBytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(keyBytes, chunkCode);
            string key = Encoding.ASCII.GetString(keyBytes);

            byte[] value = new byte[chunkSize];
            if (!ReadExactly(stream, value))
                return;

            string text = Encoding.UTF8.GetString(value).TrimEnd('\0');
            if (text.Length > 0)
                result.Tags.TryAdd(key, text);
        }
    }

    /// <summary>get_meta: one AIFF chunk read whole as a NUL-terminated string.</summary>
    private static void GetMeta(Stream stream, string key, long size, RiffTags result)
    {
        if (size <= 0 || size > int.MaxValue)
            return;

        byte[] bytes = new byte[size];
        if (!ReadExactly(stream, bytes))
            return;

        string text = Encoding.UTF8.GetString(bytes).TrimEnd('\0');
        if (text.Length > 0)
            result.Tags.TryAdd(key, text);
    }

    private static void ApplyConv(RiffTags result, (string From, string To)[] table)
    {
        foreach ((string from, string to) in table)
        {
            if (!result.Tags.TryGetValue(from, out string? value))
                continue;

            result.Tags.Remove(from);
            result.Tags.TryAdd(to, value);
        }
    }

    private static bool ReadExactly(Stream stream, Span<byte> buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int got = stream.Read(buffer[read..]);
            if (got <= 0) return false;
            read += got;
        }
        return true;
    }
}
