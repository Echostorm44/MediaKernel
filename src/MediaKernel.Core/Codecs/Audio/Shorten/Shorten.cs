// Shorten decoder: a translation of libavcodec/shorten.c.
//
// WHY THIS FORMAT. Shorten is the lossless codec the live-music trading community standardised
// on before FLAC existed - etree, Dime, the whole concert-archive world - so a collector who
// moves off MediaMonkey arrives with thousands of .shn files and expects them tagged, gapless
// and rated like anything else. It is the one hole in a lossless tier that otherwise covers
// FLAC, ALAC, APE, WavPack, Musepack and TTA.
//
// HOW IT WORKS, in one paragraph. The stream is a sequence of Rice-coded commands rather than
// frames: four fixed-order prediction commands (DIFF0..DIFF3), one for arbitrary-order LPC
// (QLPC), one for silence (ZERO), and four that are not audio at all - BLOCKSIZE, BITSHIFT,
// VERBATIM and QUIT. Channels are interleaved one block at a time, so a frame comes out only
// when the last channel of a block has been read. There is no frame header and no sync word
// anywhere after the magic, which is why the decoder is stateful across packets and why its
// bit position has to survive between calls.

using System;
using MediaKernel.Core.Codecs;

namespace MediaKernel.Core.Codecs.Audio.Shorten;

/// <summary>
/// The Rice/Golomb reader Shorten uses, MSB-first. <c>get_ur_golomb_shorten</c> and
/// <c>get_sr_golomb_shorten</c> from libavcodec/golomb.h, over libavcodec's <c>GetBitContext</c>.
/// </summary>
/// <remarks>
/// <para>
/// Both resolve to <c>get_ur_golomb_jpegls(gb, k, INT_MAX, 0)</c>. With <c>limit</c> at
/// <c>INT_MAX</c> and <c>esc_len</c> at zero, two of that function's three arms are unreachable:
/// the escape arm needs a non-zero <c>esc_len</c> and the failure arm needs <c>i</c> to reach
/// <c>limit - 1</c>. What is left is a plain Rice code - unary quotient, then <c>k</c> binary
/// bits - and the <c>show_bits_long</c> fast path above it computes exactly that in a different
/// way. This reads the unary part a bit at a time, which is the slow arm of the C and gives the
/// same answer.
/// </para>
/// <para>
/// <b>The unary loop stops at the end of the buffer</b>, as the C's
/// <c>get_bits_left(gb) &gt; 0</c> condition does. Without that a truncated file spins to
/// <c>INT_MAX</c> instead of ending.
/// </para>
/// </remarks>
public ref struct ShortenBitReader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> buffer = data;
    private int bitPosition;

    /// <summary>Bits consumed so far: <c>get_bits_count</c>.</summary>
    public int BitsCount => bitPosition;

    /// <summary>Bits remaining: <c>get_bits_left</c>.</summary>
    public int BitsLeft => (buffer.Length * 8) - bitPosition;

    /// <summary>One bit, MSB-first. Past the end reads as zero, as FFmpeg's padded buffer does.</summary>
    public int GetBit()
    {
        int index = bitPosition >> 3;
        int bit = index < buffer.Length ? (buffer[index] >> (7 - (bitPosition & 7))) & 1 : 0;
        bitPosition++;
        return bit;
    }

    /// <summary><c>get_bits_long</c>. A count of zero reads nothing and returns zero.</summary>
    public int GetBitsLong(int count)
    {
        int value = 0;
        for (int i = 0; i < count; i++)
            value = (value << 1) | GetBit();
        return value;
    }

    public void SkipBits(int count) => bitPosition += count;

    /// <summary><c>get_ur_golomb_shorten</c>: unary quotient, then <paramref name="k"/> bits.</summary>
    public int GetUnsignedRice(int k)
    {
        int quotient = 0;
        while (GetBit() == 0 && BitsLeft > 0)
            quotient++;

        return GetBitsLong(k) + (quotient << k);
    }

    /// <summary>
    /// <c>get_sr_golomb_shorten</c>: the unsigned code at <c>k + 1</c>, zigzag-folded.
    /// </summary>
    /// <remarks>
    /// <b>The k is one larger than the caller's</b>, and the fold is
    /// <c>(uvar &gt;&gt; 1) ^ -(uvar &amp; 1)</c> - so the sign lives in the LOW bit, not in a
    /// separate sign bit. Version 0 of the format defined this differently, which is why the
    /// decoder subtracts one from every version-0 residual size rather than changing the reader.
    /// </remarks>
    public int GetSignedRice(int k)
    {
        uint value = (uint)GetUnsignedRice(k + 1);
        return (int)((value >> 1) ^ (uint)-(int)(value & 1));
    }
}

