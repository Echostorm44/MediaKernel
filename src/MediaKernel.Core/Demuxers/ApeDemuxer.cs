// MediaKernel - Monkey's Audio (APE) demuxer.
//
// A translation of ffmpeg-master/libavformat/ape.c. An APE file is not a chain of
// self-describing blocks: the frames are located entirely through a seek table in the header, so
// unlike WavPack there is nothing in the audio data to resynchronise on. That makes the header
// arithmetic the whole job, and it is why this file is mostly reading fields in a fixed order.
//
// Two things here exist only because the decoder needs them, and both are easy to drop:
//
//   * A packet is NOT the bytes from the file. ffmpeg prepends eight bytes - the block count and
//     the bit offset - and `apedec.c` reads them straight back off the front of the packet. A
//     demuxer that hands over the frame bytes alone produces a decoder that reads a block count
//     out of the audio.
//   * The bit offset is real. A frame does not start on a byte boundary: the seek table points at
//     a 32-bit word, the true start is up to three bytes earlier, and the remainder is a bit count
//     the decoder has to skip. Rounding it away gives a decoder that is slightly wrong on every
//     frame rather than obviously broken on the first.

using System;
using System.Buffers.Binary;
using System.IO;

namespace MediaKernel.Core.Demuxers;

/// <summary>
/// One frame's extent, as <c>ape.c</c>'s <c>APEFrame</c>.
/// </summary>
/// <remarks>
/// The fields in declared order, before anything reads them. <see cref="Skip"/> is a bit count
/// after the header arithmetic is finished, and a byte count while it is being worked out — the C
/// reuses the field for both, and a port that renames it to one or the other has to pick a lie.
/// </remarks>
public struct ApeFrame
{
    /// <summary>Byte offset of the frame in the file.</summary>
    public long Pos;

    /// <summary>Bytes in the frame, rounded up to a multiple of four.</summary>
    public long Size;

    /// <summary>Blocks the frame decodes to.</summary>
    public int Nblocks;

    /// <summary>
    /// Bits to discard at the start, after <c>ape_read_header</c> has shifted it left by three
    /// for an old file. Before that it is the byte misalignment, 0 to 3.
    /// </summary>
    public int Skip;

    /// <summary>Presentation timestamp, in samples.</summary>
    public long Pts;
}

/// <summary>
/// Monkey's Audio. Frames located by a seek table, not by scanning.
/// </summary>
public sealed class ApeDemuxer
{
    /// <summary>The earliest and latest file formats this decoder handles.</summary>
    /// <remarks>
    /// ffmpeg's own bounds, and they are the reason a 3.80-or-older file is refused by name
    /// rather than decoded into noise.
    /// </remarks>
    public const int MinVersion = 3800;

    /// <inheritdoc cref="MinVersion"/>
    public const int MaxVersion = 3990;

    /// <summary>Bytes of codec private data: version, compression type and format flags.</summary>
    public const int ExtradataSize = 6;

    /// <summary>The eight bytes prepended to every packet for the decoder.</summary>
    /// <remarks>
    /// Block count then bit offset, both little-endian 32-bit. Named because the decoder reads
    /// them by the same constant, and the two must not drift apart.
    /// </remarks>
    public const int PacketPrefixSize = 8;

    // MAC_FORMAT_FLAG_*, kept with the C's names and values.
    private const int FormatFlag8Bit = 1;
    private const int FormatFlagHasPeakLevel = 4;
    private const int FormatFlag24Bit = 8;
    private const int FormatFlagHasSeekElements = 16;
    private const int FormatFlagCreateWavHeader = 32;

    private readonly Stream stream;
    private readonly byte[] scratch = new byte[64];

    // Derived fields.
    private uint junklength;
    private uint firstframe;
    private uint totalsamples;
    private int currentframe;
    private ApeFrame[] frames = [];

    // Descriptor block.
    private short fileversion;
    private uint descriptorlength;
    private uint headerlength;
    private uint seektablelength;
    private uint wavheaderlength;
    private uint wavtaillength;

    // Header block.
    private ushort compressiontype;
    private ushort formatflags;
    private uint blocksperframe;
    private uint finalframeblocks;
    private uint totalframes;
    private ushort bps;
    private ushort channels;
    private uint samplerate;

