// MediaKernel - WavPack demuxer.
//
// A translation of ffmpeg-master/libavformat/wvdec.c, with the shared block-header parser from
// libavformat/wv.c and the structure from libavformat/wv.h. A WavPack file is a chain of 32-byte
// block headers each followed by its block data; what makes the demuxer more than a loop is that
// a multichannel file splits one instant of audio across several blocks, and a packet is the run
// from an INITIAL_BLOCK to a FINAL_BLOCK inclusive.

using System;
using System.Buffers.Binary;
using System.IO;

namespace MediaKernel.Core.Demuxers;

/// <summary>
/// The 32-byte block header, as <c>wv.h</c>'s <c>WvHeader</c>.
/// </summary>
/// <remarks>
/// Ported as a struct with the fields in declared order, before anything that reads them, which
/// is the porting rule for this project — the layout *is* the format here.
/// </remarks>
public struct WvHeader
{
    /// <summary>Block data size, header excluded.</summary>
    /// <remarks>
    /// The C subtracts 24 from the value in the file: the stored figure counts the 24 bytes of
    /// header that follow the size field itself, so the remainder is the payload. Reading it
    /// without that subtraction over-reads every block by 24 bytes.
    /// </remarks>
    public uint BlockSize;

    /// <summary>Bitstream version; only 0x402 to 0x410 are handled.</summary>
    public ushort Version;

    /// <summary>Samples in the whole stream, or 0xFFFFFFFF when unknown.</summary>
    public uint TotalSamples;

    /// <summary>Index of this block's first sample, which becomes the packet's timestamp.</summary>
    public uint BlockIndex;

    /// <summary>Samples in this block. Zero means the block carries no audio.</summary>
    public uint Samples;

    public uint Flags;

    public uint Crc;

    /// <summary>Whether this block begins one instant of multichannel audio.</summary>
    public bool Initial;

    /// <summary>Whether it ends one.</summary>
    public bool Final;
}

/// <summary>
/// WavPack. A chain of blocks, where a packet may span several of them.
/// </summary>
public sealed class WvDec
{
    /// <summary>The C returns <c>AVPROBE_SCORE_MAX</c> for a WavPack file.</summary>
    public const int ProbeScore = 100;

    /// <summary><c>WV_HEADER_SIZE</c>.</summary>
    public const int HeaderSize = 32;

    /// <summary><c>WV_BLOCK_LIMIT</c> — the specification's maximum block size.</summary>
    private const int BlockLimit = 1048576;

    // wv.h's two flags, which are about the block's place in a multichannel group rather than
    // about the audio.
    private const uint FlagInitialBlock = 1 << 11;
    private const uint FlagFinalBlock = 1 << 12;

    // wvdec.c's enum WV_FLAGS. Only the ones the demuxer reads are named.
    private const uint FlagMono = 0x0004;
    private const uint FlagDsd = 0x80000000;

    /// <summary>
    /// The sixteen sample rates a block header can name, from <c>wv_rates</c>.
    /// </summary>
    /// <remarks>
    /// The last entry is −1 and means "not one of these": a file with a rate outside the table
    /// carries it in a metadata sub-block instead, which is why <see cref="ReadBlockHeader"/>
    /// walks them when it sees −1. A port that treated the sixteenth slot as a rate would read
    /// every custom-rate file as −1 Hz.
    /// </remarks>
    private static ReadOnlySpan<int> Rates =>
    [
         6000,  8000,  9600, 11025, 12000, 16000,  22050, 24000,
        32000, 44100, 48000, 64000, 88200, 96000, 192000,    -1
    ];

    private readonly Stream stream;
    private readonly byte[] blockHeader = new byte[HeaderSize];

    // ── WVContext ───────────────────────────────────────────────────────
    private WvHeader header;
    private int rate, chan, bpp;
    private uint chmask;
    private bool multichannel;
    private bool blockParsed;
    private long pos;
    private long apetagStart;

    public WvDec(Stream input) => stream = input;

    /// <summary>Always <c>wavpack</c>.</summary>
    public string CodecId => "wavpack";

    public int SampleRate => rate;

    public int ChannelCount => chan;

    /// <summary>Bits per coded sample — 8, 16, 24 or 32.</summary>
    public int BitsPerCodedSample => bpp;

    /// <summary>The channel mask the file declares, in FFmpeg's channel order.</summary>
    public uint ChannelMask => chmask;

