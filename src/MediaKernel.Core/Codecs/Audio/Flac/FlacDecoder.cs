// FLAC (Free Lossless Audio Codec) decoder implementation
// Reference: RFC 9639, Xiph.org FLAC format specification

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MediaKernel.Core.Codecs.Audio.Flac;

/// <summary>
/// FLAC subframe types.
/// </summary>
public enum FlacSubframeType : byte
{
    Constant = 0,
    Verbatim = 1,
    Fixed = 2,    // Fixed predictor, order 0-4
    Lpc = 3       // Linear Predictive Coding
}

/// <summary>
/// FLAC channel assignment types.
/// </summary>
public enum FlacChannelAssignment : byte
{
    Independent = 0,    // Channels are independent
    LeftSide = 1,       // Left + Side (Left - Right)
    RightSide = 2,      // Side + Right
    MidSide = 3         // Mid + Side
}

/// <summary>
/// FLAC metadata block types.
/// </summary>
public enum FlacMetadataType : byte
{
    StreamInfo = 0,
    Padding = 1,
    Application = 2,
    SeekTable = 3,
    VorbisComment = 4,
    CueSheet = 5,
    Picture = 6,
    Reserved127 = 127   // Invalid, used to mark last block
}

/// <summary>
/// FLAC stream info from STREAMINFO metadata block.
/// </summary>
public readonly struct FlacStreamInfo
{
    public readonly ushort MinBlockSize;      // 16-65535 samples
    public readonly ushort MaxBlockSize;      // 16-65535 samples
    public readonly uint MinFrameSize;        // In bytes, 0 = unknown
    public readonly uint MaxFrameSize;        // In bytes, 0 = unknown
    public readonly uint SampleRate;          // 1-655350 Hz
    public readonly byte ChannelCount;        // 1-8
    public readonly byte BitsPerSample;       // 4-32
    public readonly ulong TotalSamples;       // 0 = unknown
    public readonly byte[] Md5Signature;      // 128-bit MD5 of unencoded audio

    public FlacStreamInfo(ushort minBlockSize, ushort maxBlockSize, uint minFrameSize, 
        uint maxFrameSize, uint sampleRate, byte channelCount, byte bitsPerSample,
        ulong totalSamples, byte[] md5Signature)
    {
        MinBlockSize = minBlockSize;
        MaxBlockSize = maxBlockSize;
        MinFrameSize = minFrameSize;
        MaxFrameSize = maxFrameSize;
        SampleRate = sampleRate;
        ChannelCount = channelCount;
        BitsPerSample = bitsPerSample;
        TotalSamples = totalSamples;
        Md5Signature = md5Signature;
    }
}

/// <summary>
/// FLAC frame header information.
/// </summary>
public readonly struct FlacFrameHeader
{
    public readonly bool VariableBlockSize;   // Fixed vs variable blocksize
    public readonly uint BlockSize;           // Samples in this frame
    public readonly uint SampleRate;          // Hz
    public readonly byte ChannelCount;        // 1-8
    public readonly FlacChannelAssignment ChannelAssignment;
    public readonly byte BitsPerSample;       // 4-32
    public readonly ulong FrameOrSampleNumber;
    public readonly byte Crc8;                // CRC-8 of header

    public FlacFrameHeader(bool variableBlockSize, uint blockSize, uint sampleRate,
        byte channelCount, FlacChannelAssignment channelAssignment, byte bitsPerSample,
        ulong frameOrSampleNumber, byte crc8)
    {
        VariableBlockSize = variableBlockSize;
        BlockSize = blockSize;
        SampleRate = sampleRate;
        ChannelCount = channelCount;
        ChannelAssignment = channelAssignment;
        BitsPerSample = bitsPerSample;
        FrameOrSampleNumber = frameOrSampleNumber;
        Crc8 = crc8;
    }
}

/// <summary>
/// How often each 33-bit subframe path ran. See <see cref="FlacDecoder.WidePaths"/>.
/// </summary>
public struct FlacWidePathCounters
{
    /// <summary>Constant subframes at 33 bits.</summary>
    public int Constant33;

    /// <summary>Verbatim subframes at 33 bits.</summary>
    public int Verbatim33;

    /// <summary><c>decode_subframe_fixed_33bps</c>.</summary>
    public int Fixed33;

    /// <summary><c>decode_subframe_lpc_33bps</c>.</summary>
    public int Lpc33;

    /// <summary><c>flac_wasted_33_c</c>: a narrow subframe shifted into the wide buffer.</summary>
    public int Wasted33;

    /// <summary><c>decorrelate_33bps</c>, by stereo mode.</summary>
    public int LeftSide33;

    /// <summary><c>decorrelate_33bps</c>, right-side.</summary>
    public int RightSide33;

    /// <summary><c>decorrelate_33bps</c>, mid-side.</summary>
    public int MidSide33;

    /// <summary>Subframes decoded at 32 bits, which take the wide FIXED arithmetic.</summary>
    public int Narrow32;

    /// <summary>
    /// Which fixed predictor orders a 33-bit subframe used, as a bitmask over 0..4.
    /// </summary>
    /// <remarks>
    /// A MASK RATHER THAN COUNTERS, so this stays one OR per subframe and no array. It exists
    /// because a control that changed the order-2 coefficient of the 33-bit fixed decoder
    /// survived every fixture: the encoder was choosing other orders and nothing said so.
    /// </remarks>
    public int Fixed33Orders;

    /// <summary>Which LPC orders a 33-bit subframe used, as a bitmask over 1..32.</summary>
    public uint Lpc33Orders;

    /// <summary>
    /// How many subframes took the selection that calls <c>lpc_analyze_remodulate</c>, and how
    /// many of those got past its early return.
    /// </summary>
    /// <remarks>
    /// Two counters rather than one, because a control that removed the early return changed
    /// nothing and the two possible reasons - never called, or called and a no-op - needed
    /// telling apart.
    /// </remarks>
    public int RemodulateCalled;

    /// <summary>Subframes the remodulate pass actually rewrote.</summary>
    public int RemodulateApplied;
}

/// <summary>
/// Full FLAC decoder supporting all subframe types.
/// </summary>
public sealed class FlacDecoder
{
    // CRC-8 polynomial: x^8 + x^2 + x^1 + x^0
    private static readonly byte[] Crc8Table = GenerateCrc8Table();
    