    public ApeDemuxer(Stream input) => stream = input;

    public string CodecId => "ape";

    public int SampleRate => (int)samplerate;

    public int Channels => channels;

    /// <summary>Bits per coded sample: 8, 16 or 24.</summary>
    public int BitsPerCodedSample => bps;

    /// <summary>Total samples per channel, which is the stream duration.</summary>
    public long Duration => totalframes == 0
        ? 0
        : ((long)(totalframes - 1) * blocksperframe) + finalframeblocks;

    /// <summary>Frames in the file, from the header rather than from counting.</summary>
    public int FrameCount => (int)totalframes;

    /// <summary>File format version, e.g. 3990 for v3.99.</summary>
    public int FileVersion => fileversion;

    /// <summary>Compression level: 1000 fast to 5000 insane.</summary>
    public int CompressionType => compressiontype;

    /// <summary>
    /// The six bytes <c>apedec.c</c> expects as extradata.
    /// </summary>
    /// <remarks>
    /// Little-endian version, compression type and format flags. ffmpeg carries these through
    /// <c>st->codecpar->extradata</c>, and the decoder cannot pick its entropy or predictor arm
    /// without them.
    /// </remarks>
    public byte[] Extradata { get; private set; } = [];

    /// <summary>Where the audio begins, in bytes.</summary>
    public long FirstFramePosition => frames.Length > 0 ? frames[0].Pos : 0;

    /// <summary>Where the last frame begins, by the seek table.</summary>
    public long LastFramePosition => frames.Length > 0 ? frames[^1].Pos : 0;

    /// <summary>
    /// <c>ape_probe</c>: the MAC magic and a version in range.
    /// </summary>
    /// <remarks>
    /// Returns the full score for a version this decoder handles and a quarter score otherwise,
    /// exactly as the C does — a file that is plainly APE but too old should still be identified
    /// as APE and then refused by name, rather than falling through to be guessed at by a
    /// frame-scanning probe.
    /// </remarks>
    public static int Probe(ReadOnlySpan<byte> header)
    {
        if (header.Length < 6)
            return 0;

        if (header[0] != (byte)'M' || header[1] != (byte)'A'
            || header[2] != (byte)'C' || header[3] != (byte)' ')
        {
            return 0;
        }

        int version = BinaryPrimitives.ReadUInt16LittleEndian(header[4..]);

        return version < MinVersion || version > MaxVersion ? 25 : 100;
    }