    /// <summary>Samples in the stream, or 0 when the file does not say.</summary>
    /// <remarks>
    /// From the first block: a writer that learns the length at the end goes back to that one
    /// alone, and the blocks after it still say "unknown".
    /// </remarks>
    public uint TotalSamples { get; private set; }

    /// <summary>
    /// The two-byte extradata the decoder needs: the bitstream version, little-endian.
    /// </summary>
    /// <remarks>
    /// <c>wv_read_header</c> allocates exactly two bytes and writes the version into them. It is
    /// the only thing the decoder is told out of band, and a decoder handed nothing would have to
    /// guess which of the nine bitstream versions it was reading.
    /// </remarks>
    public byte[] Extradata { get; private set; } = [];

    /// <summary>
    /// <c>wvdec.c</c>'s <c>wv_probe</c>.
    /// </summary>
    /// <remarks>
    /// Four conditions, not one: the <c>wvpk</c> magic, a block size within
    /// <c>[24, WV_BLOCK_LIMIT]</c>, and a version within <c>[0x402, 0x410]</c>. The magic alone
    /// is four bytes that any file can contain, and this project has been bitten by a probe that
    /// accepted on a signature and nothing else.
    /// </remarks>
    public static int Probe(ReadOnlySpan<byte> p)
    {
        // The C tests `p->buf_size <= 32`, so 32 bytes exactly is not enough.
        if (p.Length <= 32)
            return 0;

        if (BinaryPrimitives.ReadUInt32LittleEndian(p) != 0x6B707677u)   // 'wvpk'
            return 0;

        uint size = BinaryPrimitives.ReadUInt32LittleEndian(p[4..]);
        if (size < 24 || size > BlockLimit)
            return 0;

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(p[8..]);
        if (version < 0x402 || version > 0x410)
            return 0;

        return ProbeScore;
    }

    /// <summary>
    /// <c>wv.c</c>'s <c>ff_wv_parse_header</c>.
    /// </summary>
    /// <remarks>
    /// Every field is little-endian, which is worth saying because the rest of this tree's
    /// container work is mostly big-endian. Returns false rather than throwing, because the
    /// caller distinguishes "not a block" from "a broken file" by context.
    /// </remarks>
    public static bool TryParseHeader(ReadOnlySpan<byte> data, out WvHeader wv)
    {
        wv = default;

        if (data.Length < HeaderSize)
            return false;

        if (BinaryPrimitives.ReadUInt32LittleEndian(data) != 0x6B707677u)   // 'wvpk'
            return false;

        uint blockSize = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        if (blockSize < 24 || blockSize > BlockLimit)
            return false;

        // The stored size counts the 24 header bytes that follow it; the payload is the rest.
        wv.BlockSize = blockSize - 24;

        wv.Version = BinaryPrimitives.ReadUInt16LittleEndian(data[8..]);
        wv.TotalSamples = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        wv.BlockIndex = BinaryPrimitives.ReadUInt32LittleEndian(data[16..]);
        wv.Samples = BinaryPrimitives.ReadUInt32LittleEndian(data[20..]);
        wv.Flags = BinaryPrimitives.ReadUInt32LittleEndian(data[24..]);
        wv.Crc = BinaryPrimitives.ReadUInt32LittleEndian(data[28..]);

        wv.Initial = (wv.Flags & FlagInitialBlock) != 0;
        wv.Final = (wv.Flags & FlagFinalBlock) != 0;

        return true;
    }

    /// <summary>
    /// Where an APE tag begins, so packet reading stops before it.
    /// </summary>
    /// <remarks>
    /// Set by the caller once it has located one. The C reads the tag in <c>wv_read_header</c> and
    /// keeps the offset precisely so that <c>wv_read_block_header</c> can refuse to walk into it —
    /// an APE tag's first bytes are not a block header, and without the bound the demuxer reads
    /// tag data as audio.
    /// </remarks>
    public long ApeTagStart
    {
        get => apetagStart;
        set => apetagStart = value;
    }