/// <summary>
/// <c>ShortenContext</c> and the functions over it: the Shorten decoder proper.
/// </summary>
/// <remarks>
/// The decoder is stateful across packets by construction - there is no framing in the stream -
/// so the bit position, the per-channel history and the running means all survive between calls.
/// <see cref="ShortenDecoderAdapter"/> owns the input buffering.
/// </remarks>
public sealed class ShortenDecoder
{
    private const int MaxChannels = 8;
    private const int MaxBlockSize = 65535;
    private const int OutBufferSize = 16384;

    private const int ULongSize = 2;
    private const int WaveFormatPcm = 0x0001;
    private const int DefaultBlockSize = 256;

    private const int TypeSize = 4;
    private const int ChanSize = 0;
    private const int LpcQSize = 2;
    private const int EnergySize = 3;
    private const int BitShiftSize = 2;

    private const int TypeS8 = 1;
    private const int TypeU8 = 2;
    private const int TypeS16Hl = 3;
    private const int TypeU16Hl = 4;
    private const int TypeS16Lh = 5;
    private const int TypeU16Lh = 6;

    private const int NWrapDefault = 3;
    private const int NSkipSize = 1;

    private const int LpcQuant = 5;
    private const int V2LpcQOffset = 1 << LpcQuant;

    private const int FnSize = 2;
    private const int FnDiff0 = 0;
    private const int FnDiff1 = 1;
    private const int FnDiff2 = 2;
    private const int FnDiff3 = 3;
    private const int FnQuit = 4;
    private const int FnBlocksize = 5;
    private const int FnBitshift = 6;
    private const int FnQlpc = 7;
    private const int FnZero = 8;
    private const int FnVerbatim = 9;

    private const int VerbatimCkSizeSize = 5;
    private const int VerbatimByteSize = 8;
    private const int CanonicalHeaderSize = 44;

    /// <summary><c>is_audio_command</c>: whether an FN_* command carries samples.</summary>
    private static ReadOnlySpan<byte> IsAudioCommand => [1, 1, 1, 1, 0, 0, 0, 1, 1, 0];

    /// <summary><c>fixed_coeffs</c>: the DIFF0..DIFF3 predictors, flattened three wide.</summary>
    private static ReadOnlySpan<int> FixedCoeffs =>
    [
        0,  0, 0,
        1,  0, 0,
        2, -1, 0,
        3, -3, 1,
    ];

    // decoded_base per channel, with decoded[] being the view nwrap samples in: the predictor
    // reads s->decoded[channel][-1] and further back, which is the previous block's tail.
    private int[][] decodedBase = [];
    private int[][] offset = [];
    private int[] coeffs = [];
    private readonly byte[] header = new byte[OutBufferSize];

    private int headerSize;
    private int version;
    private int currentChannel;
    private int bitshift;
    private int nmean;
    private int internalFtype;
    private int nwrap;
    private int blocksize;
    private int lpcqOffset;
    private bool swap;

    /// <summary>True once the 'ajkg' header has been read and the buffers exist.</summary>
    public bool GotHeader { get; private set; }

    /// <summary>True once FN_QUIT has been read: nothing after it is audio.</summary>
    public bool GotQuitCommand { get; private set; }

    public int Channels { get; private set; }

    public int SampleRate { get; private set; }

    public int BitsPerCodedSample { get; private set; }

    /// <summary>Samples per channel in the block a frame carries.</summary>
    public int BlockSize => blocksize;

    /// <summary>
    /// The sample format the file declares: <see cref="TypeU8"/> gives unsigned bytes and the
    /// two S16 types give signed 16-bit. The other three are rejected, as the C rejects them.
    /// </summary>
    public bool IsUnsignedEightBit => internalFtype == TypeU8;

    /// <summary>
    /// <c>allocate_buffers</c>. The per-channel history is <c>blocksize + nwrap</c> long and the
    /// first <c>nwrap</c> entries start at zero, which is what the predictor reads for block 0.
    /// </summary>
    private void AllocateBuffers()
    {
        int nblock = Math.Max(1, nmean);

        if (decodedBase.Length != Channels)
        {
            decodedBase = new int[Channels][];
            offset = new int[Channels][];
        }

        for (int chan = 0; chan < Channels; chan++)
        {
            if (offset[chan] == null || offset[chan].Length < nblock)
                offset[chan] = new int[nblock];

            int needed = blocksize + nwrap;
            if (decodedBase[chan] == null || decodedBase[chan].Length < needed)
                decodedBase[chan] = new int[needed];

            // Only the wrap region is cleared, as the C does - the rest is written before it
            // is read.
            Array.Clear(decodedBase[chan], 0, nwrap);
        }

        if (coeffs.Length < nwrap)
            coeffs = new int[nwrap];
    }