    // CRC-16 polynomial: x^16 + x^15 + x^2 + x^0 (CRC-16-IBM)
    private static readonly ushort[] Crc16Table = GenerateCrc16Table();

    // Fixed predictor coefficients for orders 0-4
    private static readonly int[][] FixedCoefficients =
    [
        [],                         // Order 0: residual only
        [1],                        // Order 1: s(n) = s(n-1)
        [2, -1],                    // Order 2: s(n) = 2*s(n-1) - s(n-2)
        [3, -3, 1],                 // Order 3: s(n) = 3*s(n-1) - 3*s(n-2) + s(n-3)
        [4, -6, 4, -1]              // Order 4: s(n) = 4*s(n-1) - 6*s(n-2) + 4*s(n-3) - s(n-4)
    ];

    // Sample rate lookup table (4-bit code to Hz)
    private static readonly uint[] SampleRateLookup =
    [
        0,      // From STREAMINFO
        88200,
        176400,
        192000,
        8000,
        16000,
        22050,
        24000,
        32000,
        44100,
        48000,
        96000,
        0,      // Get 8-bit from end of header in kHz
        0,      // Get 16-bit from end of header in Hz
        0,      // Get 16-bit from end of header in 10s of Hz
        0       // Invalid
    ];

    // Block size lookup table (4-bit code to samples)
    private static readonly uint[] BlockSizeLookup =
    [
        0,      // Reserved
        192,
        576,
        1152,
        2304,
        4608,
        0,      // Get 8-bit from end of header
        0,      // Get 16-bit from end of header
        256,
        512,
        1024,
        2048,
        4096,
        8192,
        16384,
        32768
    ];

    // Bits per sample lookup (3-bit code)
    private static readonly byte[] BitsPerSampleLookup = [0, 8, 12, 0, 16, 20, 24, 32];

    private FlacStreamInfo? streamInfo;
    private readonly int[][] sampleBuffers;
    private readonly int[] lpcResidual;

    /// <summary><c>decoded_33bps</c>: the one channel that needs 33 bits.</summary>
    private readonly long[] sampleBuffer33;

    /// <summary>
    /// How many times each of the 33-bit paths has run, so a gate can assert they did.
    /// </summary>
    /// <remarks>
    /// <b>One increment per SUBFRAME, never per sample</b>, so this is not diagnostics in a hot
    /// path: a subframe is at least sixteen samples and usually thousands. It exists because
    /// these paths are selected by the bitstream, and a green row on a file that never reached
    /// them would say nothing - the same reason the PVQ gate counts its guard's firings.
    /// </remarks>
    public FlacWidePathCounters WidePaths;
    private int currentBlockSize;

    /// <summary>
    /// Stream info from metadata, or null if not yet parsed.
    /// </summary>
    public FlacStreamInfo? StreamInfo => streamInfo;

    /// <summary>
    /// Creates a new FLAC decoder.
    /// </summary>
    public FlacDecoder()
    {
        // Allocate for max block size (65535 samples, 8 channels)
        sampleBuffers = new int[8][];
        for (int i = 0; i < 8; i++)
            sampleBuffers[i] = new int[65536];
        
        lpcResidual = new int[65536];

        // decoded_33bps. A 32-bit stream's side channel does not fit in an int, and the C keeps
        // it in a buffer of its own rather than widening everything: the other channel, the
        // residuals and the LPC coefficients all stay 32-bit.
        sampleBuffer33 = new long[65536];
    }

    /// <summary>
    /// Parses the FLAC stream header ("fLaC" magic + STREAMINFO).
    /// </summary>
    public bool ParseStreamHeader(ReadOnlySpan<byte> data, out int bytesConsumed)
    {
        bytesConsumed = 0;
        
        if (data.Length < 42) // 4 magic + 4 block header + 34 streaminfo
            return false;

        // Check magic
        if (data[0] != 'f' || data[1] != 'L' || data[2] != 'a' || data[3] != 'C')
            return false;

        bytesConsumed = 4;
        
        // Parse metadata blocks until we find STREAMINFO
        return ParseMetadataBlocks(data[4..], ref bytesConsumed);
    }

    /// <summary>
    /// Parses metadata blocks.
    /// </summary>
    private bool ParseMetadataBlocks(ReadOnlySpan<byte> data, ref int bytesConsumed)
    {
        int offset = 0;
        
        while (offset + 4 <= data.Length)
        {
            byte blockHeader = data[offset];
            bool isLast = (blockHeader & 0x80) != 0;
            var blockType = (FlacMetadataType)(blockHeader & 0x7F);
            
            int blockLength = (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3];
            offset += 4;
            
            if (offset + blockLength > data.Length)
                return false;

            if (blockType == FlacMetadataType.StreamInfo)
            {
                if (!ParseStreamInfo(data.Slice(offset, blockLength)))
                    return false;
            }
            
            offset += blockLength;
            bytesConsumed += 4 + blockLength;
            
            if (isLast)
                break;
        }
        
        return streamInfo.HasValue;
    }

    /// <summary>
    /// Parses STREAMINFO metadata block.
    /// </summary>
    private bool ParseStreamInfo(ReadOnlySpan<byte> data)
    {
        if (data.Length < 34)
            return false;

        ushort minBlockSize = (ushort)((data[0] << 8) | data[1]);
        ushort maxBlockSize = (ushort)((data[2] << 8) | data[3]);
        uint minFrameSize = (uint)((data[4] << 16) | (data[5] << 8) | data[6]);
        uint maxFrameSize = (uint)((data[7] << 16) | (data[8] << 8) | data[9]);

        // Sample rate (20 bits) + channels (3 bits) + bits per sample (5 bits) + total samples (36 bits)
        // = 64 bits = 8 bytes at offset 10
        uint sampleRate = (uint)((data[10] << 12) | (data[11] << 4) | (data[12] >> 4));
        byte channelCount = (byte)(((data[12] >> 1) & 0x07) + 1);
        byte bitsPerSample = (byte)((((data[12] & 0x01) << 4) | (data[13] >> 4)) + 1);
        
        ulong totalSamples = ((ulong)(data[13] & 0x0F) << 32) |
                             ((ulong)data[14] << 24) |
                             ((ulong)data[15] << 16) |
                             ((ulong)data[16] << 8) |
                             data[17];

        byte[] md5 = data.Slice(18, 16).ToArray();

        // UP TO 32 BITS PER SAMPLE, which needed the 33-bit subframe paths: a stereo side
        // channel at 32 bits per sample needs 33, so the C carries that one channel in an
        // int64 buffer and has a second set of decoders for it. They are ported now.
        //
        // This used to refuse anything above 24 bits, and the comment gave as one reason that
        // "ffmpeg's own FLAC encoder caps at 24 bits, reporting s32 (24 bit), so there is no
        // stream to gate it with". That was wrong, and worth recording as wrong: flacenc.c
        // writes 32 bits when bits_per_raw_sample says so and -strict experimental is given,
        // and says exactly that in the warning it prints otherwise. The gate generates its
        // fixtures that way.
        if (bitsPerSample > 32)
        {
            throw new NotSupportedException(
                $"FLAC: {bitsPerSample} bits per sample is beyond the format - STREAMINFO's "
              + "field is five bits plus one, so 32 is the maximum.");
        }

        streamInfo = new FlacStreamInfo(minBlockSize, maxBlockSize, minFrameSize, maxFrameSize,
            sampleRate, channelCount, bitsPerSample, totalSamples, md5);

        return true;
    }