    /// <summary>
    /// <c>wv_read_header</c>: find the first block that carries audio and describe the stream.
    /// </summary>
    public void ReadHeader()
    {
        blockParsed = false;

        while (true)
        {
            if (!ReadBlockHeader())
                throw new InvalidDataException("No readable WavPack block was found.");

            if (header.Samples == 0)
            {
                // A block with no samples carries no audio and is skipped. They are real — an
                // encoder emits one to carry metadata — and a demuxer that returned one as a
                // packet would hand the decoder a frame with nothing in it.
                Skip(header.BlockSize);
                continue;
            }

            break;
        }

        TotalSamples = header.TotalSamples == 0xFFFFFFFFu ? 0 : header.TotalSamples;
        Extradata = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(Extradata, header.Version);

        // Find the APE tag so packet reading stops before it. EVERY file ffmpeg's WavPack muxer
        // writes has one - a 93-byte tag carrying `encoder=Lavf...` - so this is not an edge case
        // but the ordinary layout, and without it the demuxer reads `APETAGEX` as a block header
        // and throws after the last real packet. That is exactly how this was found.
        //
        // ApeTag.TryRead's default is ffmpeg's arithmetic: it looks at file_size - 32 and steps
        // over nothing, as ff_ape_parse_tag does. The non-default walk would find a tag in a
        // [audio][APE][ID3v1] file where ffmpeg finds none, which would make this demuxer stop
        // somewhere ffmpeg does not - diverging where the oracle has spoken rather than where it
        // is silent. The position is saved and restored, as the C does around the same call.
        if (stream.CanSeek)
        {
            long resume = stream.Position;
            try
            {
                if (Metadata.ApeTag.TryRead(stream, out var tags) && tags.TagStart > 0)
                    apetagStart = tags.TagStart;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                // A tag this reader cannot make sense of is not a reason to refuse the audio;
                // the packet loop simply runs to end of stream instead.
            }
            finally
            {
                stream.Position = resume;
            }
        }
    }

    /// <summary>
    /// <c>wv_read_block_header</c>: read one 32-byte header and the stream parameters it implies.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Returns false at end of stream, which includes reaching the APE tag. The parameters are
    /// taken from the FIRST block that states them and then checked against every later block —
    /// a file whose blocks disagree about the rate or the channel count is rejected rather than
    /// played as whichever block was read first.
    /// </para>
    /// <para>
    /// A rate of −1, no channel count, or the DSD flag sends it into the metadata sub-blocks,
    /// which is the only place a custom sample rate or a multichannel layout is written. That walk
    /// needs a seekable stream and the C says so; it seeks back to where the payload starts
    /// afterwards, so the caller's read is unaffected.
    /// </para>
    /// </remarks>
    private bool ReadBlockHeader()
    {
        pos = stream.Position;

        // Never walk into the APE tag: its bytes are not a block header.
        if (apetagStart != 0 && pos >= apetagStart)
            return false;

        int read = ReadFully(blockHeader, HeaderSize);
        if (read != HeaderSize)
            return false;

        if (!TryParseHeader(blockHeader, out header))
            throw new InvalidDataException($"Invalid WavPack block header at byte {pos}.");

        if (header.Version < 0x402 || header.Version > 0x410)
        {
            // Unknown input fails loudly, as the C reports a missing feature and refuses.
            throw new NotSupportedException(
                $"WavPack bitstream version 0x{header.Version:X3} is not supported; this "
              + "decoder handles 0x402 to 0x410.");
        }

        if (header.Samples == 0)
            return true;

        uint flags = header.Flags;
        uint rateMultiplier = (flags & FlagDsd) != 0 ? 4u : 1u;
        int blockBpp = (flags & FlagDsd) != 0 ? 0 : (int)(((flags & 3) + 1) << 3);
        int blockChan = 1 + ((flags & FlagMono) != 0 ? 0 : 1);
        uint blockMask = (flags & FlagMono) != 0 ? 0x4u : 0x3u;   // MONO : STEREO
        int blockRate = Rates[(int)((flags >> 23) & 0xF)];

        // A block that is not both the first and the last of its group is part of a multichannel
        // set, and then the channel count belongs to the group rather than to this block.
        multichannel = !(header.Initial && header.Final);
        if (multichannel)
        {
            blockChan = chan;
            blockMask = chmask;
        }

        if ((blockRate == -1 || blockChan == 0 || (flags & FlagDsd) != 0) && !blockParsed)
        {
            if (!stream.CanSeek)
            {
                throw new NotSupportedException(
                    "This WavPack file states its sample rate or channel layout in metadata "
                  + "sub-blocks, which need a seekable stream to read.");
            }

            long blockEnd = stream.Position + header.BlockSize;
            WalkMetadataSubBlocks(blockEnd, ref blockChan, ref blockMask, ref blockRate,
                                  ref rateMultiplier);

            if (blockRate == -1 || (long)blockRate * rateMultiplier >= int.MaxValue)
            {
                throw new InvalidDataException(
                    "The file's sample rate is outside the standard table and no metadata "
                  + "sub-block supplies one.");
            }

            stream.Position = blockEnd - header.BlockSize;
        }

        if (bpp == 0) bpp = blockBpp;
        if (chan == 0) chan = blockChan;
        if (chmask == 0) chmask = blockMask;
        if (rate == 0) rate = (int)(blockRate * rateMultiplier);

        // Every later block has to agree with the first. The C checks `flags` is non-zero first,
        // because an all-zero flags word is a block that states nothing rather than one that
        // disagrees.
        if (flags != 0 && blockBpp != bpp)
        {
            throw new InvalidDataException(
                $"Bits per sample differ: this block {blockBpp}, the first {bpp}.");
        }

        if (flags != 0 && !multichannel && blockChan != chan)
        {
            throw new InvalidDataException(
                $"Channel count differs: this block {blockChan}, the first {chan}.");
        }

        if (flags != 0 && blockRate != -1 && (flags & FlagDsd) == 0
            && blockRate * rateMultiplier != rate)
        {
            throw new InvalidDataException(
                $"Sample rate differs: this block {blockRate * rateMultiplier}, the first {rate}.");
        }

        return true;
    }