    /// <summary><c>get_uint</c>: a Rice-coded unsigned, with the k itself coded when version > 0.</summary>
    private int GetUint(ref ShortenBitReader reader, int k)
    {
        if (version != 0)
        {
            k = reader.GetUnsignedRice(ULongSize);
            if ((uint)k > 31u)
                throw new InvalidOperationException(
                    "shorten: a Rice parameter of " + k + " was coded where the format allows "
                  + "at most 31. The stream is damaged or is not Shorten.");
        }

        return reader.GetUnsignedRice(k);
    }

    /// <summary>
    /// <c>fix_bitshift</c>: put back the low zero bits the encoder removed.
    /// </summary>
    /// <remarks>
    /// A shift of 32 zeroes the block rather than being undefined, which is the C's own special
    /// case; the multiply by <c>1U &lt;&lt; bitshift</c> is unsigned and is allowed to wrap.
    /// </remarks>
    private void FixBitshift(int[] buffer, int at)
    {
        if (bitshift == 32)
        {
            Array.Clear(buffer, at, blocksize);
        }
        else if (bitshift != 0)
        {
            unchecked
            {
                for (int i = 0; i < blocksize; i++)
                    buffer[at + i] *= 1 << bitshift;
            }
        }
    }

    /// <summary>
    /// <c>init_offset</c>: the running mean starts at the midpoint of the sample format.
    /// </summary>
    private void InitOffset()
    {
        int mean;
        switch (internalFtype)
        {
            case TypeU8:
                mean = 0x80;
                break;
            case TypeS16Hl:
            case TypeS16Lh:
                mean = 0;
                break;
            default:
                throw new NotSupportedException(
                    "shorten: internal file type " + internalFtype + " is one of TYPE_S8, "
                  + "TYPE_U16HL or TYPE_U16LH. FFmpeg returns AVERROR_PATCHWELCOME for all "
                  + "three, so there is no reference decode to match and this refuses rather "
                  + "than guessing at the sample format.");
        }

        int nblock = Math.Max(1, nmean);
        for (int chan = 0; chan < Channels; chan++)
            for (int i = 0; i < nblock; i++)
                offset[chan][i] = mean;
    }

    /// <summary>
    /// <c>decode_wave_header</c>: the RIFF header Shorten stores verbatim at the front.
    /// </summary>
    /// <remarks>
    /// This is where the sample rate comes from. Shorten's own header carries the channel count
    /// and the sample type but <b>not the rate</b> - the rate is only in the embedded WAV or
    /// AIFF header, which is itself Rice-coded inside the first VERBATIM command.
    /// </remarks>
    private void DecodeWaveHeader(ReadOnlySpan<byte> data)
    {
        var reader = new ByteStreamReader(data);

        if (reader.GetLe32() != Tag('R', 'I', 'F', 'F'))
            throw new InvalidOperationException("shorten: the verbatim header has no RIFF tag.");

        reader.Skip(4); // chunk size

        if (reader.GetLe32() != Tag('W', 'A', 'V', 'E'))
            throw new InvalidOperationException("shorten: the verbatim header has no WAVE tag.");

        int length;
        while (reader.GetLe32() != Tag('f', 'm', 't', ' '))
        {
            length = reader.GetLe32();
            reader.Skip(length);
            if (length < 0 || reader.BytesLeft < 16)
                throw new InvalidOperationException(
                    "shorten: the verbatim RIFF header has no fmt chunk.");
        }

        length = reader.GetLe32();
        if (length < 16)
            throw new InvalidOperationException(
                "shorten: the verbatim fmt chunk is " + length + " bytes, under the 16 a PCM "
              + "format needs.");

        int waveFormat = reader.GetLe16();
        if (waveFormat != WaveFormatPcm)
            throw new NotSupportedException(
                "shorten: the verbatim header declares wave format 0x" + waveFormat.ToString("X4")
              + ". FFmpeg accepts only WAVE_FORMAT_PCM here and returns ENOSYS otherwise.");

        reader.Skip(2);                     // channels - already read from the Shorten header
        SampleRate = reader.GetLe32();
        reader.Skip(4);                     // byte rate: the ORIGINAL uncompressed rate
        reader.Skip(2);                     // block align
        BitsPerCodedSample = reader.GetLe16();

        if (BitsPerCodedSample is not (16 or 8))
            throw new NotSupportedException(
                "shorten: " + BitsPerCodedSample + " bits per sample. FFmpeg supports 8 and 16 "
              + "here and returns ENOSYS for anything else.");
    }