    /// <summary>
    /// Decodes a FLAC frame and returns interleaved PCM samples.
    /// </summary>
    public bool DecodeFrame(ReadOnlySpan<byte> data, Span<int> output, out int samplesDecoded, out int bytesConsumed)
    {
        samplesDecoded = 0;
        bytesConsumed = 0;

        if (!ParseFrameHeader(data, out var frameHeader, out int headerSize))
            return false;

        // Create bitstream reader starting after header
        var reader = new FlacBitReader(data[headerSize..]);
        currentBlockSize = (int)frameHeader.BlockSize;

        // Decode each subframe
        int subframeBits = frameHeader.BitsPerSample;
        
        for (int ch = 0; ch < frameHeader.ChannelCount; ch++)
        {
            // Adjust bits for side channel in stereo decorrelation
            int channelBits = subframeBits;
            if (frameHeader.ChannelAssignment == FlacChannelAssignment.LeftSide && ch == 1)
                channelBits++; // Side needs extra bit
            else if (frameHeader.ChannelAssignment == FlacChannelAssignment.RightSide && ch == 0)
                channelBits++; // Side needs extra bit
            else if (frameHeader.ChannelAssignment == FlacChannelAssignment.MidSide && ch == 1)
                channelBits++; // Side needs extra bit

            if (!DecodeSubframe(ref reader, sampleBuffers[ch], currentBlockSize, channelBits))
                return false;
        }

        // Apply channel decorrelation
        // THE 33-BIT PATH RUNS FIRST AND SEPARATELY, as it does in the C: decorrelate_33bps
        // writes the missing channel into the ordinary 32-bit buffers, and then the INDEPENDENT
        // decorrelation runs - flac_decode_frame calls s->dsp.decorrelate[0], not
        // decorrelate[ch_mode], once it has done that. Running both would undo it.
        if (frameHeader.BitsPerSample == 32
            && frameHeader.ChannelAssignment != FlacChannelAssignment.Independent)
        {
            ApplyChannelDecorrelation33(frameHeader.ChannelAssignment, currentBlockSize);
        }
        else
        {
            ApplyChannelDecorrelation(frameHeader.ChannelAssignment, frameHeader.ChannelCount,
                                      currentBlockSize);
        }

        // Align to byte boundary
        reader.AlignToByte();

        // Skip CRC-16 footer
        reader.SkipBits(16);

        // Interleave output
        int outputIndex = 0;
        for (int s = 0; s < currentBlockSize; s++)
        {
            for (int ch = 0; ch < frameHeader.ChannelCount; ch++)
            {
                output[outputIndex++] = sampleBuffers[ch][s];
            }
        }

        samplesDecoded = currentBlockSize;
        bytesConsumed = headerSize + (reader.BitsRead + 7) / 8;
        
        return true;
    }

    /// <summary>
    /// Parses a FLAC frame header.
    /// </summary>
    /// <summary>
    /// <c>ff_flac_decode_frame_header</c>: the frame header, validated.
    /// </summary>
    /// <remarks>
    /// Every rejection here is one the C makes, and they are what make a header *detectable*
    /// rather than merely parseable. This used to compute the CRC-8 and discard the result
    /// ("CRC mismatch - but we'll continue for now"), and to accept the three reserved codes by
    /// substituting a value from STREAMINFO. On a valid stream none of that shows, which is why
    /// nine bit-exact conformance streams never caught it; but a frame header is found by trying
    /// every 0xFF 0xF8 byte pair in the stream and asking whether it parses, and FLAC frame data
    /// is full of such pairs. Without the CRC and the reserved-code checks, almost every one of
    /// them answers yes.
    /// <para>
    /// A sample rate, block size or sample size of zero is a different thing from a reserved
    /// code: the C's tables define 0 as "take it from STREAMINFO", so those stay substitutions.
    /// </para>
    /// </remarks>
    public bool ParseFrameHeader(ReadOnlySpan<byte> data, out FlacFrameHeader header, out int headerSize)
        => ParseFrameHeader(data, streamInfo, out header, out headerSize);

