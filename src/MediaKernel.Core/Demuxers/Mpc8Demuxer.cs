// MediaKernel - Musepack SV8 demuxer.
//
// A translation of ffmpeg-master/libavformat/mpc8.c. SV8 shares its magic prefix with nothing and
// its structure with nothing else in Musepack: where SV7 is a fixed header followed by frames
// whose lengths are packed at bit offsets, SV8 is a CHUNKED container - a two-byte uppercase tag,
// a variable-length size, and a payload - which is why these are two demuxers and not one with a
// version switch.
//
// Three things in here are easy to get wrong and silent when you do:
//
//   * THERE ARE TWO DIFFERENT VARIABLE-LENGTH INTEGER READERS in the C and they do not return the
//     same number. The probe's bs_get_v returns `v - br`, subtracting the count of bytes it just
//     consumed; the chunk header's ffio_read_varlen returns a plain `v`. They agree on the
//     PAYLOAD size only because the chunk header separately subtracts the header length it read.
//     Using one where the other belongs shifts every chunk boundary by a few bytes.
//
//   * SV8 IS NOT STEREO AND ITS FRAMES ARE NOT 1,152 SAMPLES. Channels are
//     `(extradata[1] >> 4) + 1`, up to sixteen, and the frame size is
//     `1152 << ((extradata[1] & 3) * 2)` - so 1,152, 4,608, 18,432 or 73,728. Assuming SV7's
//     fixed stereo 1,152 reads a plausible duration off a file whose real one is 64x different.
//
//   * AN APE TAG AT THE END OF THE FILE LOOKS LIKE CHUNKS. The C finds where it starts and stops
//     returning packets there; without that the tag's bytes are handed to the decoder as audio.

using System;
using System.IO;
using MediaKernel.Core.Codecs.MpegVideo;
using MediaKernel.Core.Metadata;

namespace MediaKernel.Core.Demuxers;

/// <summary>
/// Musepack SV8, translated from <c>libavformat/mpc8.c</c>.
/// </summary>
public sealed class Mpc8Demuxer
{
    /// <summary>Bytes of codec private data the decoder needs.</summary>
    public const int ExtradataSize = 2;

    /// <summary>The base frame size, before the extradata's shift.</summary>
    public const int BaseFrameSize = 1152;

    /// <summary>
    /// The sample rates SV8 can state, indexed by the top three bits of the first extradata byte.
    /// </summary>
    /// <remarks>
    /// Four real rates and four reserved slots. The reserved ones are -1 in the C and a file
    /// naming one is refused rather than defaulted, because every other field would then be
    /// interpreted against a rate that does not exist.
    /// </remarks>
    private static ReadOnlySpan<int> Rates => [44100, 48000, 37800, 32000, -1, -1, -1, -1];

    // Chunk tags, stored little-endian as two ASCII letters.
    private const int TagStreamHeader = 'S' | ('H' << 8);
    private const int TagStreamEnd = 'S' | ('E' << 8);
    private const int TagAudioPacket = 'A' | ('P' << 8);
    private const int TagSeekTableOffset = 'S' | ('O' << 8);
    private const int TagSeekTable = 'S' | ('T' << 8);

    private readonly Stream stream;

    private long headerPosition;
    private long apeTagStart;
    private long totalSamples;
    private int version;
    private int sampleRate;
    private int channels;
    private int frameSize;
    private long framesEmitted;
    private readonly List<(long Position, long Timestamp)> index = [];

    public Mpc8Demuxer(Stream input) => stream = input;

    public string CodecId => "musepack8";

    public int SampleRate => sampleRate;

    public int Channels => channels;

    public int BitsPerCodedSample => 16;

    /// <summary>Samples per channel in one frame: 1,152 shifted by the extradata's block power.</summary>
    public int FrameSize => frameSize;

    /// <summary>Total samples per channel, from the stream header.</summary>
    public long Duration => totalSamples;

    /// <summary>Stream version. Only 8 is supported, and anything else is refused.</summary>
    public int Version => version;

    /// <summary>The two bytes the decoder reads: rate index, channel count and block power.</summary>
    public byte[] Extradata { get; private set; } = [];

    /// <summary>Seek points recovered from the seek table, as (byte position, frame index).</summary>
    public IReadOnlyList<(long Position, long Timestamp)> Index => index;

