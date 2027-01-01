// MediaKernel - DSF (DSD Stream File) demuxer.
//
// A translation of ffmpeg-master/libavformat/dsfdec.c. A DSF is three fixed-size chunks - DSD,
// fmt and data - with no sync words and nothing to resynchronise on, so as with APE the header
// arithmetic is the whole job.
//
// Two steps in that arithmetic change the output and are easy to read past:
//
//   * THE SAMPLE RATE FIELD IS A BIT RATE AND IS DIVIDED BY EIGHT. DSD is one bit per sample, so
//     the file states 2,822,400 for DSD64 and the stream that comes out is 352,800 Hz of bytes.
//     Taking the field at face value reports a rate eight times too high, and every duration,
//     timestamp and resampler decision downstream is then wrong by the same factor.
//
//   * BLOCK ALIGN IS PER CHANNEL IN THE FILE AND IS MULTIPLIED BY THE CHANNEL COUNT. Reading it
//     raw halves every packet on a stereo file, which does not fail - it just reads the second
//     channel's bytes as though they were the first channel's next block.
//
// And the bits-per-sample field is not a width: 1 means least-significant-bit-first and 8 means
// most-significant-bit-first, which selects which decoder runs.

using System;
using System.Buffers.Binary;
using System.IO;

namespace MediaKernel.Core.Demuxers;

/// <summary>
/// DSD Stream File. Fixed chunks, planar DSD payload.
/// </summary>
public sealed class DsfDemuxer
{
    /// <summary>The first chunk's declared size, which the probe requires exactly.</summary>
    private const long DsdChunkSize = 28;

    /// <summary>The <c>fmt</c> chunk's declared size.</summary>
    private const long FmtChunkSize = 52;

    /// <summary>
    /// Channel layouts by the file's channel-type field, as <c>dsf_channel_layout</c>.
    /// </summary>
    /// <remarks>
    /// Index 0 is unspecified, so the channel count comes from the separate count field instead.
    /// The rest are mono, stereo, 3.0, quad, 4.0, 5.0 and 5.1 — and when both fields are present
    /// and disagree the C refuses the file rather than preferring one.
    /// </remarks>
    private static ReadOnlySpan<int> LayoutChannelCounts => [0, 1, 2, 3, 4, 4, 5, 6];

    private readonly Stream stream;
    private readonly byte[] scratch = new byte[64];

    private long dataEnd;
    private long audioSize;
    private long dataSize;
    private long dataOffset;

    /// <summary>Where the samples begin and end, in bytes.</summary>
    public (long Start, long End) DataRegion => (dataOffset, dataEnd);

    private int channels;
    private int sampleRate;
    private int blockAlign;
    private bool lsbFirst;
    private long id3Position;

    public DsfDemuxer(Stream input) => stream = input;

    /// <summary>
    /// The codec id: planar DSD, least or most significant bit first.
    /// </summary>
    /// <remarks>
    /// A DSF is always planar — the interleaved variants exist for other containers — so only
    /// two of ffmpeg's four DSD decoders can be reached from here.
    /// </remarks>
    public string CodecId => lsbFirst ? "dsd_lsbf_planar" : "dsd_msbf_planar";

    /// <summary>Output sample rate: the file's DSD bit rate divided by eight.</summary>
    public int SampleRate => sampleRate;

    public int Channels => channels;

    /// <summary>Bytes per packet, already multiplied by the channel count.</summary>
    public int BlockAlign => blockAlign;

    /// <summary>Total samples per channel, from the declared audio size.</summary>
    public long Duration => channels > 0 ? audioSize / channels : 0;

    /// <summary>Absolute offset of the ID3v2 tag, or 0 when the file names none.</summary>
    /// <remarks>
    /// A DSF has no metadata chunk: the tags and the cover art are an ID3v2 tag at an absolute
    /// offset given in the header, which is the only place to look for them.
    /// </remarks>
    public long Id3Position => id3Position;