    /// <summary>
    /// Walks a block's metadata sub-blocks for the channel layout, the DSD rate and a custom rate.
    /// </summary>
    /// <remarks>
    /// The sub-block header is one byte of id and then a length that is one byte, or three when
    /// the id's top bit is set; either way the length is in <b>16-bit words</b>, so it is doubled,
    /// and bit 0x40 means the last byte is padding and the real length is one less. Those three
    /// rules together are why a naive walk desynchronises after the first odd-length sub-block.
    /// </remarks>
    private void WalkMetadataSubBlocks(long blockEnd, ref int blockChan, ref uint blockMask,
                                       ref int blockRate, ref uint rateMultiplier)
    {
        while (stream.Position < blockEnd)
        {
            int id = stream.ReadByte();
            if (id < 0)
                return;

            int size;
            if ((id & 0x80) != 0)
            {
                size = ReadUInt24();
                if (size < 0)
                    return;
            }
            else
            {
                size = stream.ReadByte();
                if (size < 0)
                    return;
            }

            size <<= 1;
            if ((id & 0x40) != 0)
                size--;

            switch (id & 0x3F)
            {
                case 0x0D:      // channel info
                    if (size <= 1)
                        throw new InvalidDataException("Insufficient WavPack channel information.");

                    blockChan = stream.ReadByte();
                    switch (size - 2)
                    {
                        case 0: blockMask = (uint)stream.ReadByte(); break;
                        case 1: blockMask = ReadUInt16(); break;
                        case 2: blockMask = (uint)ReadUInt24(); break;
                        case 3: blockMask = ReadUInt32(); break;

                        // Five and six byte forms carry the channel count's high nibble in the
                        // second byte, and add one — so a 4096-channel file is expressible. The
                        // `+= 1` is on the combined value, not on the low byte.
                        case 4:
                            Skip(1);
                            blockChan |= (stream.ReadByte() & 0xF) << 8;
                            blockChan += 1;
                            blockMask = (uint)ReadUInt24();
                            break;
                        case 5:
                            Skip(1);
                            blockChan |= (stream.ReadByte() & 0xF) << 8;
                            blockChan += 1;
                            blockMask = ReadUInt32();
                            break;

                        default:
                            throw new InvalidDataException(
                                $"Invalid WavPack channel info size {size}.");
                    }
                    break;

                case 0x0E:      // DSD
                    if (size <= 1)
                        throw new InvalidDataException("Invalid WavPack DSD block.");

                    rateMultiplier = 1u << (stream.ReadByte() & 0x1F);
                    if (size != 0)
                        Skip(size - 1);
                    break;

                case 0x27:      // custom sample rate
                    blockRate = ReadUInt24();
                    break;

                default:
                    Skip(size);
                    break;
            }

            // The padding byte that 0x40 announced.
            if ((id & 0x40) != 0)
                Skip(1);
        }
    }