    /// <summary>
    /// <c>decode_aiff_header</c>: the AIFF or AIFC header, for files shortened from AIFF.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The sample rate is an 80-bit IEEE extended float, which is why it is read as an exponent
    /// and a 64-bit mantissa and recombined by shifting. The C rounds when the exponent is
    /// negative - <c>(val + (1 &lt;&lt; (-exp-1))) &gt;&gt; -exp</c> - rather than truncating.
    /// </para>
    /// <para>
    /// <b>An AIFC file sets the byte-swap flag</b>, which byte-swaps every output sample. That
    /// changes sample VALUES, not just their order, so it has to be applied where the C applies
    /// it - after clipping to 16 bits - or the decode is wrong rather than merely endian-flipped.
    /// </para>
    /// </remarks>
    private void DecodeAiffHeader(ReadOnlySpan<byte> data)
    {
        var reader = new ByteStreamReader(data);

        if (reader.GetLe32() != Tag('F', 'O', 'R', 'M'))
            throw new InvalidOperationException("shorten: the verbatim header has no FORM tag.");

        reader.Skip(4); // chunk size

        int tag = reader.GetLe32();
        if (tag != Tag('A', 'I', 'F', 'F') && tag != Tag('A', 'I', 'F', 'C'))
            throw new InvalidOperationException("shorten: the verbatim header has no AIFF tag.");

        int length;
        while (reader.GetLe32() != Tag('C', 'O', 'M', 'M'))
        {
            length = reader.GetBe32();
            if (length < 0 || reader.BytesLeft < 18L + length + (length & 1))
                throw new InvalidOperationException(
                    "shorten: the verbatim AIFF header has no COMM chunk.");
            reader.Skip(length + (length & 1));
        }

        length = reader.GetBe32();
        if (length < 18)
            throw new InvalidOperationException(
                "shorten: the verbatim COMM chunk is " + length + " bytes, under 18.");

        reader.Skip(6);
        BitsPerCodedSample = reader.GetBe16();
        swap = tag == Tag('A', 'I', 'F', 'C');

        if (BitsPerCodedSample is not (16 or 8))
            throw new NotSupportedException(
                "shorten: " + BitsPerCodedSample + " bits per sample. FFmpeg supports 8 and 16 "
              + "here and returns ENOSYS for anything else.");

        int exponent = reader.GetBe16() - 16383 - 63;
        ulong mantissa = reader.GetBe64();

        if (exponent is < (-63) or > 63)
            throw new InvalidOperationException(
                "shorten: the AIFF sample rate's exponent is " + exponent + ", outside the range "
              + "an 80-bit extended float can hold here.");

        SampleRate = exponent >= 0
            ? (int)(mantissa << exponent)
            : (int)((mantissa + (1UL << (-exponent - 1))) >> -exponent);
    }

    /// <summary>
    /// <c>decode_subframe_lpc</c>: the residual and the prediction, for both predictor kinds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// FN_QLPC codes its own order and coefficients and quantises by <see cref="LpcQuant"/>;
    /// FN_DIFF0..3 use a fixed coefficient row and no shift, with the command number as the
    /// order. The arithmetic is deliberately wrapping - the C casts the history to
    /// <c>unsigned</c> inside the accumulation - so this runs <c>unchecked</c>.
    /// </para>
    /// <para>
    /// <b>The offset is subtracted from the history and added back afterwards</b>, and only for
    /// FN_QLPC: the fixed predictors fold it into <c>init_sum</c> instead. Getting that the
    /// wrong way round gives a decode that drifts rather than one that is obviously broken.
    /// </para>
    /// </remarks>
    private void DecodeSubframeLpc(ref ShortenBitReader reader, int command, int channel,
                                   int residualSize, int channelOffset)
    {
        int predOrder;
        ReadOnlySpan<int> predictorCoeffs;
        int qshift;

        if (command == FnQlpc)
        {
            predOrder = reader.GetUnsignedRice(LpcQSize);
            if ((uint)predOrder > (uint)nwrap)
                throw new InvalidOperationException(
                    "shorten: an LPC prediction order of " + predOrder + " was coded where the "
                  + "header allows at most " + nwrap + ".");

            for (int i = 0; i < predOrder; i++)
                coeffs[i] = reader.GetSignedRice(LpcQuant);

            predictorCoeffs = coeffs.AsSpan(0, predOrder);
            qshift = LpcQuant;
        }
        else
        {
            predOrder = command;
            if (predOrder >= 4)
                throw new InvalidOperationException(
                    "shorten: a fixed prediction order of " + predOrder + " was coded; only "
                  + "DIFF0 through DIFF3 exist.");

            predictorCoeffs = FixedCoeffs.Slice(predOrder * 3, 3);
            qshift = 0;
        }

        int[] history = decodedBase[channel];
        int baseIndex = nwrap;

        unchecked
        {
            if (command == FnQlpc && channelOffset != 0)
                for (int i = -predOrder; i < 0; i++)
                    history[baseIndex + i] -= channelOffset;

            int initSum = predOrder != 0
                ? (command == FnQlpc ? lpcqOffset : 0)
                : channelOffset;

            for (int i = 0; i < blocksize; i++)
            {
                int sum = initSum;
                for (int j = 0; j < predOrder; j++)
                    sum += predictorCoeffs[j] * history[baseIndex + i - j - 1];

                history[baseIndex + i] = reader.GetSignedRice(residualSize) + (sum >> qshift);
            }

            if (command == FnQlpc && channelOffset != 0)
                for (int i = 0; i < blocksize; i++)
                    history[baseIndex + i] += channelOffset;
        }
    }