    /// <summary>
    /// <c>dsf_probe</c>: the <c>DSD </c> magic <i>and</i> a first chunk size of exactly 28.
    /// </summary>
    /// <remarks>
    /// Both conditions, because four bytes alone are too weak a signature — the same reason the
    /// WavPack and APE probes check a second field. A file that starts "DSD " and declares any
    /// other chunk size is not one of these.
    /// </remarks>
    public static int Probe(ReadOnlySpan<byte> header)
    {
        if (header.Length < 12)
            return 0;

        if (header[0] != (byte)'D' || header[1] != (byte)'S'
            || header[2] != (byte)'D' || header[3] != (byte)' ')
        {
            return 0;
        }

        return BinaryPrimitives.ReadInt64LittleEndian(header[4..]) == DsdChunkSize ? 100 : 0;
    }

    /// <summary>
    /// <c>dsf_read_header</c>: the DSD, fmt and data chunks.
    /// </summary>
    /// <remarks>
    /// Returns false rather than throwing on a malformed file, because this is reached from a
    /// probe chain where the next demuxer should get its turn.
    /// </remarks>
    public bool Initialize()
    {
        if (!Skip(4))
            return false;

        if (!ReadExactly(8) || BinaryPrimitives.ReadInt64LittleEndian(scratch) != DsdChunkSize)
            return false;

        if (!Skip(8))                                   // total file size
            return false;

        if (!ReadExactly(8))
            return false;

        id3Position = BinaryPrimitives.ReadInt64LittleEndian(scratch);

        // The C reads the ID3 tag here and then seeks back to 28. This port records the offset
        // and leaves the tag to the metadata reader, so the demuxer does not depend on it.
        if (!Seek(28))
            return false;

        // ── fmt chunk ──
        if (!ReadExactly(4) || scratch[0] != (byte)'f' || scratch[1] != (byte)'m'
            || scratch[2] != (byte)'t' || scratch[3] != (byte)' ')
        {
            return false;
        }

        if (!ReadExactly(8) || BinaryPrimitives.ReadInt64LittleEndian(scratch) != FmtChunkSize)
            return false;

        if (!ReadExactly(4) || BinaryPrimitives.ReadUInt32LittleEndian(scratch) != 1)
            return false;                               // format version

        if (!ReadExactly(4) || BinaryPrimitives.ReadUInt32LittleEndian(scratch) != 0)
            return false;                               // format id

        if (!ReadExactly(4))
            return false;

        uint channelType = BinaryPrimitives.ReadUInt32LittleEndian(scratch);
        int layoutChannels = channelType < (uint)LayoutChannelCounts.Length
            ? LayoutChannelCounts[(int)channelType]
            : 0;

        if (!ReadExactly(4))
            return false;

        int declaredChannels = (int)BinaryPrimitives.ReadUInt32LittleEndian(scratch);

        if (layoutChannels == 0)
        {
            channels = declaredChannels;
        }
        else if (declaredChannels != layoutChannels)
        {
            // The C refuses rather than preferring one of the two, and so does this: a file whose
            // own two statements disagree is not one to guess about.
            return false;
        }
        else
        {
            channels = layoutChannels;
        }

        if (channels <= 0 || channels > 8)
            return false;

        if (!ReadExactly(4))
            return false;

        // THE BIT RATE, DIVIDED BY EIGHT. DSD is one bit per sample and the stream that leaves
        // here is bytes, so DSD64's 2,822,400 becomes 352,800.
        sampleRate = (int)(BinaryPrimitives.ReadUInt32LittleEndian(scratch) / 8);

        if (sampleRate <= 0)
            return false;

        if (!ReadExactly(4))
            return false;

        // Not a width: 1 is least-significant-bit-first, 8 is most-significant-bit-first.
        switch (BinaryPrimitives.ReadUInt32LittleEndian(scratch))
        {
            case 1: lsbFirst = true; break;
            case 8: lsbFirst = false; break;
            default: return false;
        }

        if (!ReadExactly(8))
            return false;

        // The field is a sample count per channel; a byte holds eight samples.
        audioSize = BinaryPrimitives.ReadInt64LittleEndian(scratch) / 8 * channels;

        if (!ReadExactly(4))
            return false;

        blockAlign = (int)BinaryPrimitives.ReadUInt32LittleEndian(scratch);

        if (blockAlign <= 0 || blockAlign > int.MaxValue / channels)
            return false;

        // PER CHANNEL IN THE FILE. Without this every packet is a channel's worth short.
        blockAlign *= channels;

        if (!Skip(4))                                   // reserved
            return false;

        // ── data chunk ──
        long dataChunkStart = stream.Position;

        if (!ReadExactly(4) || scratch[0] != (byte)'d' || scratch[1] != (byte)'a'
            || scratch[2] != (byte)'t' || scratch[3] != (byte)'a')
        {
            return false;
        }

        if (!ReadExactly(8))
            return false;

        dataSize = BinaryPrimitives.ReadInt64LittleEndian(scratch) - 12;

        if (dataSize <= 0)
            return false;

        dataEnd = dataChunkStart + dataSize + 12;
        dataOffset = stream.Position;

        return true;
    }