    /// <summary>
    /// The same, for a caller that holds the STREAMINFO but not a decoder.
    /// </summary>
    /// <remarks>
    /// <see cref="FlacParser"/> needs this and nothing else from the decoder, and a
    /// <see cref="FlacDecoder"/> carries 2.4 MB of sample buffers it would never use. In the C the
    /// split is the same: <c>ff_flac_decode_frame_header</c> is a free function in flac.c, and the
    /// "zero means take it from STREAMINFO" substitutions belong to the decoder in flacdec.c, so
    /// they are applied here only when a STREAMINFO is supplied.
    /// </remarks>
    public static bool ParseFrameHeader(ReadOnlySpan<byte> data, FlacStreamInfo? streamInfo,
                                       out FlacFrameHeader header, out int headerSize)
    {
        header = default;
        headerSize = 0;

        if (data.Length < 5)
            return false;

        // Sync code: the top fifteen bits are 0x7FFC.
        if (data[0] != 0xFF || (data[1] & 0xFC) != 0xF8)
            return false;

        bool variableBlockSize = (data[1] & 0x01) != 0;

        int blockSizeCode = data[2] >> 4;
        int sampleRateCode = data[2] & 0x0F;
        int channelCode = data[3] >> 4;
        int bitsPerSampleCode = (data[3] >> 1) & 0x07;

        // Reserved codes. The C logs and returns AVERROR_INVALIDDATA for each of these.
        if (blockSizeCode == 0)        // reserved blocksize code
            return false;
        if (sampleRateCode == 0x0F)    // illegal sample rate code
            return false;
        if (bitsPerSampleCode == 3)    // invalid sample size code
            return false;
        if ((data[3] & 0x01) != 0)     // broken stream, invalid padding
            return false;

        int offset = 4;

        // Frame or sample number, GET_UTF8. The C's macro validates as it goes: a leading byte
        // that is itself a continuation byte or >= 0xFE is an error, and every following byte
        // must be 10xxxxxx.
        if (!TryReadUtf8Number(data, ref offset, out ulong frameOrSampleNumber))
            return false;

        uint blockSize = BlockSizeLookup[blockSizeCode];
        if (blockSizeCode == 6)
        {
            if (offset + 1 > data.Length) return false;
            blockSize = (uint)(data[offset++] + 1);
        }
        else if (blockSizeCode == 7)
        {
            if (offset + 2 > data.Length) return false;
            blockSize = (uint)((data[offset] << 8) | data[offset + 1]) + 1;
            offset += 2;
        }

        uint sampleRate = SampleRateLookup[sampleRateCode];
        if (sampleRateCode == 12)
        {
            if (offset + 1 > data.Length) return false;
            sampleRate = (uint)(data[offset++] * 1000);
        }
        else if (sampleRateCode == 13)
        {
            if (offset + 2 > data.Length) return false;
            sampleRate = (uint)((data[offset] << 8) | data[offset + 1]);
            offset += 2;
        }
        else if (sampleRateCode == 14)
        {
            if (offset + 2 > data.Length) return false;
            sampleRate = (uint)(((data[offset] << 8) | data[offset + 1]) * 10);
            offset += 2;
        }
        else if (sampleRate == 0 && streamInfo.HasValue)
        {
            sampleRate = streamInfo.Value.SampleRate;
        }

        if (blockSize == 0 && streamInfo.HasValue)
            blockSize = streamInfo.Value.MaxBlockSize;

        byte channelCount;
        FlacChannelAssignment channelAssignment;

        if (channelCode < 8)
        {
            channelCount = (byte)(channelCode + 1);
            channelAssignment = FlacChannelAssignment.Independent;
        }
        else if (channelCode == 8)
        {
            channelCount = 2;
            channelAssignment = FlacChannelAssignment.LeftSide;
        }
        else if (channelCode == 9)
        {
            channelCount = 2;
            channelAssignment = FlacChannelAssignment.RightSide;
        }
        else if (channelCode == 10)
        {
            channelCount = 2;
            channelAssignment = FlacChannelAssignment.MidSide;
        }
        else
        {
            return false; // invalid channel mode
        }

        byte bitsPerSample = BitsPerSampleLookup[bitsPerSampleCode];
        if (bitsPerSample == 0 && streamInfo.HasValue)
            bitsPerSample = streamInfo.Value.BitsPerSample;

        if (offset + 1 > data.Length)
            return false;
        byte crc8 = data[offset++];

        // The CRC-8 runs over the whole header including its own byte, so a good header gives 0.
        if (CalculateCrc8(data[..offset]) != 0)
            return false;

        header = new FlacFrameHeader(variableBlockSize, blockSize, sampleRate,
            channelCount, channelAssignment, bitsPerSample, frameOrSampleNumber, crc8);
        headerSize = offset;

        return true;
    }

    /// <summary>
    /// Decodes a single subframe.
    /// </summary>
    private bool DecodeSubframe(ref FlacBitReader reader, int[] output, int blockSize, int bitsPerSample)
    {
        // Zero-padding bit (must be 0)
        if (reader.ReadBits(1) != 0)
            return false;

        // Subframe type (6 bits)
        int typeCode = (int)reader.ReadBits(6);

        // Wasted bits per sample flag
        bool hasWastedBits = reader.ReadBits(1) == 1;
        int wastedBits = 0;
        if (hasWastedBits)
        {
            // Read unary-coded wasted bits count
            while (reader.ReadBits(1) == 0)
                wastedBits++;
            wastedBits++;
        }

        int effectiveBits = bitsPerSample - wastedBits;

        // THIRTY-THREE BITS IS A DIFFERENT SET OF DECODERS, not a wider accumulator in these
        // ones. A 32-bit stream's side channel needs 33 bits, so the C carries that channel in
        // an int64 buffer with its own constant, verbatim, fixed and LPC paths, and leaves
        // everything else - the other channel, the residuals, the coefficients - 32-bit.
        //
        // The test is on the bits AFTER the wasted ones come off, exactly as the C's "bps < 33"
        // is: a subframe that declares wasted bits is decoded narrow and shifted up into the
        // wide buffer afterwards.
        bool wide = effectiveBits >= 33;

        // Determine subframe type and decode
        if (typeCode == 0)
        {
            // Constant subframe
            if (wide)
            {
                WidePaths.Constant33++;
                long value64 = reader.ReadSignedBits64(33);
                for (int i = 0; i < blockSize; i++)
                    sampleBuffer33[i] = value64;
            }
            else
            {
                int value = reader.ReadSignedBits(effectiveBits);
                for (int i = 0; i < blockSize; i++)
                    output[i] = value;
            }
        }
        else if (typeCode == 1)
        {
            // Verbatim subframe
            if (wide)
            {
                WidePaths.Verbatim33++;
                for (int i = 0; i < blockSize; i++)
                    sampleBuffer33[i] = reader.ReadSignedBits64(33);
            }
            else
            {
                for (int i = 0; i < blockSize; i++)
                    output[i] = reader.ReadSignedBits(effectiveBits);
            }
        }
        else if (typeCode >= 8 && typeCode <= 12)
        {
            // Fixed predictor (order 0-4)
            int order = typeCode - 8;

            if (wide)
            {
                WidePaths.Fixed33++;
                WidePaths.Fixed33Orders |= 1 << order;
                if (!DecodeFixedSubframe33(ref reader, blockSize, order))
                    return false;
            }
            else
            {
                if (effectiveBits == 32)
                    WidePaths.Narrow32++;

                if (!DecodeFixedSubframe(ref reader, output, blockSize, effectiveBits, order))
                    return false;
            }
        }
        else if (typeCode >= 32 && typeCode <= 63)
        {
            // LPC predictor (order 1-32)
            int order = typeCode - 31;

            if (wide)
            {
                WidePaths.Lpc33++;
                WidePaths.Lpc33Orders |= 1u << (order - 1);
                if (!DecodeLpcSubframe33(ref reader, blockSize, order))
                    return false;
            }
            else
            {
                if (effectiveBits == 32)
                    WidePaths.Narrow32++;

                if (!DecodeLpcSubframe(ref reader, output, blockSize, effectiveBits, order))
                    return false;
            }
        }
        else
        {
            return false; // Reserved or invalid
        }

        // THE WASTED-BIT SHIFT HAPPENS ONCE, HERE, which is where the C does it -
        // s->dsp.wasted32 or s->dsp.wasted33, after the subframe has been decoded unshifted.
        // The four branches above used to shift as they wrote and this block shifted again for
        // the 33-bit case, so a 32-bit stereo stream whose side channel declared wasted bits
        // was shifted TWICE: both output channels came out identical because the side channel
        // had overflowed, and position 3 of the first frame was already past 2^31. The
        // wasted33 counter is what made it visible - the fixtures reached that path only once
        // the stereo sources were made genuinely different.
        //
        // THE WIDE CASE MOVES BUFFERS: flac_wasted_33_c reads the NARROW buffer and writes the
        // WIDE one. A subframe of a 32-bit stream declaring wasted bits was decoded at
        // 33 - wasted bits, which fits an int, and this shift is what makes it 33-bit again.
        if (wastedBits > 0)
        {
            if (wastedBits + effectiveBits == 33)
            {
                WidePaths.Wasted33++;
                for (int i = 0; i < blockSize; i++)
                    sampleBuffer33[i] = (long)output[i] << wastedBits;
            }
            else if (wastedBits < 32)
            {
                // The C's own guard. A shift of 32 or more is undefined in C and silently
                // becomes a shift of zero in C#, so neither language does the obvious thing;
                // the subframe is left as decoded, which is what the C leaves it as.
                for (int i = 0; i < blockSize; i++)
                    output[i] <<= wastedBits;
            }
        }

        return true;
    }

