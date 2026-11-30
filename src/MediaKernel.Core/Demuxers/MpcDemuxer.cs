// MediaKernel - Musepack SV7 demuxer.
//
// A translation of ffmpeg-master/libavformat/mpc.c. SV7 is the one format in this tree whose
// frames are not byte-aligned at all: each frame begins with a 20-bit length at a running BIT
// offset, and the next frame starts wherever the previous one ended - part way into a byte, and
// usually part way into the 32-bit word the reader has already consumed.
//
// Three consequences, and all three are load-bearing:
//
//   * THE LENGTH IS READ ACROSS A WORD BOUNDARY when the bit offset is past 12. The C reads one
//     little-endian 32-bit word and shifts, or two words and combines them, depending on where in
//     the byte it starts. There is no byte-aligned path to fall back on.
//
//   * THE READER SEEKS BACK FOUR BYTES after a frame whose end is not word-aligned, because the
//     next frame's first bits live in the word just consumed. Without that the stream advances one
//     word too far per frame and every frame after the first is garbage.
//
//   * A PACKET CARRIES ITS BIT OFFSET, in four bytes prepended exactly as the APE demuxer does.
//     `mpc7.c` reads them straight back off the front, so a demuxer that hands over the frame
//     alone gives the decoder a bit offset taken from the audio.
//
// The size is rounded up to whole 32-bit words - `((size2 + curbits + 31) & ~31) >> 3` - so a
// packet routinely contains bits belonging to the next frame. That is not slack to trim: the
// decoder needs them, and the offset tells it where its own data starts.

using System;
using System.Buffers.Binary;
using System.IO;

namespace MediaKernel.Core.Demuxers;

/// <summary>
/// One SV7 frame's position, as <c>mpc.c</c>'s <c>MPCFrame</c>.
/// </summary>
public struct MpcFrame
{
    /// <summary>Byte offset of the 32-bit word the frame's length starts in.</summary>
    public long Pos;

    /// <summary>Bytes to read, rounded up to whole 32-bit words.</summary>
    public int Size;

    /// <summary>Bit offset into the first byte, 0 to 31.</summary>
    public int Skip;
}

/// <summary>
/// Musepack SV7. Bit-aligned frames located by walking, with positions remembered as they are seen.
/// </summary>
public sealed class MpcDemuxer
{
    /// <summary>Samples per frame: 32 bands of 36 samples.</summary>
    public const int FrameSize = 1152;

    /// <summary>
    /// Frames of decoder latency, which a seek must start before its target.
    /// </summary>
    /// <remarks>
    /// The synthesis filterbank and the delta-coded scale factors both carry state, so a frame
    /// decoded cold is not the frame decoded in sequence. ffmpeg backs up by this much and
    /// discards; a seek that lands exactly on the target produces a frame built from no history.
    /// </remarks>
    public const int DelayFrames = 32;

    /// <summary>Bytes of codec private data the decoder needs.</summary>
    public const int ExtradataSize = 16;

    /// <summary>The four bytes prepended to every packet for the decoder.</summary>
    public const int PacketPrefixSize = 4;

    /// <summary>
    /// The four sample rates SV7 can state, indexed by two bits of the extradata.
    /// </summary>
    /// <remarks>
    /// 37800 and 32000 are in there because Musepack came out of MPEG audio layer II, which has
    /// the same table — it is not a general rate field and a file cannot state anything else.
    /// </remarks>
    private static ReadOnlySpan<int> Rates => [44100, 48000, 37800, 32000];

    private readonly Stream stream;
    private readonly byte[] scratch = new byte[16];

    private int version;
    private uint frameCount;
    private uint currentFrame;
    private long lastFrame;
    private int currentBits;
    private uint framesNoted;
    private MpcFrame[] frames = [];
    private int sampleRate;

    public MpcDemuxer(Stream input) => stream = input;

    public string CodecId => "musepack7";

    public int SampleRate => sampleRate;

    /// <summary>Always two: SV7 is stereo only, mid-side or not.</summary>
    public int Channels => 2;

    public int BitsPerCodedSample => 16;

    /// <summary>Frames in the file, from the header.</summary>
    public long FrameCount => frameCount;

    /// <summary>Total samples per channel.</summary>
    public long Duration => (long)frameCount * FrameSize;

    /// <summary>Stream version: 0x07 or 0x17.</summary>
    public int Version => version;

    /// <summary>
    /// The sixteen bytes <c>mpc7_decode_init</c> reads, straight from the file.
    /// </summary>
    public byte[] Extradata { get; private set; } = [];

    /// <summary>
    /// <c>mpc_probe</c>: the <c>MP+</c> magic and a stream version of 7 or 0x17.
    /// </summary>
    /// <remarks>
    /// Distinct from SV8's <c>MPCK</c>, so the two Musepack demuxers cannot claim each other's
    /// files. The version byte is checked here as well as in the header, which is what keeps an
    /// SV6-or-older file from being claimed and then refused.
    /// </remarks>
    public static int Probe(ReadOnlySpan<byte> header)
    {
        if (header.Length < 4)
            return 0;

        if (header[0] != (byte)'M' || header[1] != (byte)'P' || header[2] != (byte)'+')
            return 0;

        return header[3] is 0x17 or 0x07 ? 100 : 0;
    }