    /// <summary>
    /// <c>ape_read_header</c>: the descriptor, the header, and the seek table.
    /// </summary>
    /// <remarks>
    /// Returns false rather than throwing on a malformed file, because this is reached from a
    /// probe chain where the next demuxer should get its turn. Every refusal matches a check in
    /// the C; the ones that look paranoid are the ones the damaged samples in
    /// <c>TestMedia/ape/</c> actually trip.
    /// </remarks>
    public bool Initialize()
    {
        // Any leading junk, such as an ID3v2 tag, has already been skipped by the caller; the C
        // records wherever the stream now is, and every seek-table offset is relative to it.
        junklength = (uint)stream.Position;

        if (!ReadExactly(4) || scratch[0] != (byte)'M' || scratch[1] != (byte)'A'
            || scratch[2] != (byte)'C' || scratch[3] != (byte)' ')
        {
            return false;
        }

        if (!ReadExactly(2)) return false;
        fileversion = (short)BinaryPrimitives.ReadUInt16LittleEndian(scratch);

        if (fileversion < MinVersion || fileversion > MaxVersion)
            return false;

        if (fileversion >= 3980)
        {
            if (!ReadExactly(2)) return false;        // padding1
            if (!ReadExactly(4)) return false;
            descriptorlength = BinaryPrimitives.ReadUInt32LittleEndian(scratch);
            if (!ReadExactly(4)) return false;
            headerlength = BinaryPrimitives.ReadUInt32LittleEndian(scratch);
            if (!ReadExactly(4)) return false;
            seektablelength = BinaryPrimitives.ReadUInt32LittleEndian(scratch);
            if (!ReadExactly(4)) return false;
            wavheaderlength = BinaryPrimitives.ReadUInt32LittleEndian(scratch);
            if (!ReadExactly(4)) return false;        // audiodatalength
            if (!ReadExactly(4)) return false;        // audiodatalength_high
            if (!ReadExactly(4)) return false;
            wavtaillength = BinaryPrimitives.ReadUInt32LittleEndian(scratch);
            if (!ReadExactly(16)) return false;       // md5

            // Unknown bytes at the end of the descriptor, for future compatibility.
            if (descriptorlength > 52 && !Skip(descriptorlength - 52))
                return false;

            if (!ReadExactly(2)) return false;
            compressiontype = BinaryPrimitives.ReadUInt16LittleEndian(scratch);
            if (!ReadExactly(2)) return false;
            formatflags = BinaryPrimitives.ReadUInt16LittleEndian(scratch);
            if (!ReadExactly(4)) return false;
            blocksperframe = BinaryPrimitives.ReadUInt32LittleEndian(scratch);
            if (!ReadExactly(4)) return false;
            finalframeblocks = BinaryPrimitives.ReadUInt32LittleEndian(scratch);
            if (!ReadExactly(4)) return false;
            totalframes = BinaryPrimitives.ReadUInt32LittleEndian(scratch);
            if (!ReadExactly(2)) return false;
            bps = BinaryPrimitives.ReadUInt16LittleEndian(scratch);
            if (!ReadExactly(2)) return false;
            channels = BinaryPrimitives.ReadUInt16LittleEndian(scratch);
            if (!ReadExactly(4)) return false;
            samplerate = BinaryPrimitives.ReadUInt32LittleEndian(scratch);
        }
        else
        {
            // The pre-3980 layout: no descriptor, and the header is a different set of fields in
            // a different order. Not a subset of the one above.
            descriptorlength = 0;
            headerlength = 32;

            if (!ReadExactly(2)) return false;
            compressiontype = BinaryPrimitives.ReadUInt16LittleEndian(scratch);
            if (!ReadExactly(2)) return false;
            formatflags = BinaryPrimitives.ReadUInt16LittleEndian(scratch);
            if (!ReadExactly(2)) return false;
            channels = BinaryPrimitives.ReadUInt16LittleEndian(scratch);
            if (!ReadExactly(4)) return false;
            samplerate = BinaryPrimitives.ReadUInt32LittleEndian(scratch);
            if (!ReadExactly(4)) return false;
            wavheaderlength = BinaryPrimitives.ReadUInt32LittleEndian(scratch);
            if (!ReadExactly(4)) return false;
            wavtaillength = BinaryPrimitives.ReadUInt32LittleEndian(scratch);
            if (!ReadExactly(4)) return false;
            totalframes = BinaryPrimitives.ReadUInt32LittleEndian(scratch);
            if (!ReadExactly(4)) return false;
            finalframeblocks = BinaryPrimitives.ReadUInt32LittleEndian(scratch);

            if ((formatflags & FormatFlagHasPeakLevel) != 0)
            {
                if (!Skip(4)) return false;           // the peak level
                headerlength += 4;
            }

            if ((formatflags & FormatFlagHasSeekElements) != 0)
            {
                if (!ReadExactly(4)) return false;
                seektablelength = BinaryPrimitives.ReadUInt32LittleEndian(scratch);
                headerlength += 4;
                seektablelength *= sizeof(int);
            }
            else
            {
                seektablelength = totalframes * sizeof(int);
            }

            bps = (formatflags & FormatFlag8Bit) != 0 ? (ushort)8
                : (formatflags & FormatFlag24Bit) != 0 ? (ushort)24
                : (ushort)16;

            // The block count per frame is a property of the VERSION, and of the compression
            // level for one narrow range. These three constants are the format, not a heuristic.
            if (fileversion >= 3950)
                blocksperframe = 73728 * 4;
            else if (fileversion >= 3900 || (fileversion >= 3800 && compressiontype >= 4000))
                blocksperframe = 73728;
            else
                blocksperframe = 9216;

            // A stored wav header, which is skipped unless the flag says it was never stored.
            if ((formatflags & FormatFlagCreateWavHeader) == 0 && !Skip(wavheaderlength))
                return false;
        }

        if (totalframes == 0)
            return false;

        if (totalframes > int.MaxValue / 32)
            return false;

        // The check one of the damaged samples trips: a seek table with fewer entries than there
        // are frames cannot locate them, and believing it reads frames from arbitrary offsets.
        if (seektablelength / sizeof(uint) < totalframes)
            return false;

        frames = new ApeFrame[totalframes];

        firstframe = junklength + descriptorlength + headerlength + seektablelength
                   + wavheaderlength;

        if (fileversion < 3810)
            firstframe += totalframes;

        currentframe = 0;

        totalsamples = finalframeblocks;
        if (totalframes > 1)
            totalsamples += blocksperframe * (totalframes - 1);

        frames[0].Pos = firstframe;
        frames[0].Nblocks = (int)blocksperframe;
        frames[0].Skip = 0;

        if (!ReadExactly(4)) return false;            // seektable[0], which is not used

        for (uint i = 1; i < totalframes; i++)
        {
            if (!ReadExactly(4)) return false;        // "seektable truncated"

            uint entry = BinaryPrimitives.ReadUInt32LittleEndian(scratch);

            frames[i].Pos = entry + junklength;
            frames[i].Nblocks = (int)blocksperframe;
            frames[i - 1].Size = frames[i].Pos - frames[i - 1].Pos;

            // The misalignment of this frame against the first one. A frame begins at a 32-bit
            // word and the audio inside it does not.
            frames[i].Skip = (int)((frames[i].Pos - frames[0].Pos) & 3);
        }

        if (!Skip(seektablelength / sizeof(uint) - totalframes))
            return false;

        frames[totalframes - 1].Nblocks = (int)finalframeblocks;

        // The last frame's size comes from the file length, because no seek-table entry follows
        // it. Falling back to a guess when the length is unknown is the C's behaviour and not a
        // nicety: a non-seekable source has no length.
        long finalSize = 0;
        long fileSize = TryGetLength();

        if (fileSize > 0)
        {
            finalSize = fileSize - frames[totalframes - 1].Pos - wavtaillength;
            finalSize -= finalSize & 3;
        }

        if (fileSize <= 0 || finalSize <= 0)
            finalSize = (long)finalframeblocks * 8;

        frames[totalframes - 1].Size = finalSize;

        for (uint i = 0; i < totalframes; i++)
        {
            // Move the frame back onto its word boundary and lengthen it to match, so the whole
            // of it is read; the bits in front are discarded by the decoder, not here.
            if (frames[i].Skip != 0)
            {
                frames[i].Pos -= frames[i].Skip;
                frames[i].Size += frames[i].Skip;
            }

            if (frames[i].Size > int.MaxValue - 3)
                return false;

            frames[i].Size = (frames[i].Size + 3) & ~3L;
        }

        if (fileversion < 3810)
        {
            // An old file carries a bit offset per frame in a table of its own, after the seek
            // table. The skip becomes a bit count here, which is why the field cannot be named
            // for either unit.
            for (uint i = 0; i < totalframes; i++)
            {
                int bits = stream.ReadByte();
                if (bits < 0)
                    return false;                     // "bittable truncated"

                if (i != 0 && bits != 0)
                    frames[i - 1].Size += 4;

                frames[i].Skip <<= 3;
                frames[i].Skip += bits;
            }
        }

        long pts = 0;
        for (uint i = 0; i < totalframes; i++)
        {
            frames[i].Pts = pts;
            pts += blocksperframe;
        }

        Extradata = new byte[ExtradataSize];
        BinaryPrimitives.WriteUInt16LittleEndian(Extradata.AsSpan(0), (ushort)fileversion);
        BinaryPrimitives.WriteUInt16LittleEndian(Extradata.AsSpan(2), compressiontype);
        BinaryPrimitives.WriteUInt16LittleEndian(Extradata.AsSpan(4), formatflags);

        return true;
    }