    /// <summary>
    /// <c>decode_subframe_fixed_33bps</c>: the fixed predictor with a 64-bit output.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The residuals stay 32-bit - they are the same Rice-coded values as any other subframe -
    /// and only the running reconstruction is wide. The warmup samples are read at 33 bits.
    /// </para>
    /// <para>
    /// <b>This is the C's <c>DECODER_SUBFRAME_FIXED_WIDE</c> macro, which it instantiates twice:
    /// once over an int32 buffer (<c>decode_subframe_fixed_wide</c>) and once over an int64 one
    /// (this).</b> The arithmetic is an explicit polynomial rather than the chain of running
    /// sums <c>decode_subframe_fixed</c> uses, because that chain relies on 32-bit wraparound at
    /// every step. <see cref="DecodeFixedSubframe"/> is the int32 instantiation and accumulates
    /// in <c>long</c> for the same reason.
    /// </para>
    /// </remarks>
    private bool DecodeFixedSubframe33(ref FlacBitReader reader, int blockSize, int order)
    {
        for (int i = 0; i < order; i++)
            sampleBuffer33[i] = reader.ReadSignedBits64(33);

        if (!DecodeResidual(ref reader, lpcResidual, blockSize, order))
            return false;

        long[] decoded = sampleBuffer33;

        switch (order)
        {
            case 0:
                for (int i = order; i < blockSize; i++)
                    decoded[i] = lpcResidual[i - order];
                break;
            case 1:
                for (int i = order; i < blockSize; i++)
                    decoded[i] = lpcResidual[i - order] + decoded[i - 1];
                break;
            case 2:
                for (int i = order; i < blockSize; i++)
                    decoded[i] = lpcResidual[i - order] + (2 * decoded[i - 1]) - decoded[i - 2];
                break;
            case 3:
                for (int i = order; i < blockSize; i++)
                {
                    decoded[i] = lpcResidual[i - order] + (3 * decoded[i - 1])
                                 - (3 * decoded[i - 2]) + decoded[i - 3];
                }
                break;
            case 4:
                for (int i = order; i < blockSize; i++)
                {
                    decoded[i] = lpcResidual[i - order] + (4 * decoded[i - 1])
                                 - (6 * decoded[i - 2]) + (4 * decoded[i - 3]) - decoded[i - 4];
                }
                break;
            default:
                return false;
        }

        return true;
    }

    /// <summary>
    /// <c>decode_subframe_lpc_33bps</c> with <c>flac_lpc_33_c</c>: the LPC predictor with a
    /// 64-bit output.
    /// </summary>
    /// <remarks>
    /// <b>The sum is shifted before it is added, and in 64 bits.</b> The C writes
    /// <c>decoded[j] = residual[i] + (sum &gt;&gt; qlevel)</c> with <c>sum</c> an
    /// <c>int64_t</c>, where the 16-bit path shifts a 32-bit accumulator and the ordinary
    /// 32-bit path shifts a 64-bit one and then truncates. Nothing is truncated here: the
    /// result is what the 33-bit channel carries.
    /// </remarks>
    private bool DecodeLpcSubframe33(ref FlacBitReader reader, int blockSize, int order)
    {
        for (int i = 0; i < order; i++)
            sampleBuffer33[i] = reader.ReadSignedBits64(33);

        int precision = (int)reader.ReadBits(4) + 1;
        if (precision == 16)
            return false;

        int shift = reader.ReadSignedBits(5);
        if (shift < 0)
            return false;

        Span<int> coefficients = stackalloc int[order];
        for (int i = 0; i < order; i++)
            coefficients[i] = reader.ReadSignedBits(precision);

        if (!DecodeResidual(ref reader, lpcResidual, blockSize, order))
            return false;

        long[] decoded = sampleBuffer33;

        for (int i = order; i < blockSize; i++)
        {
            // INDEXED FROM THE MOST RECENT SAMPLE, because this file reads the coefficients in
            // the order the bitstream gives them while the C reverses them at read time
            // (coeffs[pred_order - i - 1]) and then indexes forward. Same product; mixing the
            // two conventions would silently reverse the filter.
            long sum = 0;
            for (int j = 0; j < order; j++)
                sum += (long)coefficients[j] * decoded[i - 1 - j];

            decoded[i] = lpcResidual[i - order] + (sum >> shift);
        }

        return true;
    }