    /// <summary>
    /// <c>dsf_read_packet</c>: one block, with the last one's padding stripped per channel.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Ordinary packets are <see cref="BlockAlign"/> bytes of planar DSD. <b>The last one is
    /// not.</b> When the data chunk is larger than the declared audio, the difference is padding
    /// that sits at the end of <i>each channel's</i> run rather than at the end of the chunk — so
    /// the final packet reads <c>packetSize / channels</c> from each channel in turn and skips
    /// <c>skipSize / channels</c> between them.
    /// </para>
    /// <para>
    /// Reading that last packet as a plain block does not fail: it appends a tail of padding to
    /// every channel, which decodes to whatever the padding bytes happen to mean. That is why the
    /// branch exists rather than being rounded away.
    /// </para>
    /// </remarks>
    public bool ReadPacket(ref byte[] buffer, out int length, out long pts, out int duration)
    {
        length = 0;
        pts = 0;
        duration = 0;

        long pos = stream.Position;

        if (pos >= dataEnd)
            return false;

        if (dataSize > audioSize && pos == dataEnd - blockAlign)
        {
            // The last packet, and the chunk carries padding.
            long dataPos = pos - dataOffset;
            long packetSize = audioSize - dataPos;
            long skipSize = dataSize - dataPos - packetSize;

            if (packetSize <= 0 || skipSize <= 0)
                return false;

            int perChannel = (int)(packetSize / channels);
            int skipPerChannel = (int)(skipSize / channels);

            EnsureCapacity(ref buffer, (int)packetSize);

            int at = 0;
            for (int ch = 0; ch < channels; ch++)
            {
                if (ReadUpTo(buffer, at, perChannel) < perChannel)
                    return false;

                at += perChannel;

                if (!Skip(skipPerChannel))
                    return false;
            }

            length = (int)packetSize;
            pts = dataPos / channels;
            duration = (int)(packetSize / channels);
            return true;
        }

        int want = (int)Math.Min(dataEnd - pos, blockAlign);
        EnsureCapacity(ref buffer, want);

        int got = ReadUpTo(buffer, 0, want);

        if (got <= 0)
            return false;

        length = got;
        pts = (pos - dataOffset) / channels;
        duration = blockAlign / channels;
        return true;
    }

    /// <summary>Rewinds to the first audio byte.</summary>
    public void Reset()
    {
        if (dataOffset > 0)
            stream.Position = dataOffset;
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
        if (count == 0) return true;
        if (count < 0) return false;

        if (stream.CanSeek)
        {
            long target = stream.Position + count;
            if (target > stream.Length) return false;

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

    private bool Seek(long position)
    {
        if (!stream.CanSeek)
            return false;

        if (position < 0 || position > stream.Length)
            return false;

        stream.Position = position;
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