    /// <summary>
    /// <c>ape_read_packet</c>: one frame, with the decoder's eight-byte prefix in front.
    /// </summary>
    /// <remarks>
    /// The buffer is the caller's and grows as needed, so a decode loop allocates nothing per
    /// packet. Returns false at the end of the stream; an invalid frame size advances past the
    /// frame and returns false for it, which is what the C does rather than abandoning the file.
    /// </remarks>
    public bool ReadPacket(ref byte[] buffer, out int length, out long pts, out int duration)
    {
        length = 0;
        pts = 0;
        duration = 0;

        if (currentframe >= totalframes)
            return false;

        long size = frames[currentframe].Size;

        if (size <= 0 || size > int.MaxValue - PacketPrefixSize)
        {
            currentframe++;
            return false;
        }

        int nblocks = currentframe == totalframes - 1
            ? (int)finalframeblocks
            : (int)blocksperframe;

        stream.Position = frames[currentframe].Pos;

        int needed = (int)size + PacketPrefixSize;
        EnsureCapacity(ref buffer, needed);

        // The prefix the decoder reads straight back off the front.
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0), nblocks);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4), frames[currentframe].Skip);

        int got = ReadUpTo(buffer, PacketPrefixSize, (int)size);

        if (got <= 0)
        {
            currentframe++;
            return false;
        }

        // The last packet is short when the file is: the C sets the packet size from what it
        // actually read rather than from what the table promised.
        length = got + PacketPrefixSize;
        pts = frames[currentframe].Pts;
        duration = nblocks;

        currentframe++;
        return true;
    }

    /// <summary>Rewinds to the first frame.</summary>
    public void Reset() => currentframe = 0;

    /// <summary>
    /// <c>ape_read_seek</c>: the frame containing a timestamp, and the timestamp it starts at.
    /// </summary>
    /// <remarks>
    /// A frame is the smallest seekable unit — 294,912 blocks at v3.95 and later, which is about
    /// 6.7 seconds at 44.1 kHz — so a seek lands at a frame boundary and the caller discards the
    /// remainder. The C does the same and leaves the fine positioning to the decoder's output.
    /// </remarks>
    public bool Seek(long timestamp, out long actualTimestamp)
    {
        actualTimestamp = 0;

        if (totalframes == 0 || blocksperframe == 0)
            return false;

        long index = timestamp / blocksperframe;

        if (index < 0)
            index = 0;
        if (index >= totalframes)
            index = totalframes - 1;

        currentframe = (int)index;
        actualTimestamp = frames[index].Pts;
        return true;
    }

    private long TryGetLength()
    {
        try
        {
            return stream.CanSeek ? stream.Length : 0;
        }
        catch (NotSupportedException)
        {
            return 0;
        }
    }

    private bool ReadExactly(int count)
    {
        int got = 0;

        while (got < count)
        {
            int n = stream.Read(scratch, got, count - got);
            if (n <= 0) return false;
            got += n;
        }

        return true;
    }

    /// <summary>Reads up to <paramref name="count"/> bytes, returning how many arrived.</summary>
    /// <remarks>
    /// Up to, not exactly: the final frame of a file whose length disagrees with its seek table is
    /// legitimately short, and the C takes what it gets. A stream that returns a partial read
    /// without being at the end is still handled, because the loop continues until it returns 0.
    /// </remarks>
    private int ReadUpTo(byte[] buffer, int offset, int count)
    {
        int got = 0;

        while (got < count)
        {
            int n = stream.Read(buffer, offset + got, count - got);
            if (n <= 0) break;
            got += n;
        }

        return got;
    }

    private bool Skip(long count)
    {
        if (count == 0)
            return true;

        if (count < 0)
            return false;

        if (stream.CanSeek)
        {
            long target = stream.Position + count;
            if (target > stream.Length)
                return false;

            stream.Position = target;
            return true;
        }

        while (count > 0)
        {
            int chunk = (int)Math.Min(count, scratch.Length);
            int n = stream.Read(scratch, 0, chunk);
            if (n <= 0) return false;
            count -= n;
        }

        return true;
    }

    private static void EnsureCapacity(ref byte[] buffer, int needed)
    {
        if (buffer.Length >= needed)
            return;

        int size = Math.Max(buffer.Length == 0 ? 4096 : buffer.Length, 1);
        while (size < needed)
            size *= 2;

        buffer = new byte[size];
    }
}