    /// <summary>
    /// Decodes a fixed predictor subframe.
    /// </summary>
    private bool DecodeFixedSubframe(ref FlacBitReader reader, int[] output, int blockSize, int bitsPerSample, int order)
    {
        // Read warmup samples
        for (int i = 0; i < order; i++)
            output[i] = reader.ReadSignedBits(bitsPerSample);

        // Decode residual
        if (!DecodeResidual(ref reader, lpcResidual, blockSize, order))
            return false;

        // Apply fixed prediction
        var coefficients = FixedCoefficients[order];
        
        for (int i = order; i < blockSize; i++)
        {
            long prediction = 0;
            for (int j = 0; j < order; j++)
                prediction += (long)coefficients[j] * output[i - 1 - j];
            
            output[i] = (int)prediction + lpcResidual[i - order];
        }

        return true;
    }

    /// <summary>
    /// Decodes an LPC predictor subframe.
    /// </summary>
    private bool DecodeLpcSubframe(ref FlacBitReader reader, int[] output, int blockSize, int bitsPerSample, int order)
    {
        // Read warmup samples
        for (int i = 0; i < order; i++)
            output[i] = reader.ReadSignedBits(bitsPerSample);

        // Read LPC parameters
        int precision = (int)reader.ReadBits(4) + 1;
        if (precision == 16) // All 1s = invalid
            return false;

        int shift = reader.ReadSignedBits(5);

        // Read quantized LPC coefficients
        Span<int> lpcCoefficients = stackalloc int[order];
        for (int i = 0; i < order; i++)
            lpcCoefficients[i] = reader.ReadSignedBits(precision);

        // Decode residual
        if (!DecodeResidual(ref reader, lpcResidual, blockSize, order))
            return false;

        // Apply LPC prediction. The accumulator is 64-bit, which is flac_lpc_32_c; the C also
        // has a 32-bit one (flac_lpc_16_c) and picks it when the sum provably cannot overflow -
        // bps + coeff_prec + log2(order) <= 32 - so the two agree wherever that holds, which is
        // why this one path serves both.
        for (int i = order; i < blockSize; i++)
        {
            long prediction = 0;
            for (int j = 0; j < order; j++)
                prediction += (long)lpcCoefficients[j] * output[i - 1 - j];

            output[i] = (int)(prediction >> shift) + lpcResidual[i - order];
        }

        // AND WHERE IT DOES NOT HOLD, the C reproduces the 32-bit wraparound afterwards, for a
        // stream of 16 bits or fewer.
        if (bitsPerSample <= 16 && bitsPerSample + precision + Log2(order) > 32)
        {
            WidePaths.RemodulateCalled++;
            if (LpcAnalyzeRemodulate(output, lpcCoefficients, order, shift, blockSize,
                                     bitsPerSample))
            {
                WidePaths.RemodulateApplied++;
            }
        }

        return true;
    }

    /// <summary>
    /// <c>lpc_analyze_remodulate</c>: redo a 16-bit subframe's filter with 32-bit wraparound.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>It exists for files an old lavc wrote.</b> That encoder's LPC relied on a 32-bit
    /// accumulator wrapping, so a stream it produced can decode to samples outside its own
    /// declared bit depth, and decoding it with a 64-bit accumulator gives different audio. The
    /// C keeps a <c>use_buggy_lpc</c> option for the same files, and runs this pass whenever it
    /// used the wide accumulator on a stream of 16 bits or fewer. It demodulates with the wide
    /// arithmetic and remodulates with narrow, which is what reproduces the wrap.
    /// </para>
    /// <para>
    /// <b>The first loop is the test, and it is why a valid stream passes straight through.</b>
    /// <c>sigma</c> ORs every sample with half the range added, so it stays below the full range
    /// exactly while every sample is inside the declared bit depth - which a well-formed stream
    /// guarantees. <b>Nothing in this tree can currently reach past that early return</b>: a
    /// 16-bit stream with a 15-bit coefficient precision and order 32 was generated to force the
    /// wide accumulator, and our decode of it already matched ffmpeg sample for sample. It is
    /// ported because the files it is for exist in the world, and recorded as unexercised rather
    /// than claimed - there is no FLAC shadow DLL to compare the function against directly.
    /// </para>
    /// <para>
    /// The C's second loop walks a pointer and writes <c>decoded[j]</c> with <c>j == order</c>
    /// after the inner loop, which is the sample being reconstructed; here the walk is an index,
    /// so it writes <c>decoded[i]</c>.
    /// </para>
    /// </remarks>
    private static bool LpcAnalyzeRemodulate(int[] decoded, ReadOnlySpan<int> coefficients,
                                             int order, int qlevel, int length,
                                             int bitsPerSample)
    {
        int halfRange = 1 << (bitsPerSample - 1);
        uint sigma = 0;

        for (int i = order; i < length; i++)
            sigma |= (uint)(decoded[i] + halfRange);

        if (sigma < (uint)(2 * halfRange))
            return false;

        // Demodulate with the wide accumulator...
        for (int i = length - 1; i >= order; i--)
        {
            long p = 0;
            for (int j = 0; j < order; j++)
                p += (long)coefficients[j] * decoded[i - 1 - j];

            decoded[i] -= (int)(p >> qlevel);
        }

        // ...and remodulate with a narrow one, which is where the wraparound comes back.
        for (int i = order; i < length; i++)
        {
            int p = 0;
            for (int j = 0; j < order; j++)
                p += coefficients[j] * decoded[i - 1 - j];

            decoded[i] += p >> qlevel;
        }

        return true;
    }

    /// <summary><c>av_log2</c>: the index of the highest set bit, and 0 for 0.</summary>
    private static int Log2(int value) =>
        value <= 0 ? 0 : 31 - System.Numerics.BitOperations.LeadingZeroCount((uint)value);