    /// <summary>
    /// <c>read_header</c>: the 'ajkg' magic, the stream parameters and the verbatim RIFF/AIFF.
    /// </summary>
    public void ReadHeader(ref ShortenBitReader reader)
    {
        // AV_RB32("ajkg"), not MKTAG: the magic is compared BIG-endian, which is also the
        // order get_bits_long reads it in. The RIFF and FORM checks further down are AV_RL32
        // and do use MKTAG's little-endian order - the two are not interchangeable here.
        const int AjkgMagic = ('a' << 24) | ('j' << 16) | ('k' << 8) | 'g';

        if (reader.GetBitsLong(32) != AjkgMagic)
            throw new InvalidOperationException(
                "shorten: the stream does not begin with the 'ajkg' magic.");

        int maxnlpc = 0;

        lpcqOffset = 0;
        blocksize = DefaultBlockSize;
        nmean = -1;
        version = reader.GetBitsLong(8);
        internalFtype = GetUint(ref reader, TypeSize);

        Channels = GetUint(ref reader, ChanSize);
        if (Channels == 0)
            throw new InvalidOperationException("shorten: the header reports no channels.");
        if (Channels > MaxChannels)
            throw new InvalidOperationException(
                "shorten: the header reports " + Channels + " channels, over the " + MaxChannels
              + " the format allows.");

        if (version > 0)
        {
            int declaredBlocksize = GetUint(ref reader, Log2(DefaultBlockSize));
            if (declaredBlocksize == 0 || (uint)declaredBlocksize > MaxBlockSize)
                throw new InvalidOperationException(
                    "shorten: a block size of " + declaredBlocksize + " is outside 1.."
                  + MaxBlockSize + ".");
            blocksize = declaredBlocksize;

            maxnlpc = GetUint(ref reader, LpcQSize);
            if ((uint)maxnlpc > 1024u)
                throw new InvalidOperationException(
                    "shorten: maxnlpc is " + maxnlpc + ", over the 1024 FFmpeg allows.");

            nmean = GetUint(ref reader, 0);
            if ((uint)nmean > 32768u)
                throw new InvalidOperationException(
                    "shorten: nmean is " + nmean + ", over the 32768 FFmpeg allows.");

            int skipBytes = GetUint(ref reader, NSkipSize);
            if ((uint)skipBytes > (uint)(Math.Max(reader.BitsLeft, 0) / 8))
                throw new InvalidOperationException(
                    "shorten: the header asks to skip " + skipBytes + " bytes, more than the "
                  + "stream holds.");

            for (int i = 0; i < skipBytes; i++)
                reader.SkipBits(8);
        }

        nwrap = Math.Max(NWrapDefault, maxnlpc);

        if (version > 1)
            lpcqOffset = V2LpcQOffset;

        // The verbatim header, which is where the sample rate lives.
        if (reader.GetUnsignedRice(FnSize) != FnVerbatim)
            throw new InvalidOperationException(
                "shorten: the stream has no verbatim section at its start, so it carries no "
              + "RIFF or AIFF header and the sample rate is unknowable.");

        headerSize = reader.GetUnsignedRice(VerbatimCkSizeSize);
        if (headerSize >= OutBufferSize || headerSize < CanonicalHeaderSize)
            throw new InvalidOperationException(
                "shorten: the verbatim header is " + headerSize + " bytes, outside the "
              + CanonicalHeaderSize + ".." + (OutBufferSize - 1) + " a canonical header can be.");

        for (int i = 0; i < headerSize; i++)
            header[i] = (byte)(sbyte)reader.GetUnsignedRice(VerbatimByteSize);

        int magic = header[0] | (header[1] << 8) | (header[2] << 16) | (header[3] << 24);

        if (magic == Tag('R', 'I', 'F', 'F'))
            DecodeWaveHeader(header.AsSpan(0, headerSize));
        else if (magic == Tag('F', 'O', 'R', 'M'))
            DecodeAiffHeader(header.AsSpan(0, headerSize));
        else
            throw new NotSupportedException(
                "shorten: the verbatim header begins 0x" + magic.ToString("X8") + ", which is "
              + "neither RIFF nor FORM. FFmpeg reports this as a missing feature, so there is "
              + "no reference decode for it.");

        AllocateBuffers();
        InitOffset();

        currentChannel = 0;
        bitshift = 0;
        GotHeader = true;
    }