    /// <summary>
    /// Where the chunk holding the last returned packet began.
    /// </summary>
    /// <remarks>
    /// Exposed so a gate can check the seek table against real chunk boundaries. Counting the
    /// table's entries proves only that something was parsed; the second-order delta predictor
    /// behind those positions can be wrong in a way that still yields the right count, and the
    /// only cheap way to know it is right is that every position it produces is the start of an
    /// audio chunk that actually exists.
    /// </remarks>
    public long LastPacketPosition { get; private set; } = -1;

    /// <summary>
    /// <c>mpc8_probe</c>: the <c>MPCK</c> magic, then a walk to a plausible stream header.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The magic alone is four bytes and would be enough to claim the file, but the C does not
    /// stop there: it walks the chunk chain requiring every tag to be two uppercase letters and
    /// every size to be at least 2, and when it reaches the stream header it also requires a
    /// length in [11, 28] and a non-zero CRC. A file that merely starts with MPCK scores nothing.
    /// </para>
    /// <para>
    /// Distinct from SV7's <c>MP+</c>, so the two Musepack demuxers cannot claim each other's
    /// files - which matters because claiming an SV8 file with the SV7 decoder would misdecode it
    /// rather than refuse it.
    /// </para>
    /// </remarks>
    public static int Probe(ReadOnlySpan<byte> header)
    {
        if (header.Length < 16)
            return 0;

        if (header[0] != (byte)'M' || header[1] != (byte)'P'
            || header[2] != (byte)'C' || header[3] != (byte)'K')
        {
            return 0;
        }

        int at = 4;

        while (at + 2 < header.Length)
        {
            bool isStreamHeader = header[at] == (byte)'S' && header[at + 1] == (byte)'H';

            if (header[at] < (byte)'A' || header[at] > (byte)'Z'
                || header[at + 1] < (byte)'A' || header[at + 1] > (byte)'Z')
            {
                return 0;
            }

            at += 2;

            long size = ReadVarlenSubtractingLength(header, ref at);
            if (size < 2)
                return 0;

            // Not enough buffer to reach the header yet. ffmpeg returns one BELOW the
            // extension score here - a maybe, not a claim.
            if (size >= header.Length - at + 2)
                return 49;

            if (isStreamHeader)
            {
                if (size < 11 || size > 28)
                    return 0;

                // A zero CRC is invalid, and this is the last cheap thing that can be checked.
                if (at + 4 > header.Length)
                    return 0;

                uint crc = (uint)(header[at] | (header[at + 1] << 8)
                                  | (header[at + 2] << 16) | (header[at + 3] << 24));

                return crc != 0 ? 100 : 0;
            }

            at += (int)size - 2;
        }

        return 0;
    }

    /// <summary>
    /// <c>bs_get_v</c>: the variable-length integer, <b>minus the number of bytes it occupied</b>.
    /// </summary>
    /// <remarks>
    /// The subtraction is not a quirk to clean up: it makes the encoding bijective, so each value
    /// has exactly one representation. Only the probe uses this form. The chunk header uses
    /// <see cref="ReadVarlen"/>, which does not subtract, and compensates by subtracting the
    /// header length it read - so both arrive at the payload size by different routes and
    /// swapping them shifts every chunk boundary.
    /// </remarks>
    private static long ReadVarlenSubtractingLength(ReadOnlySpan<byte> buffer, ref int at)
    {
        ulong value = 0;
        int bytes = 0;
        int current;

        do
        {
            if (at >= buffer.Length)
                return -1;

            current = buffer[at++];
            value <<= 7;
            value |= (ulong)(current & 0x7F);
            bytes++;

            if (bytes > 10)
                return -1;
        }
        while ((current & 0x80) != 0);

        return (long)value - bytes;
    }

    /// <summary><c>ffio_read_varlen</c>: seven bits per byte, high bit continues.</summary>
    private long ReadVarlen()
    {
        ulong value = 0;
        int current;
        int bytes = 0;

        do
        {
            int read = stream.ReadByte();
            if (read < 0)
                return -1;

            current = read;
            value = (value << 7) + (ulong)(current & 0x7F);

            if (++bytes > 10)
                return -1;
        }
        while ((current & 0x80) != 0);

        return (long)value;
    }