    /// <summary>
    /// Decodes residual using Rice coding.
    /// Matches FFmpeg's decode_residuals() in flacdec.c.
    /// </summary>
    private bool DecodeResidual(ref FlacBitReader reader, int[] residual, int blockSize, int predictorOrder)
    {
        int method = (int)reader.ReadBits(2);
        if (method > 1)
            return false;

        int riceParameterBits = (method == 0) ? 4 : 5;
        int escapeCode = (1 << riceParameterBits) - 1;

        int partitionOrder = (int)reader.ReadBits(4);
        int partitionCount = 1 << partitionOrder;
        int samplesPerPartition = blockSize >> partitionOrder;

        // Validate: blockSize must be divisible by partitionCount
        if (samplesPerPartition << partitionOrder != blockSize)
            return false;
        if (predictorOrder > samplesPerPartition)
            return false;

        int residualIndex = 0;
        // First partition: skip warmup samples (already decoded as part of subframe)
        int sampleIndex = predictorOrder;

        for (int partition = 0; partition < partitionCount; partition++)
        {
            int riceParameter = (int)reader.ReadBits(riceParameterBits);
            int samplesToRead = samplesPerPartition - sampleIndex;

            if (riceParameter == escapeCode)
            {
                int rawBits = (int)reader.ReadBits(5);
                for (int i = 0; i < samplesToRead; i++)
                {
                    if (!reader.HasData) return false;
                    residual[residualIndex++] = (rawBits > 0) ? reader.ReadSignedBits(rawBits) : 0;
                }
            }
            else
            {
                for (int i = 0; i < samplesToRead; i++)
                {
                    if (!reader.HasData) return false;

                    // Read unary quotient
                    int quotient = 0;
                    while (reader.HasData && reader.ReadBits(1) == 0)
                        quotient++;

                    // Read binary remainder
                    uint remainder = (riceParameter > 0) ? reader.ReadBits(riceParameter) : 0;

                    // UNSIGNED, AND THE SHIFT IS WHY. The zigzag is (v >> 1) ^ -(v & 1) over an
                    // UNSIGNED v in the C (get_sr_golomb_flac), so the shift is logical. Held in
                    // an int, a residual above 2^31 - which a 32-bit stream produces constantly -
                    // goes negative, the shift keeps the sign bit, and the sample comes out
                    // exactly 2^31 wrong. Everything after it in the subframe is then wrong too,
                    // because the predictor feeds on it.
                    //
                    // No stream below 25 bits per sample can reach that magnitude, which is why
                    // nine FLAC conformance streams and the whole FATE set never showed it. It
                    // appeared on the first 32-bit file, at the first PREDICTED sample of the
                    // first frame - the warmup samples are read raw and were right, which is
                    // what pointed at the residual rather than the reader.
                    uint value = ((uint)quotient << riceParameter) | remainder;
                    residual[residualIndex++] = (int)((value >> 1) ^ (0u - (value & 1)));
                }
            }

            sampleIndex = 0; // Subsequent partitions start at 0
        }

        return true;
    }

    /// <summary>
    /// Applies channel decorrelation for stereo modes.
    /// </summary>
    private void ApplyChannelDecorrelation(FlacChannelAssignment assignment, int channelCount, int blockSize)
    {
        if (channelCount != 2 || assignment == FlacChannelAssignment.Independent)
            return;

        int[] left = sampleBuffers[0];
        int[] right = sampleBuffers[1];

        switch (assignment)
        {
            case FlacChannelAssignment.LeftSide:
                // Right = Left - Side
                for (int i = 0; i < blockSize; i++)
                    right[i] = left[i] - right[i];
                break;

            case FlacChannelAssignment.RightSide:
                // Left = Side + Right
                for (int i = 0; i < blockSize; i++)
                    left[i] = left[i] + right[i];
                break;

            case FlacChannelAssignment.MidSide:
                // FFmpeg: a = (unsigned)mid; b = side; a -= b>>1; left = a+b; right = a;
                for (int i = 0; i < blockSize; i++)
                {
                    uint a = (uint)left[i];
                    int b = right[i];
                    a -= (uint)(b >> 1);
                    left[i] = (int)(a + (uint)b);
                    right[i] = (int)a;
                }
                break;
        }
    }

    /// <summary>
    /// Reads a UTF-8 style variable-length integer.
    /// </summary>
    /// <summary>
    /// <c>GET_UTF8</c>: the frame or sample number, in FLAC's extended UTF-8 coding.
    /// </summary>
    /// <remarks>
    /// This is the C macro's own algorithm rather than a chain of mask tests, because the macro
    /// validates as it walks and the chain did not: the previous version fell back to "treat as
    /// a single byte" for a malformed leading byte and masked every continuation byte with 0x3F
    /// without checking that it was a continuation byte at all. Both turn an invalid header into
    /// a plausible one, which is exactly what a frame-header search must not accept. <c>top</c>
    /// starts at bit 6 and walks up, so the loop runs once per leading one-bit.
    /// </remarks>
    private static bool TryReadUtf8Number(ReadOnlySpan<byte> data, ref int offset, out ulong value)
    {
        value = 0;
        if (offset >= data.Length)
            return false;

        ulong val = data[offset++];
        uint top = ((uint)val & 128) >> 1;

        // A continuation byte cannot lead, and 0xFE/0xFF are not valid leading bytes.
        if ((val & 0xC0) == 0x80 || val >= 0xFE)
            return false;

        while ((val & top) != 0)
        {
            if (offset >= data.Length)
                return false;
            uint tmp = (uint)(data[offset++] - 128);
            if ((tmp >> 6) != 0)
                return false;
            val = (val << 6) + tmp;
            top <<= 5;
        }

        value = val & (((ulong)top << 1) - 1);
        return true;
    }

    /// <summary>
    /// <c>decorrelate_33bps</c>: the stereo modes when the side channel needs 33 bits.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One channel of the pair was decoded into the 64-bit buffer and the other into the
    /// ordinary 32-bit one; this writes the missing channel back into 32 bits, after which the
    /// pair is an ordinary independent stereo frame. Which channel is wide follows from the
    /// mode: it is the SIDE channel, which is the second for left-side and mid-side and the
    /// first for right-side.
    /// </para>
    /// <para>
    /// <b>The arithmetic is unsigned in the C and the wraparound is the point.</b> The side
    /// channel can hold values no int can, and the result of the subtraction is defined to be
    /// the 32-bit truncation of it; that is what makes a 32-bit stream decodable into 32-bit
    /// samples at all. The mid-side case takes the low bit off the side before halving it, in
    /// that order, exactly as the 16- and 24-bit path does.
    /// </para>
    /// </remarks>
    private void ApplyChannelDecorrelation33(FlacChannelAssignment assignment, int blockSize)
    {
        int[] left = sampleBuffers[0];
        int[] right = sampleBuffers[1];
        long[] side = sampleBuffer33;

        switch (assignment)
        {
            case FlacChannelAssignment.LeftSide:
                WidePaths.LeftSide33++;
                for (int i = 0; i < blockSize; i++)
                    right[i] = (int)((ulong)(long)left[i] - (ulong)side[i]);
                break;

            case FlacChannelAssignment.RightSide:
                WidePaths.RightSide33++;
                for (int i = 0; i < blockSize; i++)
                    left[i] = (int)((ulong)(long)right[i] + (ulong)side[i]);
                break;

            case FlacChannelAssignment.MidSide:
                WidePaths.MidSide33++;
                for (int i = 0; i < blockSize; i++)
                {
                    ulong a = (ulong)(long)left[i];
                    long b = side[i];
                    a -= (ulong)(b >> 1);
                    left[i] = (int)(a + (ulong)b);
                    right[i] = (int)a;
                }
                break;
        }
    }