    /// <summary>
    /// One pass of <c>shorten_decode_frame</c>'s command loop: reads commands until a block of
    /// every channel has been decoded, and returns how many samples per channel that block holds.
    /// </summary>
    /// <param name="reader">Positioned where the last pass left off.</param>
    /// <param name="output">
    /// Interleaved output, <c>samples * channels</c> long. Written only when a whole block came
    /// out; a pass that ran out of bits writes nothing.
    /// </param>
    /// <returns>
    /// Samples per channel, or 0 when the pass ended without completing a block - out of bits,
    /// or on FN_QUIT.
    /// </returns>
    public int DecodeBlock(ref ShortenBitReader reader, Span<int> output)
    {
        currentChannel = 0;

        while (currentChannel < Channels)
        {
            if (reader.BitsLeft < 3 + FnSize)
                return 0;

            int command = reader.GetUnsignedRice(FnSize);

            if ((uint)command > FnVerbatim)
                throw new InvalidOperationException(
                    "shorten: command " + command + " is not one of the ten FN_* commands.");

            if (IsAudioCommand[command] == 0)
            {
                switch (command)
                {
                    case FnVerbatim:
                    {
                        int length = reader.GetUnsignedRice(VerbatimCkSizeSize);
                        if (length < 0 || length > reader.BitsLeft)
                            throw new InvalidOperationException(
                                "shorten: a verbatim section claims " + length + " bytes, more "
                              + "than the stream holds.");
                        while (length-- > 0)
                            reader.GetUnsignedRice(VerbatimByteSize);
                        break;
                    }

                    case FnBitshift:
                    {
                        int declared = reader.GetUnsignedRice(BitShiftSize);
                        if ((uint)declared > 32u)
                            throw new InvalidOperationException(
                                "shorten: a bit shift of " + declared + " was coded; 32 is the "
                              + "most the format allows.");
                        bitshift = declared;
                        break;
                    }

                    case FnBlocksize:
                    {
                        int declared = GetUint(ref reader, Log2(blocksize));
                        if (declared > blocksize)
                            throw new NotSupportedException(
                                "shorten: the stream increases its block size mid-file, from "
                              + blocksize + " to " + declared + ". FFmpeg reports this as a "
                              + "missing feature, so there is no reference decode for it.");
                        if (declared == 0 || (uint)declared > MaxBlockSize)
                            throw new InvalidOperationException(
                                "shorten: a block size of " + declared + " is outside 1.."
                              + MaxBlockSize + ".");
                        blocksize = declared;
                        break;
                    }

                    case FnQuit:
                        GotQuitCommand = true;
                        break;
                }

                if (command == FnQuit)
                    return 0;

                continue;
            }

            // ── An audio command ─────────────────────────────────────────────────
            int residualSize = 0;
            int channel = currentChannel;

            if (command != FnZero)
            {
                residualSize = reader.GetUnsignedRice(EnergySize);

                // Version 0 defined the signed reader differently; the C calls this a hack and
                // compensates here rather than in the reader.
                if (version == 0)
                    residualSize--;

                if ((uint)residualSize > 30u)
                    throw new InvalidOperationException(
                        "shorten: a residual size of " + residualSize + " was coded; 30 is the "
                      + "most FFmpeg supports.");
            }

            // The sample offset, from the means of previous blocks.
            int channelOffset;
            if (nmean == 0)
            {
                channelOffset = offset[channel][0];
            }
            else
            {
                unchecked
                {
                    int sum = version < 2 ? 0 : nmean / 2;
                    for (int i = 0; i < nmean; i++)
                        sum += offset[channel][i];
                    channelOffset = sum / nmean;
                }

                // Precedence matters: this is (coffset >> (bitshift - 1)) >> 1, not a single
                // shift by bitshift. The C writes it as `coffset >> s->bitshift - 1 >> 1`.
                if (version >= 2)
                    channelOffset = bitshift == 0
                        ? channelOffset
                        : (channelOffset >> (bitshift - 1)) >> 1;
            }

            int[] history = decodedBase[channel];
            int baseIndex = nwrap;

            if (command == FnZero)
                Array.Clear(history, baseIndex, blocksize);
            else
                DecodeSubframeLpc(ref reader, command, channel, residualSize, channelOffset);

            // Update the running means with this block.
            if (nmean > 0)
            {
                long sum = version < 2 ? 0 : blocksize / 2;
                for (int i = 0; i < blocksize; i++)
                    sum += history[baseIndex + i];

                for (int i = 1; i < nmean; i++)
                    offset[channel][i - 1] = offset[channel][i];

                unchecked
                {
                    offset[channel][nmean - 1] = version < 2
                        ? (int)(sum / blocksize)
                        : (bitshift == 32 ? 0 : (int)((sum / blocksize) * (1L << bitshift)));
                }
            }

            // Carry the block's tail into the wrap region for the next block's predictor.
            for (int i = -nwrap; i < 0; i++)
                history[baseIndex + i] = history[baseIndex + i + blocksize];

            FixBitshift(history, baseIndex);

            currentChannel++;

            if (currentChannel == Channels)
            {
                for (int chan = 0; chan < Channels; chan++)
                {
                    int[] source = decodedBase[chan];
                    for (int i = 0; i < blocksize; i++)
                    {
                        int value = source[nwrap + i];
                        int clipped = internalFtype == TypeU8
                            ? Math.Clamp(value, 0, 255)
                            : Math.Clamp(value, short.MinValue, short.MaxValue);

                        // AIFC byte-swaps the 16-bit output, which changes the VALUE. It is
                        // applied here, after the clip, exactly where the C applies it.
                        if (swap && internalFtype != TypeU8)
                            clipped = (short)(((clipped & 0xFF) << 8) | ((clipped >> 8) & 0xFF));

                        output[(i * Channels) + chan] = clipped;
                    }
                }

                return blocksize;
            }
        }

        return 0;
    }

