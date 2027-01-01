using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MediaKernel.Core.Metadata;

/// <summary>
/// A short digest of a file's coded audio that no edit to its tags, pictures or padding changes.
/// </summary>
/// <remarks>
/// <para>
/// VERSION 1, IN FULL, so that anything can compute it. The first eight bytes, read as a
/// little-endian integer, of SHA-256 over:
/// </para>
/// <list type="number">
/// <item>the ASCII text <c>mk-audio-digest-1</c>, a line feed, the codec's name as
/// <see cref="ScannedTrack.CodecId"/> spells it, and a line feed;</item>
/// <item>the length of the audio in bytes, as a little-endian 64-bit integer;</item>
/// <item>all of the audio when it is no longer than three windows of 65,536 bytes, and otherwise
/// the first window, the one that begins at half the length rounded down, and the last.</item>
/// </list>
/// <para>
/// A digest of zero is stored as one, because zero means that there is none.
/// </para>
/// <para>
/// THE AUDIO is the coded packets of the first audio track laid end to end, without the frame that
/// holds an MP3's Xing header, and it ends where the trailing tags begin: ffmpeg fills up a last
/// frame that was cut short with the bytes of the tag behind it, and those are not audio. Some
/// containers differ. In Monkey's Audio, Musepack, Shorten and
/// ASF it is the region of the file that holds the packets, framing and all. In DSF it is the data
/// chunk. And Ogg, whose packets cannot be counted without reading them all, uses the bodies of its
/// pages: the length is that of the file from the first data page on, the windows are the first
/// 65,536 body bytes, the first of the pages that begin in the 131,072 bytes from half way, and the
/// last of the pages that begin in the final 131,072; a file no longer than three windows is taken
/// whole.
/// </para>
/// <para>
/// THE MIDDLE AND THE LENGTH ARE THERE FOR SILENCE. The start and end alone are a third of a second
/// each of CD audio in a WAV, and two tracks of one album that both begin and end in digital
/// silence would have been the same track.
/// </para>
/// <para>
/// It is a name and not a proof: audio that differs only between the windows has the same one.
/// Changing the levels of a file, which rewrites every frame, changes it.
/// </para>
/// </remarks>
public static class AudioDigest
{
    /// <summary>The definition in use. A digest is comparable only with one of the same version.</summary>
    public const int Version = 1;

    internal const int Window = 65_536;

    /// <summary>The digest of a payload given its length and a way to read any part of it.</summary>
    internal static ulong Compute(string codecId, long length, Action<long, Memory<byte>> read)
    {
        if (length <= 0)
            return 0;

        using IncrementalHash hash = Begin(codecId, length);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(3 * Window);

        try
        {
            if (length <= 3 * Window)
            {
                read(0, buffer.AsMemory(0, (int)length));
                hash.AppendData(buffer, 0, (int)length);
            }
            else
            {
                foreach (long at in (ReadOnlySpan<long>)[0, length / 2, length - Window])
                {
                    read(at, buffer.AsMemory(0, Window));
                    hash.AppendData(buffer, 0, Window);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return End(hash);
    }

    /// <summary>The digest of one region of a file.</summary>
    internal static ulong OfRegion(string codecId, Stream stream, long start, long end) =>
        Compute(codecId, Math.Min(end, stream.Length) - start, (at, buffer) =>
        {
            stream.Position = start + at;
            stream.ReadExactly(buffer.Span);
        });

    /// <summary>The digest of samples that lie anywhere in a file, in their order.</summary>
    internal static ulong OfSamples(string codecId, Stream stream, long[] offsets, uint[] sizes)
    {
        int count = Math.Min(offsets.Length, sizes.Length);
        long[] starts = new long[count + 1];

        for (int i = 0; i < count; i++)
            starts[i + 1] = starts[i] + sizes[i];

        return Compute(codecId, starts[count], (at, buffer) =>
        {
            int sample = Array.BinarySearch(starts, at);

            // Between two starts is inside the sample before; on one, past any empty samples there.
            if (sample < 0)
                sample = ~sample - 1;

            Span<byte> left = buffer.Span;

            for (; left.Length > 0; sample++)
            {
                long skip = at - starts[sample];
                int take = (int)Math.Min(left.Length, sizes[sample] - skip);

                if (take <= 0)
                    continue;

                stream.Position = offsets[sample] + skip;
                stream.ReadExactly(left[..take]);
                left = left[take..];
                at += take;
            }
        });
    }

    /// <summary>The digest of an Ogg stream from its first data page.</summary>
    internal static ulong OfOggPages(string codecId, Stream stream, long start)
    {
        long length = stream.Length - start;
        if (length <= 0)
            return 0;

        using IncrementalHash hash = Begin(codecId, length);

        if (length <= 3 * Window)
        {
            hash.AppendData(PageBodies(stream, start, stream.Length));
        }
        else
        {
            byte[] first = PageBodies(stream, start, start + 2 * Window);
            byte[] middle = PageBodies(stream, start + length / 2, start + length / 2 + 2 * Window);
            byte[] last = PageBodies(stream, stream.Length - 2 * Window, stream.Length);

            hash.AppendData(first.AsSpan(0, Math.Min(Window, first.Length)));
            hash.AppendData(middle.AsSpan(0, Math.Min(Window, middle.Length)));
            hash.AppendData(last.AsSpan(Math.Max(0, last.Length - Window)));
        }

        return End(hash);
    }

    /// <summary>The bodies of the pages that begin in a range, end to end.</summary>
    private static byte[] PageBodies(Stream stream, long from, long to)
    {
        // A page is at most 65,307 bytes, so one that begins in the range ends within this.
        const int LongestPage = 27 + 255 + 255 * 255;
        int span = (int)Math.Min(stream.Length - from, to - from + LongestPage + 4);
        byte[] bytes = new byte[span];
        stream.Position = from;
        stream.ReadExactly(bytes);

        bool endsFile = from + span == stream.Length;
        var bodies = new MemoryStream();
        int at = 0;
        bool chained = false;

        while (at < to - from)
        {
            // The first page has to lead to another, or to the end of the file: four letters alone
            // turn up inside a page.
            if (PageLength(bytes.AsSpan(at)) is int page && at + page <= span
                && (chained || (at + page == span && endsFile) || IsPage(bytes.AsSpan(at + page))))
            {
                int header = 27 + bytes[at + 26];
                bodies.Write(bytes, at + header, page - header);
                at += page;
                chained = true;
                continue;
            }

            chained = false;
            at++;
        }

        return bodies.ToArray();
    }

    private static bool IsPage(ReadOnlySpan<byte> bytes) => bytes.StartsWith("OggS"u8);

    private static int? PageLength(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 27 || !IsPage(bytes) || bytes[4] != 0 || bytes.Length < 27 + bytes[26])
            return null;

        int length = 27 + bytes[26];
        foreach (byte segment in bytes.Slice(27, bytes[26]))
            length += segment;

        return length;
    }

    private static IncrementalHash Begin(string codecId, long length)
    {
        IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.ASCII.GetBytes($"mk-audio-digest-{Version}\n{codecId}\n"));

        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, length);
        hash.AppendData(bytes);
        return hash;
    }

    private static ulong End(IncrementalHash hash) =>
        Math.Max(1, BinaryPrimitives.ReadUInt64LittleEndian(hash.GetHashAndReset()));
}