    /// <summary>
    /// <c>mpc8_get_chunk_header</c>: a two-byte tag and a size, returned as the PAYLOAD size.
    /// </summary>
    /// <remarks>
    /// The stored size counts the whole chunk including the tag and its own bytes, so the C
    /// subtracts how far the stream advanced while reading them. Returning the stored size
    /// instead walks past the end of every chunk by its own header length.
    /// </remarks>
    private bool ReadChunkHeader(out int tag, out long payloadSize)
    {
        tag = 0;
        payloadSize = -1;

        long start = stream.Position;

        int low = stream.ReadByte();
        int high = stream.ReadByte();

        if (low < 0 || high < 0)
            return false;

        tag = low | (high << 8);

        long stored = ReadVarlen();
        if (stored < 0)
            return false;

        long headerBytes = stream.Position - start;
        payloadSize = stored - headerBytes;

        return payloadSize >= 0;
    }

    /// <summary>
    /// <c>mpc8_read_header</c>: walk the chunks to the stream header and read the configuration.
    /// </summary>
    public bool Initialize()
    {
        headerPosition = stream.Position;

        Span<byte> magic = stackalloc byte[4];
        if (stream.ReadAtLeast(magic, 4, throwOnEndOfStream: false) != 4)
            return false;

        if (magic[0] != (byte)'M' || magic[1] != (byte)'P'
            || magic[2] != (byte)'C' || magic[3] != (byte)'K')
        {
            return false;
        }

        int tag = 0;
        long size = 0;
        long chunkPosition = 0;

        while (stream.Position < stream.Length)
        {
            chunkPosition = stream.Position;

            if (!ReadChunkHeader(out tag, out size))
                return false;

            if (tag == TagStreamHeader)
                break;

            HandleChunk(tag, chunkPosition, size);
        }

        if (tag != TagStreamHeader)
            return false;

        long headerStart = stream.Position;

        stream.Seek(4, SeekOrigin.Current);      // CRC, not verified here as ffmpeg does not either.

        int read = stream.ReadByte();
        if (read < 0)
            return false;

        version = read;

        // Anything but 8 is refused rather than attempted. ffmpeg reports a missing feature;
        // there is no sensible default, because the fields after this are version-specific.
        if (version != 8)
            return false;

        totalSamples = ReadVarlen();
        if (totalSamples < 0)
            return false;

        if (ReadVarlen() < 0)                    // Silence samples at the beginning.
            return false;

        var extradata = new byte[ExtradataSize];
        if (stream.ReadAtLeast(extradata, ExtradataSize, throwOnEndOfStream: false) != ExtradataSize)
            return false;

        Extradata = extradata;

        sampleRate = Rates[extradata[0] >> 5];

        // A reserved rate index is a refusal. Every other field is interpreted against the rate,
        // so defaulting it would produce a file that parses and plays at the wrong speed.
        if (sampleRate < 0)
            return false;

        channels = (extradata[1] >> 4) + 1;
        frameSize = BaseFrameSize << ((extradata[1] & 3) * 2);

        long consumed = stream.Position - headerStart;
        if (size > consumed)
            stream.Seek(size - consumed, SeekOrigin.Current);

        FindApeTag();

        framesEmitted = 0;
        return true;
    }

    /// <summary>
    /// Locates a trailing APE tag so its bytes are never handed to the decoder as audio.
    /// </summary>
    /// <remarks>
    /// An APE tag sits at the end of the file and its contents are arbitrary bytes, which a chunk
    /// walk will happily read as tags and sizes. ffmpeg parses the tag to learn where it begins
    /// and treats that as end of stream. Position is restored, because this runs in the middle of
    /// reading the header.
    /// </remarks>
    private void FindApeTag()
    {
        if (!stream.CanSeek)
            return;

        long saved = stream.Position;

        try
        {
            apeTagStart = ApeTag.TryRead(stream, out ApeTags tags) ? tags.TagStart : 0;
        }
        catch (IOException)
        {
            apeTagStart = 0;
        }
        finally
        {
            stream.Position = saved;
        }
    }