    /// <summary>
    /// <c>wv_read_packet</c>: one packet, which is every block up to and including the final one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The packet carries the 32-byte headers as well as the payloads, because the decoder parses
    /// them: this is a demuxer that does not strip what it read. For a multichannel file the
    /// packet is several header-and-payload pairs concatenated, and the decoder walks them.
    /// </para>
    /// <para>
    /// The timestamp is the block's first-sample index, not a running count — so a file whose
    /// blocks are not contiguous is described correctly rather than smoothly.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Reads one packet into a caller-owned buffer that grows but is not replaced.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The buffer is the caller's and is reused.</b> This used to allocate a fresh array per
    /// packet, which the allocation gate measured at 20,964 bytes a read — and a demuxer that
    /// allocates per packet drops frames exactly as readily as a decoder that does. The shape
    /// here is TTA's: <c>ref byte[]</c> plus a length, so a steady-state stream settles on one
    /// array and the GC never sees it again.
    /// </para>
    /// <para>
    /// <b>A packet is a run of blocks</b>, from the current one to the one flagged final, headers
    /// included — the decoder reads each block's header to find its metadata sub-blocks. The run
    /// can grow, so the buffer grows with it; what it must never do is shrink back, which is why
    /// the length is reported separately rather than being the array's own.
    /// </para>
    /// </remarks>
    public bool ReadPacket(ref byte[] buffer, out int length, out long pts, out int duration)
    {
        length = 0;
        pts = 0;
        duration = 0;

        if (blockParsed)
        {
            if (!ReadBlockHeader())
                return false;
        }

        int needed = HeaderSize + (int)header.BlockSize;
        EnsureCapacity(ref buffer, needed);
        blockHeader.CopyTo(buffer, 0);

        if (ReadFully(buffer, (int)header.BlockSize, HeaderSize) != (int)header.BlockSize)
            return false;

        int used = needed;

        // Keep taking blocks until one says it ends the group.
        while ((header.Flags & FlagFinalBlock) == 0)
        {
            if (!ReadBlockHeader())
                return false;

            int offset = used;
            EnsureCapacity(ref buffer, offset + HeaderSize + (int)header.BlockSize);
            blockHeader.CopyTo(buffer, offset);

            if (ReadFully(buffer, (int)header.BlockSize, offset + HeaderSize)
                != (int)header.BlockSize)
            {
                return false;
            }

            used = offset + HeaderSize + (int)header.BlockSize;
        }

        blockParsed = true;
        length = used;
        pts = header.BlockIndex;

        // The C warns and leaves the duration at zero when the count exceeds INT32_MAX rather
        // than storing a negative one.
        duration = header.Samples > int.MaxValue ? 0 : (int)header.Samples;

        return true;
    }

    /// <summary>
    /// Grows the buffer when it is too small, and leaves it alone when it is not.
    /// </summary>
    /// <remarks>
    /// Doubling rather than fitting exactly: a stream whose packets vary slightly in size would
    /// otherwise reallocate on most of them, which is the per-packet allocation this exists to
    /// avoid wearing a different hat.
    /// </remarks>
    private static void EnsureCapacity(ref byte[] buffer, int needed)
    {
        if (buffer.Length >= needed)
            return;

        int size = buffer.Length == 0 ? needed : buffer.Length;
        while (size < needed)
            size *= 2;

        Array.Resize(ref buffer, size);
    }

    private int ReadFully(byte[] destination, int count, int offset = 0)
    {
        int total = 0;
        while (total < count)
        {
            int n = stream.Read(destination, offset + total, count - total);
            if (n <= 0)
                break;
            total += n;
        }

        return total;
    }

    private void Skip(long count)
    {
        if (count <= 0)
            return;

        if (stream.CanSeek)
        {
            stream.Position += count;
            return;
        }

        Span<byte> scratch = stackalloc byte[512];
        while (count > 0)
        {
            int n = stream.Read(scratch[..(int)Math.Min(count, scratch.Length)]);
            if (n <= 0)
                return;
            count -= n;
        }
    }

    private ushort ReadUInt16()
    {
        Span<byte> b = stackalloc byte[2];
        return ReadFully(b) ? BinaryPrimitives.ReadUInt16LittleEndian(b) : (ushort)0;
    }

    private int ReadUInt24()
    {
        Span<byte> b = stackalloc byte[3];
        if (!ReadFully(b))
            return -1;
        return b[0] | (b[1] << 8) | (b[2] << 16);
    }

    private uint ReadUInt32()
    {
        Span<byte> b = stackalloc byte[4];
        return ReadFully(b) ? BinaryPrimitives.ReadUInt32LittleEndian(b) : 0u;
    }

    private bool ReadFully(Span<byte> destination)
    {
        int total = 0;
        while (total < destination.Length)
        {
            int n = stream.Read(destination[total..]);
            if (n <= 0)
                return false;
            total += n;
        }

        return true;
    }
}