    /// <summary>Resets everything a seek invalidates. The header is kept: it cannot change.</summary>
    public void Reset()
    {
        GotQuitCommand = false;
        currentChannel = 0;
        bitshift = 0;
        for (int chan = 0; chan < decodedBase.Length; chan++)
            if (decodedBase[chan] != null)
                Array.Clear(decodedBase[chan]);
        if (GotHeader)
            InitOffset();
    }

    /// <summary><c>MKTAG</c>, little-endian as the C's comparisons use it.</summary>
    private static int Tag(char a, char b, char c, char d) =>
        a | (b << 8) | (c << 16) | (d << 24);

    /// <summary><c>av_log2</c>: the index of the highest set bit, or 0 for 0.</summary>
    private static int Log2(int value)
    {
        int result = 0;
        while ((value >>= 1) != 0)
            result++;
        return result;
    }

    /// <summary>
    /// <c>GetByteContext</c>, enough of it for the two verbatim headers. Reads past the end
    /// return zero rather than throwing, which is what <c>bytestream2</c> does.
    /// </summary>
    private ref struct ByteStreamReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> buffer = data;
        private int position;

        public int BytesLeft => buffer.Length - position;

        public void Skip(int count) => position += count;

        private byte Next() => position < buffer.Length ? buffer[position++] : (byte)(position++ * 0);

        public int GetLe16() => Next() | (Next() << 8);

        public int GetLe32() => Next() | (Next() << 8) | (Next() << 16) | (Next() << 24);

        public int GetBe16() => (Next() << 8) | Next();

        public int GetBe32() => (Next() << 24) | (Next() << 16) | (Next() << 8) | Next();

        public ulong GetBe64()
        {
            ulong value = 0;
            for (int i = 0; i < 8; i++)
                value = (value << 8) | Next();
            return value;
        }
    }
}