    /// <summary>
    /// Calculates CRC-8 for frame header verification.
    /// </summary>
    public static byte CalculateCrc8(ReadOnlySpan<byte> data)
    {
        byte crc = 0;
        foreach (byte b in data)
            crc = Crc8Table[crc ^ b];
        return crc;
    }

    /// <summary>
    /// Calculates CRC-16 for frame verification.
    /// </summary>
    public static ushort CalculateCrc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (byte b in data)
            crc = (ushort)((crc << 8) ^ Crc16Table[(crc >> 8) ^ b]);
        return crc;
    }

    /// <summary>
    /// Generates CRC-8 lookup table.
    /// </summary>
    private static byte[] GenerateCrc8Table()
    {
        const byte polynomial = 0x07; // CRC-8 polynomial
        byte[] table = new byte[256];
        
        for (int i = 0; i < 256; i++)
        {
            byte crc = (byte)i;
            for (int j = 0; j < 8; j++)
            {
                if ((crc & 0x80) != 0)
                    crc = (byte)((crc << 1) ^ polynomial);
                else
                    crc <<= 1;
            }
            table[i] = crc;
        }
        
        return table;
    }

    /// <summary>
    /// Generates CRC-16 lookup table.
    /// </summary>
    private static ushort[] GenerateCrc16Table()
    {
        const ushort polynomial = 0x8005; // CRC-16-IBM polynomial
        ushort[] table = new ushort[256];
        
        for (int i = 0; i < 256; i++)
        {
            ushort crc = (ushort)(i << 8);
            for (int j = 0; j < 8; j++)
            {
                if ((crc & 0x8000) != 0)
                    crc = (ushort)((crc << 1) ^ polynomial);
                else
                    crc <<= 1;
            }
            table[i] = crc;
        }
        
        return table;
    }

    /// <summary>
    /// Finds the next FLAC frame sync in the data.
    /// </summary>
    public static int FindFrameSync(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length - 1; i++)
        {
            if (data[i] == 0xFF && (data[i + 1] & 0xFC) == 0xF8)
                return i;
        }
        return -1;
    }
}

/// <summary>
/// Bitstream reader for FLAC decoding.
/// </summary>
internal ref struct FlacBitReader
{
    private readonly ReadOnlySpan<byte> data;
    private int bytePosition;
    private int bitPosition;

    public int BitsRead => bytePosition * 8 + bitPosition;

    public bool HasData => bytePosition < data.Length;

    public FlacBitReader(ReadOnlySpan<byte> data)
    {
        this.data = data;
        bytePosition = 0;
        bitPosition = 0;
    }

    /// <summary>
    /// Reads up to 32 bits.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadBits(int count)
    {
        if (count == 0)
            return 0;

        uint result = 0;
        int remaining = count;

        while (remaining > 0)
        {
            if (bytePosition >= data.Length)
                return result;

            int bitsInCurrentByte = 8 - bitPosition;
            int bitsToRead = Math.Min(bitsInCurrentByte, remaining);
            
            int shift = bitsInCurrentByte - bitsToRead;
            uint mask = (uint)((1 << bitsToRead) - 1);
            uint bits = (uint)((data[bytePosition] >> shift) & mask);
            
            result = (result << bitsToRead) | bits;
            remaining -= bitsToRead;
            
            bitPosition += bitsToRead;
            if (bitPosition >= 8)
            {
                bitPosition = 0;
                bytePosition++;
            }
        }

        return result;
    }

    /// <summary>
    /// Reads signed bits using two's complement.
    /// </summary>
    /// <remarks>
    /// <b>A count of 32 took a different path and it used to be wrong.</b> C# masks a shift
    /// count on a 32-bit operand to five bits, so <c>uint.MaxValue &lt;&lt; 32</c> is
    /// <c>uint.MaxValue &lt;&lt; 0</c> - every value with its top bit set came back as -1
    /// rather than itself. Nothing noticed while the decoder refused anything above 24 bits per
    /// sample; a 32-bit stream's warmup samples are read at exactly this width. At 32 bits the
    /// value already fills the result and no extension is wanted, which is what the guard says
    /// now.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadSignedBits(int count)
    {
        uint value = ReadBits(count);

        if (count < 32 && (value & (1u << (count - 1))) != 0)
            value |= uint.MaxValue << count;

        return (int)value;
    }

    /// <summary>
    /// <c>get_sbits64</c>: a signed read wider than 32 bits, for FLAC's 33-bit side channel.
    /// </summary>
    /// <remarks>
    /// A 32-bit stream's side channel needs 33 bits, which is the whole reason the C has a
    /// second set of subframe decoders. Read in two halves because <see cref="ReadBits"/>
    /// returns a <c>uint</c>.
    /// </remarks>
    public long ReadSignedBits64(int count)
    {
        if (count <= 32)
            return ReadSignedBits(count);

        int high = count - 32;
        ulong value = ((ulong)ReadBits(high) << 32) | ReadBits(32);

        if ((value & (1UL << (count - 1))) != 0)
            value |= ulong.MaxValue << count;

        return (long)value;
    }

    /// <summary>
    /// Skips the specified number of bits.
    /// </summary>
    public void SkipBits(int count)
    {
        int totalBits = bitPosition + count;
        bytePosition += totalBits / 8;
        bitPosition = totalBits % 8;
    }

    /// <summary>
    /// Aligns to the next byte boundary.
    /// </summary>
    public void AlignToByte()
    {
        if (bitPosition != 0)
        {
            bitPosition = 0;
            bytePosition++;
        }
    }
}