    /// <summary><c>mpc8_handle_chunk</c>: the chunks that are not audio.</summary>
    /// <remarks>
    /// Only the two seek-table chunks are acted on; the rest - replay gain, encoder info - are
    /// skipped by their stated size. An unknown tag is skipped rather than refused, which is
    /// deliberate in the C: the format is extensible and a reader that refused new chunk types
    /// would break on files it could otherwise play.
    /// </remarks>
    private void HandleChunk(int tag, long chunkPosition, long size)
    {
        switch (tag)
        {
            case TagSeekTableOffset:
            {
                // The end of this chunk is measured from its PAYLOAD start, which is where the
                // stream sits on entry - not from chunkPosition, because `size` has already had
                // the tag and the length bytes subtracted out of it. Seeking from the chunk start
                // instead lands a few bytes short, and the walk then reads the tail of this
                // chunk as the next chunk's tag: every later chunk is misread and no audio
                // packet is ever found, which presents as a demuxer that returns nothing at all.
                long payloadStart = stream.Position;
                long offset = ReadVarlen();

                if (offset >= 0)
                    ParseSeekTable(chunkPosition + offset);

                stream.Position = payloadStart + size;
                break;
            }

            // THERE IS DELIBERATELY NO CASE FOR TagSeekTable HERE. The C's switch has only
            // SEEKTBLOFF and a default, so a seek-table chunk encountered during the walk is
            // SKIPPED - it is reached by offset from SEEKTBLOFF, and handling it here as well
            // parses it twice. ffmpeg's av_add_index_entry would have deduplicated that; a plain
            // list does not, and the index came out at exactly double length.
            default:
                stream.Seek(size, SeekOrigin.Current);
                break;
        }
    }

    /// <summary>Seeks to a seek-table chunk and parses it, restoring the position after.</summary>
    private void ParseSeekTable(long position)
    {
        if (!stream.CanSeek || position < 0 || position >= stream.Length)
            return;

        long saved = stream.Position;

        try
        {
            stream.Position = position;

            if (!ReadChunkHeader(out int tag, out long size) || tag != TagSeekTable)
                return;

            if (size <= 0 || size > int.MaxValue / 10)
                return;

            ParseSeekTableAt(stream.Position, size);
        }
        finally
        {
            stream.Position = saved;
        }
    }

    /// <summary>
    /// <c>mpc8_parse_seektable</c>: a second-order delta predictor over frame positions.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The first two entries are absolute (relative to the file's header position); every one
    /// after is coded as a correction to a <i>linear extrapolation</i> of the previous two -
    /// <c>pos = (t >> 1) + ppos[0] * 2 - ppos[1]</c>. The correction is a unary prefix shifted
    /// twelve places plus twelve raw bits, with the low bit used as a sign in a form that is not
    /// two's complement: <c>if (t &amp; 1) t = -(t &amp; ~1)</c>.
    /// </para>
    /// <para>
    /// A failure here is not fatal. The index is an optimisation; a file whose seek table is
    /// truncated or oversized still plays from the start, so this returns rather than refusing
    /// the file.
    /// </para>
    /// </remarks>
    /// <summary>
    /// The length a reused buffer should grow to: at least <paramref name="needed"/>, and at
    /// least double what it was.
    /// </summary>
    /// <remarks>
    /// The same rule WmaProPacket and WmaLosslessPacket already use for their packet buffers, and
    /// it is here rather than inline because the reason is easy to lose: growing to the exact
    /// size requested reallocates for every new largest packet, and an SV8 packet's size drifts
    /// upward across a file, so "grow when it does not fit" became a steady allocation for the
    /// whole of a two-minute stream. Doubling bounds the number of reallocations by the log of
    /// the final size whatever order the packets arrive in.
    /// </remarks>
    private static int GrownTo(int current, int needed)
    {
        long doubled = (long)current * 2;
        return doubled > needed && doubled <= int.MaxValue ? (int)doubled : needed;
    }