/// <summary>The registry entry for Shorten.</summary>
/// <remarks>
/// <para>
/// Shorten has no framing: the whole file is one Rice-coded bitstream, so this adapter owns the
/// input buffer and the bit position between calls, the way <c>shorten_decode_frame</c> owns
/// <c>bitstream</c> and <c>bitindex</c>. One call yields at most one block, and the pipeline
/// drains the rest by calling again with an empty span - the same contract the MPEG audio
/// adapter uses.
/// </para>
/// <para>
/// <b>One deliberate divergence.</b> The C caps each append at
/// <c>max_framesize - bitstream_size</c> and re-offers the remainder of the packet on the next
/// call; this buffers whatever it is handed and grows. The bits decoded, and their order, are
/// identical - the cap is flow control inside FFmpeg's packet loop, not part of the format - and
/// a pipeline that hands over a span it does not keep cannot re-offer the tail anyway.
/// </para>
/// </remarks>
[Codec("shorten", CodecType.Audio, DisplayName = "Shorten Software Decoder", Priority = 5)]
public sealed class ShortenDecoderAdapter : AudioDecoderAdapterBase
{
    private readonly ShortenDecoder decoder = new();

    private byte[] assembly = new byte[16384];
    private int assembled;
    private int bitIndex;
    private int[] scratch = [];
    private int maxFramesize;
    private bool endOfStream;

    public override string CodecId => "shorten";

    public override int SampleRate => decoder.SampleRate;

    public override int Channels => decoder.Channels;

    /// <summary>
    /// Nothing to configure: Shorten describes itself, and the sample rate is inside the
    /// verbatim RIFF or AIFF header that the first VERBATIM command carries.
    /// </summary>
    public override bool Initialize(ReadOnlySpan<byte> codecPrivate) => true;

    /// <summary>
    /// No more input will arrive, so a block may be decoded from less than
    /// <c>max_framesize</c> bytes.
    /// </summary>
    public override void DrainPendingFrames() => endOfStream = true;

    public override void Flush()
    {
        assembled = 0;
        bitIndex = 0;
        endOfStream = false;
        decoder.Reset();
    }

    public override DecodedAudioFrame? Decode(ReadOnlySpan<byte> data, long presentationTimeTicks)
    {
        if (!data.IsEmpty)
            Append(data);

        if (assembled == 0 && !endOfStream)
            return null;

        var reader = new ShortenBitReader(assembly.AsSpan(0, assembled));
        reader.SkipBits(bitIndex);

        if (!decoder.GotHeader)
        {
            // The header has to be complete before it can be read, and there is no length
            // prefix saying how long it is. FFmpeg waits for its initial 8,192 bytes for the
            // same reason; short of end-of-stream there is nothing better to wait on.
            if (assembled < 8192 && !endOfStream)
                return null;

            decoder.ReadHeader(ref reader);
            maxFramesize = decoder.BlockSize * decoder.Channels * 8;
            scratch = new int[decoder.BlockSize * decoder.Channels];
            Consume(ref reader);
            return null;
        }

        if (decoder.GotQuitCommand)
            return null;

        if (assembled < maxFramesize && !endOfStream)
            return null;

        if (scratch.Length < decoder.BlockSize * decoder.Channels)
            scratch = new int[decoder.BlockSize * decoder.Channels];

        int samples = decoder.DecodeBlock(ref reader, scratch);

        Consume(ref reader);

        if (samples <= 0)
            return null;

        int channels = decoder.Channels;
        int total = samples * channels;
        EnsureBuffer(total);

        // The C's sample formats here are U8P and S16P; this pipeline is float.
        if (decoder.IsUnsignedEightBit)
            for (int i = 0; i < total; i++)
                SampleBuffer[i] = (scratch[i] - 128) * (1f / 128f);
        else
            for (int i = 0; i < total; i++)
                SampleBuffer[i] = scratch[i] * (1f / 32768f);

        return MakeFrame(samples, presentationTimeTicks);
    }

    /// <summary>
    /// <c>finish_frame</c>: drop the whole bytes the reader consumed and keep the bit remainder.
    /// </summary>
    private void Consume(ref ShortenBitReader reader)
    {
        int count = reader.BitsCount;
        int wholeBytes = count / 8;
        bitIndex = count - (wholeBytes * 8);

        if (wholeBytes > assembled)
            throw new InvalidOperationException(
                "shorten: the decoder read " + (wholeBytes - assembled) + " bytes past the end "
              + "of the buffer, so the stream is damaged or a command's length was misread.");

        if (wholeBytes > 0)
        {
            Buffer.BlockCopy(assembly, wholeBytes, assembly, 0, assembled - wholeBytes);
            assembled -= wholeBytes;
        }
    }

    private void Append(ReadOnlySpan<byte> data)
    {
        if (assembled + data.Length > assembly.Length)
        {
            int capacity = Math.Max(assembled + data.Length, assembly.Length * 2);
            var grown = new byte[capacity];
            Array.Copy(assembly, grown, assembled);
            assembly = grown;
        }

        data.CopyTo(assembly.AsSpan(assembled));
        assembled += data.Length;
    }
}
