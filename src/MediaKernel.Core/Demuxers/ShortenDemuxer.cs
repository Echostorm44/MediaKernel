// Raw Shorten (.shn): libavformat/shortendec.c.
//
// FFmpeg's demuxer for this format is a pure passthrough - ff_raw_audio_read_header and
// ff_raw_read_partial_packet - because a Shorten file has no framing at all. There is one
// 'ajkg' magic at the front and then an unbroken Rice-coded bitstream, so there is no packet
// boundary a demuxer could find and nothing useful it could do but hand over bytes.
//
// This one does slightly more than FFmpeg's, for one reason: this pipeline asks a source for its
// sample rate and channel count before any sample is decoded, and FFmpeg's raw demuxer answers
// with an OPTION whose default is 44100 - the decoder corrects it later. Guessing 44100 here
// would make every .shn at another rate play at the wrong speed until the first frame came out,
// so the header is parsed read-only to answer the question properly and the stream is then
// rewound to zero. The decoder re-reads the same header, exactly as it does under FFmpeg.

using System;
using System.IO;
using MediaKernel.Core.Codecs.Audio.Shorten;

namespace MediaKernel.Core.Demuxers;

/// <summary>A raw Shorten stream.</summary>
public sealed class ShortenDemuxer : IDisposable
{
    /// <summary>
    /// How many bytes each packet carries. A Shorten file has no frames, so this is a choice
    /// the reader makes rather than one the file states; it only has to be large enough that the
    /// decoder's own buffer fills promptly and small enough to stay in cache.
    /// </summary>
    private const int PacketBytes = 16384;

    private readonly Stream stream;
    private readonly byte[] buffer = new byte[PacketBytes];
    private bool disposed;
    private long position;

    public ShortenDemuxer(Stream stream) =>
        this.stream = stream ?? throw new ArgumentNullException(nameof(stream));

    public int SampleRate { get; private set; }

    public int ChannelCount { get; private set; }

    /// <summary>
    /// Always zero, as ffprobe reports for a Shorten file: nothing in the stream says how many
    /// samples it holds, and there is no frame to count without decoding the whole file.
    /// </summary>
    public TimeSpan Duration => TimeSpan.Zero;

    public string Codec => "shorten";

    /// <summary>
    /// <c>shn_probe</c>: the magic, then the three header fields that must be in range.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The magic alone is four bytes and would be enough to recognise the format, but the C goes
    /// on to Rice-decode the sample type, the channel count and the block size and to range-check
    /// all three - so a file that merely begins "ajkg" does not score. The Rice parameters
    /// themselves are read for version &gt; 0 and rejected over 31.
    /// </para>
    /// <para>
    /// <b>The accepted sample types are 2, 3 and 5</b> - U8, S16HL and S16LH. The other three the
    /// format defines are the ones the decoder cannot handle, so the probe declines them here
    /// rather than detecting a file that would then fail to decode.
    /// </para>
    /// </remarks>
    public static int ShnProbe(ReadOnlySpan<byte> p)
    {
        if (p.Length < 8)
            return 0;

        // AV_RB32(p->buf) != 0x616a6b67 - 'ajkg', big-endian.
        if (((uint)p[0] << 24 | (uint)p[1] << 16 | (uint)p[2] << 8 | p[3]) != 0x616A6B67u)
            return 0;

        int version = p[4];
        var reader = new ShortenBitReader(p.Slice(5));

        int internalFtype, channels, blocksize;

        if (version == 0)
        {
            internalFtype = reader.GetUnsignedRice(4);
            channels = reader.GetUnsignedRice(0);
            blocksize = 256;
        }
        else
        {
            int k = reader.GetUnsignedRice(2);
            if ((uint)k > 31u) return 0;
            internalFtype = reader.GetUnsignedRice(k);

            k = reader.GetUnsignedRice(2);
            if ((uint)k > 31u) return 0;
            channels = reader.GetUnsignedRice(k);

            k = reader.GetUnsignedRice(2);
            if ((uint)k > 31u) return 0;
            blocksize = reader.GetUnsignedRice(k);
        }

        if (internalFtype != 2 && internalFtype != 3 && internalFtype != 5)
            return 0;
        if (channels < 1 || channels > 8)
            return 0;
        if (blocksize < 1 || blocksize > 65535)
            return 0;

        return AvprobeScoreExtension + 1;
    }

    /// <summary><c>AVPROBE_SCORE_EXTENSION</c>.</summary>
    public const int AvprobeScoreExtension = 50;

    /// <summary>
    /// Reads the rate and channel count out of the header, then rewinds so the decoder sees the
    /// stream from byte zero.
    /// </summary>
    public bool Parse()
    {
        if (!stream.CanSeek)
        {
            // Without a rewind the header cannot be read twice, and the decoder needs it. A
            // socket-backed .shn is not a case that arises - the format is a file format - and
            // guessing a rate would be worse than saying so.
            throw new NotSupportedException(
                "shorten: the stream cannot seek, so its header cannot be read before being "
              + "handed to the decoder. Buffer the file first.");
        }

        long start = stream.Position;

        // Enough for the magic, the parameters and the verbatim RIFF/AIFF header. The format
        // caps the verbatim header at just under 16 KiB.
        var head = new byte[24576];
        int got = stream.Read(head, 0, head.Length);
        stream.Position = start;

        if (got < 8)
            return false;

        var probeDecoder = new ShortenDecoder();
        var reader = new ShortenBitReader(head.AsSpan(0, got));
        probeDecoder.ReadHeader(ref reader);

        SampleRate = probeDecoder.SampleRate;
        ChannelCount = probeDecoder.Channels;

        return SampleRate > 0 && ChannelCount > 0;
    }

    /// <summary>
    /// <c>ff_raw_read_partial_packet</c>: the next chunk of the bitstream, with no timestamp.
    /// </summary>
    public DemuxerPacket? ReadFrame()
    {
        int got = stream.Read(buffer, 0, PacketBytes);
        if (got <= 0)
            return null;

        // AVFMT_NOTIMESTAMPS. A Shorten packet is a slice of a bitstream and belongs to no
        // particular sample position - the decoder's own running clock times the frames - so
        // only the first packet carries a timestamp, and it is zero because that is where the
        // stream starts. Giving every packet a timestamp would claim a sample position this
        // demuxer cannot know.
        var packet = new DemuxerPacket(
            trackId: 0,
            presentationTimestamp: position == 0 ? 0 : FormatSeek.NoTimestamp,
            decodeTimestamp: position == 0 ? 0 : FormatSeek.NoTimestamp,
            duration: 0,
            isKeyframe: position == 0,
            data: buffer.AsMemory(0, got));

        position += got;
        return packet;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        stream.Dispose();
    }
}