    /// <summary>
    /// <c>mpc_read_header</c>: the magic, the version, the frame count and sixteen bytes of config.
    /// </summary>
    public bool Initialize()
    {
        if (!ReadExactly(3) || scratch[0] != (byte)'M' || scratch[1] != (byte)'P'
            || scratch[2] != (byte)'+')
        {
            return false;
        }

        int next = stream.ReadByte();
        if (next < 0)
            return false;

        version = next;

        if (version != 0x07 && version != 0x17)
            return false;

        if (!ReadExactly(4))
            return false;

        frameCount = BinaryPrimitives.ReadUInt32LittleEndian(scratch);

        if (frameCount > int.MaxValue / 16)
            return false;

        currentFrame = 0;

        // -1 rather than 0: the "is this the frame after the last one I read" test below must be
        // false for frame 0, and 0 - 1 is what makes it so.
        lastFrame = -1;

        // The first frame's length starts eight bits into its word, after the header byte the
        // extradata read leaves behind. Not zero.
        currentBits = 8;
        framesNoted = 0;

        frames = frameCount > 0 ? new MpcFrame[frameCount] : [];

        Extradata = new byte[ExtradataSize];
        if (!ReadExactly(ExtradataSize))
            return false;

        Array.Copy(scratch, Extradata, ExtradataSize);

        sampleRate = Rates[Extradata[2] & 3];

        return true;
    }

    /// <summary>
    /// <c>mpc_read_packet</c>: one bit-aligned frame, with its bit offset in front.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The length is twenty bits at <see cref="currentBits"/> into the current word, read as one
    /// little-endian word when the offset is 12 or less and as two combined when it is more.
    /// Then the byte count is rounded up to whole words, which means the packet carries bits
    /// belonging to the next frame — and the four-byte prefix tells the decoder where its own
    /// data begins.
    /// </para>
    /// <para>
    /// <b>The seek back by four bytes is not an optimisation.</b> When a frame does not end on a
    /// word boundary the next frame's first bits are in the word just read, so the stream has to
    /// be rewound by one word before the next call. Leaving it out advances a word too far per
    /// frame, and every frame after the first decodes to noise.
    /// </para>
    /// </remarks>
    public bool ReadPacket(ref byte[] buffer, out int length, out long pts, out int duration)
    {
        length = 0;
        pts = 0;
        duration = 0;

        if (currentFrame >= frameCount && frameCount != 0)
            return false;

        uint current = currentFrame;

        // A seek leaves the stream somewhere else; re-position and restore the bit offset.
        if (currentFrame != lastFrame + 1)
        {
            if (currentFrame >= (uint)frames.Length)
                return false;

            stream.Position = frames[currentFrame].Pos;
            currentBits = frames[currentFrame].Skip;
        }

        lastFrame = currentFrame;
        currentFrame++;

        int bits = currentBits;
        long pos = stream.Position;

        if (!ReadExactly(4))
            return false;

        uint word = BinaryPrimitives.ReadUInt32LittleEndian(scratch);
        int size20;

        if (bits <= 12)
        {
            size20 = (int)((word >> (12 - bits)) & 0xFFFFF);
        }
        else
        {
            // The length straddles two words. The C reads the second one here and shifts both.
            if (!ReadExactly(4))
                return false;

            uint second = BinaryPrimitives.ReadUInt32LittleEndian(scratch);
            size20 = (int)(((word << (bits - 12)) | (second >> (44 - bits))) & 0xFFFFF);
        }

        bits += 20;
        stream.Position = pos;

        // Whole 32-bit words, which is why a packet overruns its own frame.
        int size = ((size20 + bits + 31) & ~31) >> 3;

        if (size <= 0 || size > int.MaxValue - PacketPrefixSize)
            return false;

        // Positions are remembered as frames are first seen, which is what makes a later seek
        // possible at all - there is no seek table in an SV7 file.
        if (current == framesNoted && frameCount != 0 && current < (uint)frames.Length)
        {
            frames[current].Pos = pos;
            frames[current].Size = size;
            frames[current].Skip = bits - 20;
            framesNoted++;
        }

        currentBits = (bits + size20) & 0x1F;

        EnsureCapacity(ref buffer, size + PacketPrefixSize);

        // The prefix mpc7.c reads back: the bit offset, then whether this is past the last frame.
        buffer[0] = (byte)bits;
        buffer[1] = (byte)((currentFrame > frameCount && frameCount != 0) ? 1 : 0);
        buffer[2] = 0;
        buffer[3] = 0;

        int got = ReadUpTo(buffer, PacketPrefixSize, size);

        // Back one word when the frame did not end on a boundary: the next frame starts inside
        // the word just consumed.
        if (currentBits != 0)
            stream.Position -= 4;

        if (got < size)
            return false;

        length = got + PacketPrefixSize;
        pts = current;
        duration = 1;                       // one frame, in the frame-indexed timebase
        return true;
    }

    /// <summary>Rewinds to the first frame.</summary>
    public void Reset()
    {
        currentFrame = 0;
        lastFrame = -1;
        currentBits = 8;
    }

    /// <summary>
    /// <c>mpc_read_seek</c>: to a frame, through the positions seen so far.
    /// </summary>
    /// <remarks>
    /// <para>
    /// There is no seek table in an SV7 file, so the only positions known are the ones already
    /// walked past. A seek beyond them reads forward from the furthest known frame, which is slow
    /// and is what the format allows.
    /// </para>
    /// <para>
    /// The target is <see cref="DelayFrames"/> frames early on purpose: both the synthesis
    /// filterbank and SV7's delta-coded scale factors carry state across frames, so the caller
    /// has to decode into the position rather than at it.
    /// </para>
    /// </remarks>
    public bool Seek(long frame, out long actualFrame)
    {
        actualFrame = 0;

        if (frame < 0 || (frameCount != 0 && frame >= frameCount))
            return false;

        long target = Math.Max(frame - DelayFrames, 0);

        // The furthest position known, which may be short of the target.
        uint start = framesNoted > 0 ? Math.Min((uint)target, framesNoted - 1) : 0;

        currentFrame = start;
        lastFrame = -1;                     // force the re-position in ReadPacket
        actualFrame = start;
        return true;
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