    private void ParseSeekTableAt(long position, long size)
    {
        if (!stream.CanSeek || size <= 0 || size > int.MaxValue / 10)
            return;

        long saved = stream.Position;

        try
        {
            stream.Position = position;

            var buffer = new byte[size];
            if (stream.ReadAtLeast(buffer, (int)size, throwOnEndOfStream: false) != size)
                return;

            var reader = new GetBitContext();
            reader.InitGetBits8(buffer, 0, (int)size);

            long entries = ReadVarlenBits(ref reader);

            // The C bounds this against the real frame count: a seek table claiming more entries
            // than the stream has frames is corrupt, and trusting it would allocate on the word
            // of the file.
            if (entries <= 0 || frameSize <= 0 || entries > totalSamples / frameSize + 1)
                return;

            int seekDepth = (int)reader.GetBits(4);

            Span<long> previous = stackalloc long[2];

            for (int i = 0; i < 2 && i < entries; i++)
            {
                long absolute = ReadVarlenBits(ref reader) + headerPosition;
                previous[1 - i] = absolute;
                index.Add((absolute, i));
            }

            for (long i = 2; i < entries; i++)
            {
                int t = reader.GetUnary(1, 33) << 12;
                t += (int)reader.GetBits(12);

                if ((t & 1) != 0)
                    t = -(t & ~1);

                long predicted = (t >> 1) + previous[0] * 2 - previous[1];

                index.Add((predicted, i << seekDepth));

                previous[1] = previous[0];
                previous[0] = predicted;
            }
        }
        finally
        {
            stream.Position = saved;
        }
    }

    /// <summary>
    /// <c>gb_get_v</c>: the same varlen over a bit reader, without the length subtracted.
    /// </summary>
    /// <remarks>
    /// The <c>bits &lt; 64 - 7</c> guard is load-bearing and not a tidy-up: the bit reader returns
    /// zero past the end of the buffer rather than throwing, so without the bound a continuation
    /// bit that is set in corrupt data would shift <c>value</c> forever. It caps the loop at the
    /// width of the result.
    /// </remarks>
    private static long ReadVarlenBits(ref GetBitContext reader)
    {
        ulong value = 0;
        int bits = 0;

        while (reader.GetBits(1) != 0 && bits < 64 - 7)
        {
            value <<= 7;
            value |= reader.GetBits(7);
            bits += 7;
        }

        value <<= 7;
        value |= reader.GetBits(7);

        return (long)value;
    }

    /// <summary>
    /// <c>mpc8_read_packet</c>: walk chunks, hand back the audio ones.
    /// </summary>
    /// <remarks>
    /// Timestamps are in <b>samples per channel</b> here, counted from the frames already
    /// emitted. The C works in frames, because it sets its time base to the frame size and gives
    /// every packet a duration of 1; converting at the boundary keeps this demuxer's contract the
    /// same as every other one in this tree.
    /// </remarks>
    public bool ReadPacket(ref byte[] buffer, out int length, out long pts, out int duration)
    {
        length = 0;
        pts = 0;
        duration = 0;

        while (stream.Position < stream.Length)
        {
            long position = stream.Position;

            // An APE tag's bytes look like chunks. Stopping here is what keeps them out of the
            // decoder.
            if (apeTagStart > 0 && position >= apeTagStart)
                return false;

            if (!ReadChunkHeader(out int tag, out long size))
                return false;

            if (size > int.MaxValue)
                return false;

            if (tag == TagAudioPacket)
            {
                // DOUBLING, NOT THE EXACT SIZE, which is the difference between reallocating
                // O(log n) times and reallocating on every new largest packet. Measured: over
                // sv8-glinka.mpc this grew about 51 KB every twenty frames for the whole 130
                // seconds, because an SV8 packet's size drifts upward across a file and an
                // exact-size grow has to reallocate for each new maximum. Paired with the
                // identical grow in Mpc8.DecodeFrame it accounted for the whole of the figure
                // the no-alloc gate reports for this codec - and the gate never saw it, because
                // the row's path was wrong and it had been skipping silently.
                if (buffer.Length < size)
                    buffer = new byte[GrownTo(buffer.Length, (int)size)];

                // THE SPAN MUST BE SLICED TO size, not the whole array. ReadAtLeast fills up to
                // the span's LENGTH once its minimum is met, so a span over an oversized reused
                // buffer reads past the end of this chunk and into the next one - the position
                // then desynchronises and the walk stops. It worked for exactly the first packet,
                // because that is the one where the buffer had just been allocated at the exact
                // size. Same shape as a rented array being larger than it was asked for.
                if (stream.ReadAtLeast(buffer.AsSpan(0, (int)size), (int)size,
                                       throwOnEndOfStream: false) != size)
                {
                    return false;
                }

                length = (int)size;
                LastPacketPosition = position;
                pts = framesEmitted * frameSize;
                duration = frameSize;
                framesEmitted++;

                return true;
            }

            if (tag == TagStreamEnd)
                return false;

            HandleChunk(tag, position, size);
        }

        return false;
    }
}
