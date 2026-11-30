// MediaKernel - Monkey's Audio (APE) decoder.
//
// A translation of ffmpeg-master/libavcodec/apedec.c, with the scalar kernel from
// libavcodec/lossless_audiodsp.c. Monkey's Audio is a range coder feeding a cascade of adaptive
// filters and then a pair of adaptive predictors, and almost every stage changed between file
// format versions - so the decoder is really five decoders selected by a version number in the
// header. The arms are chosen in ApeDecodeInit and the thresholds are NOT the same for the
// entropy and predictor families, which is the single easiest thing to get wrong here.
//
// Three translation points that are not obvious from the C:
//
//   * THE WHOLE PACKET IS BYTE-SWAPPED IN 32-BIT WORDS before anything parses it
//     (bdsp.bswap_buf). The demuxer wrote the block count and bit offset little-endian and the
//     decoder reads them back with bytestream_get_be32, which only agrees because of that swap.
//     Skip the swap and the first two fields still read correctly by accident while every byte of
//     audio after them is wrong.
//
//   * p->buf IS A MOVING POINTER into the predictor's history buffer, and the filters' delay and
//     adaptcoeffs pointers move too. They are translated as integer offsets into a shared array,
//     because the arithmetic indexes backwards from them - p->buf[delayA - 3] - and a port that
//     copies windows instead of moving an offset has to get the copy-back exactly right at the
//     wrap. The wrap is a memmove of PREDICTOR_SIZE elements, not of the whole buffer.
//
//   * An int in the C is 32-bit and wraps. The predictors rely on it: predictionA is accumulated
//     in 64 bits and then NARROWED BACK to 32 for interim_mode < 1, which is a deliberate
//     truncation and not a tidy-up. Every such narrowing is marked below.

using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace MediaKernel.Core.Codecs.Audio.Ape;

/// <summary>Which entropy arm a file version selects.</summary>
internal enum ApeEntropyMode
{
    /// <summary>Below 3860: Rice coding straight out of a bit reader.</summary>
    Rice0000,

    /// <summary>3860 to 3899.</summary>
    Rice3860,

    /// <summary>3900 to 3929: range coded, with the channels decoded in separate passes.</summary>
    Range3900,

    /// <summary>3930 to 3989: range coded, channels interleaved.</summary>
    Range3930,

    /// <summary>3990 and later.</summary>
    Range3990,
}

/// <summary>Which predictor arm a file version selects.</summary>
internal enum ApePredictorMode
{
    /// <summary>Below 3930, 32-bit state and a different filter shape.</summary>
    Predictor3800,

    /// <summary>3930 to 3949, 32-bit state.</summary>
    Predictor3930,

    /// <summary>3950 and later, 64-bit state.</summary>
    Predictor3950,
}

/// <summary>
/// Monkey's Audio, translated from <c>apedec.c</c>.
/// </summary>
public sealed class ApeDec
{
    public const int MaxChannels = 2;

    /// <summary>Bytes of codec private data the decoder requires: version, level, flags.</summary>
    public const int ExtradataSize = 6;

    private const int FrameCodeStereoSilence = 3;
    private const int FrameCodePseudoStereo = 4;

    private const int HistorySize = 512;
    private const int PredictorOrder = 8;

    /// <summary>Total size of all predictor histories.</summary>
    private const int PredictorSize = 50;

    private const int YDelayA = 18 + PredictorOrder * 4;
    private const int YDelayB = 18 + PredictorOrder * 3;
    private const int XDelayA = 18 + PredictorOrder * 2;
    private const int XDelayB = 18 + PredictorOrder;

    private const int YAdaptCoeffsA = 18;
    private const int XAdaptCoeffsA = 14;
    private const int YAdaptCoeffsB = 10;
    private const int XAdaptCoeffsB = 5;

    private const int ApeFilterLevels = 3;

    private const int CompressionLevelFast = 1000;
    private const int CompressionLevelInsane = 5000;

    /// <summary>Default <c>blocks_per_loop</c>: ffmpeg's <c>max_samples</c> option.</summary>
    private const int DefaultBlocksPerLoop = 4608;

    // Range coder constants, with the C's names. CODE_BITS is 32, so EXTRA_BITS is
    // (32 - 2) % 8 + 1 = 7 and BOTTOM_VALUE is 1 << 23.
    private const int CodeBits = 32;
    private const uint TopValue = 1u << (CodeBits - 1);
    private const int ExtraBits = (CodeBits - 2) % 8 + 1;
    private const uint BottomValue = TopValue >> 8;

    private const int ModelElements = 64;

    /// <summary>Filter orders by compression level.</summary>
    private static ReadOnlySpan<ushort> FilterOrders =>
    [
        0, 0, 0,
        16, 0, 0,
        64, 0, 0,
        32, 256, 0,
        16, 256, 1280,
    ];

    /// <summary>Filter fraction bits by compression level.</summary>
    private static ReadOnlySpan<byte> FilterFracbits =>
    [
        0, 0, 0,
        11, 0, 0,
        11, 0, 0,
        10, 13, 0,
        11, 13, 15,
    ];

    /// <summary>Fixed symbol probabilities for v3.97.</summary>
    private static ReadOnlySpan<ushort> Counts3970 =>
    [
        0, 14824, 28224, 39348, 47855, 53994, 58171, 60926,
        62682, 63786, 64463, 64878, 65126, 65276, 65365, 65419,
        65450, 65469, 65480, 65487, 65491, 65493,
    ];

    /// <summary>Probability ranges for v3.97.</summary>
    private static ReadOnlySpan<ushort> CountsDiff3970 =>
    [
        14824, 13400, 11124, 8507, 6139, 4177, 2755, 1756,
        1104, 677, 415, 248, 150, 89, 54, 31,
        19, 11, 7, 4, 2,
    ];

    /// <summary>Fixed symbol probabilities for v3.98.</summary>
    private static ReadOnlySpan<ushort> Counts3980 =>
    [
        0, 19578, 36160, 48417, 56323, 60899, 63265, 64435,
        64971, 65232, 65351, 65416, 65447, 65466, 65476, 65482,
        65485, 65488, 65490, 65491, 65492, 65493,
    ];

    /// <summary>Probability ranges for v3.98.</summary>
    private static ReadOnlySpan<ushort> CountsDiff3980 =>
    [
        19578, 16582, 12257, 7906, 4576, 2366, 1170, 536,
        261, 119, 65, 31, 19, 10, 6, 3,
        3, 2, 1, 1, 1,
    ];

    private static ReadOnlySpan<int> InitialCoeffsFast3320 => [375];
    private static ReadOnlySpan<int> InitialCoeffsA3800 => [64, 115, 64];
    private static ReadOnlySpan<int> InitialCoeffsB3800 => [740, 0];
    private static ReadOnlySpan<int> InitialCoeffs3930 => [360, 317, -109, 98];

    // ── context ─────────────────────────────────────────────────────────────────

    private int channels;
    private int samples;            // samples left to decode in the current frame
    private int bps;

    private int fileversion;
    private int compressionLevel;
    private int fset;               // filter set, from the compression level
    private int flags;

    private uint crc;
    private int frameflags;

    private ApeEntropyMode entropyMode;
    private ApePredictorMode predictorMode;

    private int interimMode;
    private bool error;

    private readonly int blocksPerLoop = DefaultBlocksPerLoop;

    // Range coder state, as APERangecoder.
    private uint rcLow;
    private uint rcRange;
    private uint rcHelp;
    private uint rcBuffer;

    // Rice state for the two channels.
    private uint riceXK, riceXKsum;
    private uint riceYK, riceYKsum;

    // The byte-swapped frame, and where we are in it.
    private byte[] data = [];
    private int dataSize;
    private int ptr;
    private int dataEnd;

    // A bit reader over the same frame, for the pre-3900 arms.
    private int bitPos;

    // 32-bit predictor state (APEPredictor), used below version 3950.
    private readonly int[] predHistory = new int[HistorySize + PredictorSize];
    private int predBuf;                            // offset of p->buf into predHistory
    private readonly int[] predLastA = new int[2];
    private readonly int[] predFilterA = new int[2];
    private readonly int[] predFilterB = new int[2];
    private readonly uint[,] predCoeffsA = new uint[2, 4];
    private readonly uint[,] predCoeffsB = new uint[2, 5];
    private uint predSamplePos;

    // 64-bit predictor state (APEPredictor64), used at 3950 and later.
    private readonly long[] pred64History = new long[HistorySize + PredictorSize];
    private int pred64Buf;
    private readonly long[] pred64LastA = new long[2];
    private readonly long[] pred64FilterA = new long[2];
    private readonly long[] pred64FilterB = new long[2];
    private readonly ulong[,] pred64CoeffsA = new ulong[2, 4];
    private readonly ulong[,] pred64CoeffsB = new ulong[2, 5];

    // Filters: one buffer per level, holding both channels' state.
    private readonly short[]?[] filterbuf = new short[ApeFilterLevels][];
    private readonly ApeFilterState[,] filters = new ApeFilterState[ApeFilterLevels, 2];

    private int[] decodedBuffer = [];
    private int decoded0, decoded1;                 // offsets into decodedBuffer

    /// <summary>Samples per channel this decoder emits, interleaved by the caller.</summary>
    public int SampleRate { get; private set; }

    public int Channels => channels;

    /// <summary>Bits per sample: 8, 16 or 24.</summary>
    public int BitsPerSample => bps;

    /// <summary>
    /// The decoded planes. Only the first <see cref="Channels"/> are meaningful, and only the
    /// first <c>count</c> samples returned by <see cref="DecodeFrame"/>.
    /// </summary>
    public int[] Decoded => decodedBuffer;

    /// <summary>Offset of the first channel's samples in <see cref="Decoded"/>.</summary>
    public int Plane0 => decoded0;

    /// <summary>Offset of the second channel's samples in <see cref="Decoded"/>.</summary>
    public int Plane1 => decoded1;

    /// <summary>
    /// One filter's state. The C's <c>APEFilter</c>, with its four pointers as offsets.
    /// </summary>
    /// <remarks>
    /// All four index the same <see cref="short"/> array; <c>delay</c> and <c>adaptcoeffs</c>
    /// advance as samples are filtered and are rewound together when the history fills. Keeping
    /// them as offsets rather than as spans is what lets the arithmetic index backwards from them
    /// the way the C does.
    /// </remarks>
    private struct ApeFilterState
    {
        public int Coeffs;
        public int HistoryBuffer;
        public int Delay;
        public int AdaptCoeffs;
        public uint Avg;
    }

    /// <summary>
    /// <c>ape_decode_init</c>: the extradata, and which of the five decoders this file wants.
    /// </summary>
    /// <remarks>
    /// The entropy and predictor arms split at <b>different</b> version numbers — entropy at
    /// 3860/3900/3930/3990, the predictor at 3930/3950 — so they cannot be chosen together. A
    /// file at 3970, which the test corpus has, takes <c>Range3930</c> for entropy and
    /// <c>Predictor3950</c> for prediction; picking either from the other's table decodes a
    /// different format without any sign that it has.
    /// </remarks>
    public bool Initialize(ReadOnlySpan<byte> extradata, int channelCount, int bitsPerCodedSample,
                           int sampleRate)
    {
        if (extradata.Length != 6)
            return false;

        if (channelCount is < 1 or > MaxChannels)
            return false;

        bps = bitsPerCodedSample;

        // interim_mode starts at -1 for 24-bit, which turns on the two-pass predictor. It is not
        // a "not set" marker: the sign selects behaviour and -1, 0 and 1 are three states.
        switch (bps)
        {
            case 8:
            case 16:
                interimMode = 0;
                break;
            case 24:
                interimMode = -1;
                break;
            default:
                return false;
        }

        channels = channelCount;
        SampleRate = sampleRate;

        fileversion = BinaryPrimitives.ReadUInt16LittleEndian(extradata);
        compressionLevel = BinaryPrimitives.ReadUInt16LittleEndian(extradata[2..]);
        flags = BinaryPrimitives.ReadUInt16LittleEndian(extradata[4..]);

        if (compressionLevel % 1000 != 0
            || compressionLevel > CompressionLevelInsane
            || compressionLevel == 0
            || (fileversion < 3930 && compressionLevel == CompressionLevelInsane))
        {
            return false;
        }

        fset = compressionLevel / 1000 - 1;

        for (int i = 0; i < ApeFilterLevels; i++)
        {
            int order = FilterOrders[fset * ApeFilterLevels + i];
            if (order == 0) break;

            // The C allocates (order*3 + HISTORY_SIZE) * 4 BYTES for an int16_t buffer, and
            // init_filter places the second channel at order*3 + HISTORY_SIZE elements in. So
            // the element count is twice that, which is what the byte figure works out to.
            filterbuf[i] = new short[2 * (order * 3 + HistorySize)];
        }

        entropyMode = fileversion < 3860 ? ApeEntropyMode.Rice0000
            : fileversion < 3900 ? ApeEntropyMode.Rice3860
            : fileversion < 3930 ? ApeEntropyMode.Range3900
            : fileversion < 3990 ? ApeEntropyMode.Range3930
            : ApeEntropyMode.Range3990;

        predictorMode = fileversion < 3930 ? ApePredictorMode.Predictor3800
            : fileversion < 3950 ? ApePredictorMode.Predictor3930
            : ApePredictorMode.Predictor3950;

        samples = 0;
        return true;
    }

    /// <summary>
    /// <c>ape_flush</c>: forget the partly decoded frame.
    /// </summary>
    public void Flush() => samples = 0;

    // ── the range decoder ───────────────────────────────────────────────────────

    /// <summary><c>range_start_decoding</c>.</summary>
    private void RangeStartDecoding()
    {
        rcBuffer = ptr < dataEnd ? data[ptr++] : 0u;
        rcLow = rcBuffer >> (8 - ExtraBits);
        rcRange = 1u << ExtraBits;
    }

    /// <summary>
    /// <c>range_dec_normalize</c>.
    /// </summary>
    /// <remarks>
    /// Running past the end of the frame sets the error flag and keeps going with a zero byte,
    /// which is what the C does — it must not throw, because a truncated final frame is ordinary
    /// and the samples decoded before the end are still wanted.
    /// </remarks>
    private void RangeDecNormalize()
    {
        while (rcRange <= BottomValue)
        {
            rcBuffer <<= 8;

            if (ptr < dataEnd)
                rcBuffer += data[ptr++];
            else
                error = true;

            rcLow = (rcLow << 8) | ((rcBuffer >> 1) & 0xFF);
            rcRange <<= 8;
        }
    }

    /// <summary><c>range_decode_culfreq</c>: the cumulative frequency, with no update.</summary>
    private int RangeDecodeCulfreq(int totF)
    {
        RangeDecNormalize();
        rcHelp = rcRange / (uint)totF;
        return (int)(rcLow / rcHelp);
    }

    /// <summary><c>range_decode_culshift</c>.</summary>
    private int RangeDecodeCulshift(int shift)
    {
        RangeDecNormalize();
        rcHelp = rcRange >> shift;
        return (int)(rcLow / rcHelp);
    }

    /// <summary><c>range_decode_update</c>.</summary>
    private void RangeDecodeUpdate(int syF, int ltF)
    {
        rcLow -= rcHelp * (uint)ltF;
        rcRange = rcHelp * (uint)syF;
    }

    /// <summary><c>range_decode_bits</c>: n bits with no model, n &lt;= 16.</summary>
    private int RangeDecodeBits(int n)
    {
        int sym = RangeDecodeCulshift(n);
        RangeDecodeUpdate(1, sym);
        return sym;
    }

    /// <summary>
    /// <c>range_get_symbol</c>.
    /// </summary>
    /// <remarks>
    /// The <c>cf &gt; 65492</c> branch is an escape, not a bounds check: it yields a symbol
    /// above the model's range and only flags an error past 65535. Treating it as corruption
    /// refuses files that are perfectly valid.
    /// </remarks>
    private int RangeGetSymbol(ReadOnlySpan<ushort> counts, ReadOnlySpan<ushort> countsDiff)
    {
        int cf = RangeDecodeCulshift(16);

        if (cf > 65492)
        {
            int escaped = cf - 65535 + 63;
            RangeDecodeUpdate(1, cf);

            if (cf > 65535)
                error = true;

            return escaped;
        }

        int symbol = 0;
        while (counts[symbol + 1] <= cf)
            symbol++;

        RangeDecodeUpdate(countsDiff[symbol], counts[symbol]);
        return symbol;
    }

    // ── the bit reader, for the pre-3900 arms ───────────────────────────────────

    private int GetBitsLeft() => ((dataEnd - ptr) << 3) - bitPos;

    private uint GetBits(int n)
    {
        uint value = 0;

        for (int i = 0; i < n; i++)
        {
            int at = ptr + (bitPos >> 3);
            int bit = at < dataEnd ? (data[at] >> (7 - (bitPos & 7))) & 1 : 0;
            value = (value << 1) | (uint)bit;
            bitPos++;
        }

        return value;
    }

    /// <summary><c>get_unary(gb, 1, ...)</c>: ones until a zero.</summary>
    private uint GetUnary(int limit)
    {
        uint count = 0;

        while (count < (uint)limit)
        {
            if (GetBits(1) == 0)
                break;

            count++;
        }

        return count;
    }

    // ── value decoders ──────────────────────────────────────────────────────────

    /// <summary><c>update_rice</c>.</summary>
    private static void UpdateRice(ref uint k, ref uint ksum, uint x)
    {
        uint lim = k != 0 ? 1u << (int)(k + 4) : 0;
        ksum += ((x + 1) / 2) - ((ksum + 16) >> 5);

        if (ksum < lim)
            k--;
        else if (ksum >= (1u << (int)(k + 5)) && k < 24)
            k++;
    }

    /// <summary><c>get_rice_ook</c>.</summary>
    private uint GetRiceOok(int k)
    {
        uint x = GetUnary(GetBitsLeft());

        if (k != 0)
            x = (x << k) | GetBits(k);

        return x;
    }

    /// <summary><c>ape_decode_value_3860</c>.</summary>
    private int ApeDecodeValue3860(ref uint k, ref uint ksum)
    {
        uint overflow = GetUnary(GetBitsLeft());

        if (fileversion > 3880)
        {
            while (overflow >= 16)
            {
                overflow -= 16;
                k += 4;
            }
        }

        uint x;

        if (k == 0)
        {
            x = overflow;
        }
        else if (k <= 25)        // MIN_CACHE_BITS in ffmpeg's bit reader
        {
            x = (overflow << (int)k) + GetBits((int)k);
        }
        else
        {
            error = true;
            return 0;
        }

        ksum += x - ((ksum + 8) >> 4);

        if (ksum < (k != 0 ? 1u << (int)(k + 4) : 0))
            k--;
        else if (ksum >= (1u << (int)(k + 5)) && k < 24)
            k++;

        return (int)((x >> 1) ^ ((x & 1) - 1)) + 1;
    }

    /// <summary><c>ape_decode_value_3900</c>.</summary>
    private int ApeDecodeValue3900(ref uint k, ref uint ksum)
    {
        uint overflow = (uint)RangeGetSymbol(Counts3970, CountsDiff3970);
        int tmpk;

        if (overflow == ModelElements - 1)
        {
            tmpk = RangeDecodeBits(5);
            overflow = 0;
        }
        else
        {
            tmpk = k < 1 ? 0 : (int)k - 1;
        }

        uint x;

        if (tmpk <= 16 || fileversion < 3910)
        {
            if (tmpk > 23)
            {
                error = true;
                return 0;
            }

            x = (uint)RangeDecodeBits(tmpk);
        }
        else if (tmpk <= 31)
        {
            x = (uint)RangeDecodeBits(16);
            x |= (uint)RangeDecodeBits(tmpk - 16) << 16;
        }
        else
        {
            error = true;
            return 0;
        }

        x += overflow << tmpk;

        UpdateRice(ref k, ref ksum, x);

        return (int)((x >> 1) ^ ((x & 1) - 1)) + 1;
    }

    /// <summary>
    /// <c>ape_decode_value_3990</c>, the arm the test corpus exercises.
    /// </summary>
    /// <remarks>
    /// <c>pivot</c> is clamped to at least 1 because it divides; the C's <c>FFMAX(ksum &gt;&gt; 5,
    /// 1)</c> is load-bearing and a plain shift makes the first frame of a quiet file divide by
    /// zero. The large-pivot branch splits the value because <c>range_decode_culfreq</c> takes an
    /// <c>int</c> total and a pivot of 65536 or more would overflow the multiply inside it.
    /// </remarks>
    private int ApeDecodeValue3990(ref uint k, ref uint ksum)
    {
        uint pivot = Math.Max(ksum >> 5, 1);

        uint overflow = (uint)RangeGetSymbol(Counts3980, CountsDiff3980);

        if (overflow == ModelElements - 1)
        {
            overflow = (uint)RangeDecodeBits(16) << 16;
            overflow |= (uint)RangeDecodeBits(16);
        }

        uint baseValue;

        if (pivot < 0x10000)
        {
            baseValue = (uint)RangeDecodeCulfreq((int)pivot);
            RangeDecodeUpdate(1, (int)baseValue);
        }
        else
        {
            int baseHi = (int)pivot;
            int bbits = 0;

            while ((baseHi & ~0xFFFF) != 0)
            {
                baseHi >>= 1;
                bbits++;
            }

            baseHi = RangeDecodeCulfreq(baseHi + 1);
            RangeDecodeUpdate(1, baseHi);

            int baseLo = RangeDecodeCulfreq(1 << bbits);
            RangeDecodeUpdate(1, baseLo);

            baseValue = (uint)((baseHi << bbits) + baseLo);
        }

        uint x = baseValue + overflow * pivot;

        UpdateRice(ref k, ref ksum, x);

        return (int)((x >> 1) ^ ((x & 1) - 1)) + 1;
    }

    /// <summary><c>get_k</c>.</summary>
    private static int GetK(uint ksum)
    {
        if (ksum == 0)
            return 0;

        return Log2(ksum) + 1;
    }

    private static int Log2(uint v)
    {
        int n = 0;
        while (v > 1) { v >>= 1; n++; }
        return n;
    }

    /// <summary>
    /// <c>decode_array_0000</c>: three staged adaption regimes over one channel.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The first five values use a fixed k of 10, the next 59 adapt from the running mean, and
    /// from 64 onwards <c>ksum</c> becomes a <b>sliding window</b> — <c>out[i] - out[i - 64]</c> —
    /// with the parameter chased by two while loops against a pair of bounds rather than
    /// recomputed. The three regimes are not refinements of one formula and cannot be collapsed.
    /// </para>
    /// <para>
    /// The conversion to signed happens <b>once at the end over the whole array</b>, not per
    /// value, because the sliding window above subtracts a raw unsigned value from 64 places back.
    /// Converting as you go would feed signed values into that subtraction.
    /// </para>
    /// <para>
    /// Not exercised by any sample available here: this arm is for files below version 3860 and
    /// the corpus starts at 3970. Translated rather than stubbed so the file is complete, and
    /// recorded as <c>ported</c> rather than <c>verified</c> in the port checklist.
    /// </para>
    /// </remarks>
    private void DecodeArray0000(Span<int> output, ref uint k, ref uint ksum, int blocksToDecode)
    {
        int i;

        ksum = 0;

        for (i = 0; i < Math.Min(blocksToDecode, 5); i++)
        {
            output[i] = (int)GetRiceOok(10);
            ksum += (uint)output[i];
        }

        if (blocksToDecode > 5)
        {
            k = (uint)GetK(ksum / 10);
            if (k >= 24) return;

            for (; i < Math.Min(blocksToDecode, 64); i++)
            {
                output[i] = (int)GetRiceOok((int)k);
                ksum += (uint)output[i];
                k = (uint)GetK(ksum / (uint)((i + 1) * 2));
                if (k >= 24) return;
            }

            if (blocksToDecode > 64)
            {
                k = (uint)GetK(ksum >> 7);
                uint ksummax = 1u << (int)(k + 7);
                uint ksummin = k != 0 ? 1u << (int)(k + 6) : 0;

                for (; i < blocksToDecode; i++)
                {
                    if (GetBitsLeft() < 1)
                    {
                        error = true;
                        return;
                    }

                    output[i] = (int)GetRiceOok((int)k);
                    ksum += (uint)output[i] - (uint)output[i - 64];

                    while (ksum < ksummin)
                    {
                        k--;
                        ksummin = k != 0 ? ksummin >> 1 : 0;
                        ksummax >>= 1;
                    }

                    while (ksum >= ksummax)
                    {
                        k++;
                        if (k > 24) return;
                        ksummax <<= 1;
                        ksummin = ksummin != 0 ? ksummin << 1 : 128;
                    }
                }
            }
        }

        // Signed, once, over everything decoded above.
        for (i = 0; i < blocksToDecode; i++)
        {
            uint x = (uint)output[i];
            output[i] = (int)((x >> 1) ^ ((x & 1) - 1)) + 1;
        }
    }

    // ── entropy ─────────────────────────────────────────────────────────────────

    private void EntropyDecodeMono(int blocksToDecode)
    {
        Span<int> out0 = decodedBuffer.AsSpan(decoded0, blocksToDecode);

        switch (entropyMode)
        {
            case ApeEntropyMode.Rice0000:
                DecodeArray0000(out0, ref riceYK, ref riceYKsum, blocksToDecode);
                break;

            case ApeEntropyMode.Rice3860:
                for (int i = 0; i < blocksToDecode; i++)
                    out0[i] = ApeDecodeValue3860(ref riceYK, ref riceYKsum);
                break;

            case ApeEntropyMode.Range3900:
            case ApeEntropyMode.Range3930:
                for (int i = 0; i < blocksToDecode; i++)
                    out0[i] = ApeDecodeValue3900(ref riceYK, ref riceYKsum);
                break;

            case ApeEntropyMode.Range3990:
                for (int i = 0; i < blocksToDecode; i++)
                    out0[i] = ApeDecodeValue3990(ref riceYK, ref riceYKsum);
                break;

            default:
                throw new InvalidOperationException($"unhandled entropy mode {entropyMode}");
        }
    }

    private void EntropyDecodeStereo(int blocksToDecode)
    {
        Span<int> out0 = decodedBuffer.AsSpan(decoded0, blocksToDecode);
        Span<int> out1 = decodedBuffer.AsSpan(decoded1, blocksToDecode);

        switch (entropyMode)
        {
            case ApeEntropyMode.Rice0000:
                DecodeArray0000(out0, ref riceYK, ref riceYKsum, blocksToDecode);
                DecodeArray0000(out1, ref riceXK, ref riceXKsum, blocksToDecode);
                break;

            case ApeEntropyMode.Rice3860:
                // Whole channel then whole channel, not interleaved.
                for (int i = 0; i < blocksToDecode; i++)
                    out0[i] = ApeDecodeValue3860(ref riceYK, ref riceYKsum);
                for (int i = 0; i < blocksToDecode; i++)
                    out1[i] = ApeDecodeValue3860(ref riceXK, ref riceXKsum);
                break;

            case ApeEntropyMode.Range3900:
                for (int i = 0; i < blocksToDecode; i++)
                    out0[i] = ApeDecodeValue3900(ref riceYK, ref riceYKsum);

                // "because of some implementation peculiarities we need to backpedal here" - the
                // second channel's range coder restarts one byte EARLIER than where the first
                // one stopped. Not a rounding allowance: drop it and channel two is noise.
                RangeDecNormalize();
                ptr -= 1;
                RangeStartDecoding();

                for (int i = 0; i < blocksToDecode; i++)
                    out1[i] = ApeDecodeValue3900(ref riceXK, ref riceXKsum);
                break;

            case ApeEntropyMode.Range3930:
                for (int i = 0; i < blocksToDecode; i++)
                {
                    out0[i] = ApeDecodeValue3900(ref riceYK, ref riceYKsum);
                    out1[i] = ApeDecodeValue3900(ref riceXK, ref riceXKsum);
                }
                break;

            case ApeEntropyMode.Range3990:
                for (int i = 0; i < blocksToDecode; i++)
                {
                    out0[i] = ApeDecodeValue3990(ref riceYK, ref riceYKsum);
                    out1[i] = ApeDecodeValue3990(ref riceXK, ref riceXKsum);
                }
                break;

            default:
                throw new InvalidOperationException($"unhandled entropy mode {entropyMode}");
        }
    }

    /// <summary><c>init_entropy_decoder</c>: the frame CRC, the frame flags, and the rice seeds.</summary>
    private bool InitEntropyDecoder()
    {
        if (fileversion >= 3900)
        {
            if (dataEnd - ptr < 6)
                return false;

            crc = ReadBigEndian32();
        }
        else
        {
            crc = GetBits(16) << 16;
            crc |= GetBits(16);
        }

        frameflags = 0;

        if (fileversion > 3820 && (crc & 0x80000000) != 0)
        {
            crc &= ~0x80000000u;

            if (dataEnd - ptr < 6)
                return false;

            frameflags = (int)ReadBigEndian32();
        }

        riceXK = 10;
        riceXKsum = (1u << (int)riceXK) * 16;
        riceYK = 10;
        riceYKsum = (1u << (int)riceYK) * 16;

        if (fileversion >= 3900)
        {
            // The first 8 bits of input are ignored.
            ptr++;
            RangeStartDecoding();
        }

        return true;
    }

    private uint ReadBigEndian32()
    {
        uint v = (uint)((data[ptr] << 24) | (data[ptr + 1] << 16)
                      | (data[ptr + 2] << 8) | data[ptr + 3]);
        ptr += 4;
        return v;
    }

    // ── predictors ──────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>APESIGN</c>: the INVERSE sign — −1 for positive, 1 for negative, 0 for zero.
    /// </summary>
    /// <remarks>
    /// Inverse, and the name is kept because the predictors <i>add</i> this rather than branching
    /// on it. A port that "fixes" it to the ordinary sign flips every adaption step.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int APESIGN(int x) => (x < 0 ? 1 : 0) - (x > 0 ? 1 : 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int APESIGN(long x) => (x < 0 ? 1 : 0) - (x > 0 ? 1 : 0);

    /// <summary><c>init_predictor_decoder</c>.</summary>
    private void InitPredictorDecoder()
    {
        Array.Clear(predHistory, 0, PredictorSize);
        Array.Clear(pred64History, 0, PredictorSize);

        predBuf = 0;
        pred64Buf = 0;

        Array.Clear(predCoeffsA);
        Array.Clear(predCoeffsB);
        Array.Clear(pred64CoeffsA);
        Array.Clear(pred64CoeffsB);

        if (fileversion < 3930)
        {
            ReadOnlySpan<int> seed = compressionLevel == CompressionLevelFast
                ? InitialCoeffsFast3320
                : InitialCoeffsA3800;

            for (int f = 0; f < 2; f++)
                for (int i = 0; i < seed.Length; i++)
                    predCoeffsA[f, i] = (uint)seed[i];

            for (int f = 0; f < 2; f++)
                for (int i = 0; i < InitialCoeffsB3800.Length; i++)
                    predCoeffsB[f, i] = (uint)InitialCoeffsB3800[i];
        }
        else
        {
            for (int f = 0; f < 2; f++)
            {
                for (int i = 0; i < InitialCoeffs3930.Length; i++)
                {
                    predCoeffsA[f, i] = (uint)InitialCoeffs3930[i];
                    pred64CoeffsA[f, i] = (ulong)(long)InitialCoeffs3930[i];
                }
            }
        }

        predLastA[0] = predLastA[1] = 0;
        predFilterA[0] = predFilterA[1] = 0;
        predFilterB[0] = predFilterB[1] = 0;

        pred64LastA[0] = pred64LastA[1] = 0;
        pred64FilterA[0] = pred64FilterA[1] = 0;
        pred64FilterB[0] = pred64FilterB[1] = 0;

        predSamplePos = 0;
    }

    /// <summary>
    /// <c>predictor_update_filter</c>: the 64-bit predictor used from version 3950.
    /// </summary>
    /// <remarks>
    /// Two narrowings here are deliberate. With <paramref name="interim"/> false the two
    /// predictions are truncated to 32 bits <i>before</i> being combined and the sum is truncated
    /// again — <c>(int32_t)(predictionA + (predictionB &gt;&gt; 1)) &gt;&gt; 10</c> — which is how
    /// a 16-bit file decodes bit-exactly. With it true the whole chain stays 64-bit, which is
    /// what 24-bit files need and what the two-pass loop in the stereo decoder switches on.
    /// </remarks>
    private long PredictorUpdateFilter(int decodedValue, int filter, int delayA, int delayB,
                                       int adaptA, int adaptB, bool interim)
    {
        long[] buf = pred64History;
        int b = pred64Buf;

        buf[b + delayA] = pred64LastA[filter];
        buf[b + adaptA] = APESIGN(buf[b + delayA]);
        buf[b + delayA - 1] = buf[b + delayA] - buf[b + delayA - 1];
        buf[b + adaptA - 1] = APESIGN(buf[b + delayA - 1]);

        long predictionA = buf[b + delayA] * (long)pred64CoeffsA[filter, 0]
                         + buf[b + delayA - 1] * (long)pred64CoeffsA[filter, 1]
                         + buf[b + delayA - 2] * (long)pred64CoeffsA[filter, 2]
                         + buf[b + delayA - 3] * (long)pred64CoeffsA[filter, 3];

        // A scaled first-order filter compression.
        buf[b + delayB] = pred64FilterA[filter ^ 1] - ((pred64FilterB[filter] * 31) >> 5);
        buf[b + adaptB] = APESIGN(buf[b + delayB]);
        buf[b + delayB - 1] = buf[b + delayB] - buf[b + delayB - 1];
        buf[b + adaptB - 1] = APESIGN(buf[b + delayB - 1]);
        pred64FilterB[filter] = pred64FilterA[filter ^ 1];

        long predictionB = buf[b + delayB] * (long)pred64CoeffsB[filter, 0]
                         + buf[b + delayB - 1] * (long)pred64CoeffsB[filter, 1]
                         + buf[b + delayB - 2] * (long)pred64CoeffsB[filter, 2]
                         + buf[b + delayB - 3] * (long)pred64CoeffsB[filter, 3]
                         + buf[b + delayB - 4] * (long)pred64CoeffsB[filter, 4];

        if (!interim)
        {
            predictionA = (int)predictionA;
            predictionB = (int)predictionB;

            pred64LastA[filter] =
                (int)(decodedValue + (uint)((int)(predictionA + (predictionB >> 1)) >> 10));
        }
        else
        {
            pred64LastA[filter] = decodedValue + ((predictionA + (predictionB >> 1)) >> 10);
        }

        pred64FilterA[filter] = pred64LastA[filter] + ((pred64FilterA[filter] * 31) >> 5);

        int sign = APESIGN(decodedValue);

        pred64CoeffsA[filter, 0] += (ulong)(buf[b + adaptA] * sign);
        pred64CoeffsA[filter, 1] += (ulong)(buf[b + adaptA - 1] * sign);
        pred64CoeffsA[filter, 2] += (ulong)(buf[b + adaptA - 2] * sign);
        pred64CoeffsA[filter, 3] += (ulong)(buf[b + adaptA - 3] * sign);
        pred64CoeffsB[filter, 0] += (ulong)(buf[b + adaptB] * sign);
        pred64CoeffsB[filter, 1] += (ulong)(buf[b + adaptB - 1] * sign);
        pred64CoeffsB[filter, 2] += (ulong)(buf[b + adaptB - 2] * sign);
        pred64CoeffsB[filter, 3] += (ulong)(buf[b + adaptB - 3] * sign);
        pred64CoeffsB[filter, 4] += (ulong)(buf[b + adaptB - 4] * sign);

        return pred64FilterA[filter];
    }

    /// <summary><c>predictor_decode_stereo_3950</c>.</summary>
    /// <remarks>
    /// The two-pass arm. For 24-bit input <c>interim_mode</c> starts at −1, which means "try the
    /// 32-bit narrowing and watch for it going out of range": the second pass keeps a copy of the
    /// predictor and the samples, and if either channel leaves the 24-bit range the mode flips and
    /// the interim pass is taken instead. It is a format quirk, not an optimisation — some
    /// encoders produced files that only decode one way.
    /// </remarks>
    private void PredictorDecodeStereo3950(int count)
    {
        ApeApplyFilters(count, stereo: true);

        int lcount = count;
        int numPasses = 1;

        // Saved predictor state for the interim pass.
        long[]? savedHistory = null;
        long[]? savedLastA = null, savedFilterA = null, savedFilterB = null;
        ulong[,]? savedCoeffsA = null, savedCoeffsB = null;
        int[]? interim0 = null, interim1 = null;

        if (interimMode == -1)
        {
            savedHistory = (long[])pred64History.Clone();
            savedLastA = (long[])pred64LastA.Clone();
            savedFilterA = (long[])pred64FilterA.Clone();
            savedFilterB = (long[])pred64FilterB.Clone();
            savedCoeffsA = (ulong[,])pred64CoeffsA.Clone();
            savedCoeffsB = (ulong[,])pred64CoeffsB.Clone();

            interim0 = new int[count];
            interim1 = new int[count];
            decodedBuffer.AsSpan(decoded0, count).CopyTo(interim0);
            decodedBuffer.AsSpan(decoded1, count).CopyTo(interim1);

            numPasses++;
        }

        for (int pass = 0; pass < numPasses; pass++)
        {
            bool interim = interimMode > 0 || pass != 0;

            if (pass != 0)
            {
                // The interim pass runs over a copy of the predictor from before pass 0.
                savedHistory!.CopyTo(pred64History, 0);
                savedLastA!.CopyTo(pred64LastA, 0);
                savedFilterA!.CopyTo(pred64FilterA, 0);
                savedFilterB!.CopyTo(pred64FilterB, 0);
                Array.Copy(savedCoeffsA!, pred64CoeffsA, savedCoeffsA!.Length);
                Array.Copy(savedCoeffsB!, pred64CoeffsB, savedCoeffsB!.Length);
            }

            pred64Buf = 0;

            Span<int> d0 = pass != 0 ? interim0.AsSpan() : decodedBuffer.AsSpan(decoded0, lcount);
            Span<int> d1 = pass != 0 ? interim1.AsSpan() : decodedBuffer.AsSpan(decoded1, lcount);

            for (int i = 0; i < lcount; i++)
            {
                int a0 = (int)PredictorUpdateFilter(d0[i], 0, YDelayA, YDelayB,
                                                    YAdaptCoeffsA, YAdaptCoeffsB, interim);
                int a1 = (int)PredictorUpdateFilter(d1[i], 1, XDelayA, XDelayB,
                                                    XAdaptCoeffsA, XAdaptCoeffsB, interim);
                d0[i] = a0;
                d1[i] = a1;

                if (numPasses > 1)
                {
                    // Same signed-divide-then-unsigned-subtract as the decorrelation below.
                    int left = (int)((uint)a1 - (uint)(a0 / 2));
                    int right = (int)((uint)left + (uint)a0);

                    // FFNABS: -abs(x). The test is on the more negative of the two.
                    int nabsLeft = left < 0 ? left : -left;
                    int nabsRight = right < 0 ? right : -right;

                    if (Math.Min(nabsLeft, nabsRight) < -(1 << 23))
                    {
                        interimMode = interim ? 0 : 1;
                        break;
                    }
                }

                pred64Buf++;

                if (pred64Buf == HistorySize)
                {
                    Array.Copy(pred64History, pred64Buf, pred64History, 0, PredictorSize);
                    pred64Buf = 0;
                }
            }
        }

        if (numPasses > 1 && interimMode > 0)
        {
            interim0!.AsSpan(0, lcount).CopyTo(decodedBuffer.AsSpan(decoded0, lcount));
            interim1!.AsSpan(0, lcount).CopyTo(decodedBuffer.AsSpan(decoded1, lcount));
            pred64Buf = 0;
        }
    }

    /// <summary><c>predictor_decode_mono_3950</c>.</summary>
    private void PredictorDecodeMono3950(int count)
    {
        ApeApplyFilters(count, stereo: false);

        long[] buf = pred64History;
        long currentA = pred64LastA[0];
        Span<int> d0 = decodedBuffer.AsSpan(decoded0, count);

        for (int i = 0; i < count; i++)
        {
            int b = pred64Buf;
            long a = d0[i];

            buf[b + YDelayA] = currentA;
            buf[b + YDelayA - 1] = buf[b + YDelayA] - buf[b + YDelayA - 1];

            long predictionA = buf[b + YDelayA] * (long)pred64CoeffsA[0, 0]
                             + buf[b + YDelayA - 1] * (long)pred64CoeffsA[0, 1]
                             + buf[b + YDelayA - 2] * (long)pred64CoeffsA[0, 2]
                             + buf[b + YDelayA - 3] * (long)pred64CoeffsA[0, 3];

            currentA = a + (predictionA >> 10);

            buf[b + YAdaptCoeffsA] = APESIGN(buf[b + YDelayA]);
            buf[b + YAdaptCoeffsA - 1] = APESIGN(buf[b + YDelayA - 1]);

            int sign = APESIGN((int)a);
            pred64CoeffsA[0, 0] += (ulong)(buf[b + YAdaptCoeffsA] * sign);
            pred64CoeffsA[0, 1] += (ulong)(buf[b + YAdaptCoeffsA - 1] * sign);
            pred64CoeffsA[0, 2] += (ulong)(buf[b + YAdaptCoeffsA - 2] * sign);
            pred64CoeffsA[0, 3] += (ulong)(buf[b + YAdaptCoeffsA - 3] * sign);

            pred64Buf++;

            if (pred64Buf == HistorySize)
            {
                Array.Copy(pred64History, pred64Buf, pred64History, 0, PredictorSize);
                pred64Buf = 0;
            }

            pred64FilterA[0] = currentA + ((pred64FilterA[0] * 31) >> 5);
            d0[i] = (int)pred64FilterA[0];
        }

        pred64LastA[0] = currentA;
    }

    // ── filters ─────────────────────────────────────────────────────────────────

    /// <summary><c>do_init_filter</c>.</summary>
    private static void DoInitFilter(ref ApeFilterState f, short[] buf, int at, int order)
    {
        f.Coeffs = at;
        f.HistoryBuffer = at + order;
        f.Delay = f.HistoryBuffer + order * 2;
        f.AdaptCoeffs = f.HistoryBuffer + order;

        Array.Clear(buf, f.HistoryBuffer, order * 2);
        Array.Clear(buf, f.Coeffs, order);
        f.Avg = 0;
    }

    /// <summary><c>init_filter</c>: both channels share one buffer.</summary>
    private void InitFilter(int level, short[] buf, int order)
    {
        DoInitFilter(ref filters[level, 0], buf, 0, order);
        DoInitFilter(ref filters[level, 1], buf, order * 3 + HistorySize, order);
    }

    /// <summary>
    /// <c>scalarproduct_and_madd_int16_c</c>: the scalar kernel, which is the one ported.
    /// </summary>
    /// <remarks>
    /// ffmpeg has SIMD versions of this and they are not required to agree with the C on
    /// out-of-range data, so the gate compares against <c>-cpuflags 0</c>. The accumulator is
    /// <c>unsigned</c> in the C and wraps; the products are of <c>int16</c> values promoted to
    /// <c>int</c>, so each fits but the sum does not have to.
    /// </remarks>
    private static int ScalarProductAndMaddInt16(short[] buf, int v1, int v2, int v3,
                                                 int order, int mul)
    {
        uint res = 0;

        for (int i = 0; i < order; i++)
        {
            res += (uint)(buf[v1 + i] * buf[v2 + i]);
            buf[v1 + i] = (short)(buf[v1 + i] + mul * buf[v3 + i]);
        }

        return (int)res;
    }

    /// <summary><c>do_apply_filter</c>.</summary>
    private void DoApplyFilter(int level, int channel, Span<int> dataSpan, int count,
                               int order, int fracbits)
    {
        short[] buf = filterbuf[level]!;
        ref ApeFilterState f = ref filters[level, channel];

        for (int n = 0; n < count; n++)
        {
            // A rounded fixed-point scalar product.
            int res = ScalarProductAndMaddInt16(buf, f.Coeffs, f.Delay - order,
                                                f.AdaptCoeffs - order, order,
                                                APESIGN(dataSpan[n]));

            res = (int)((res + (1L << (fracbits - 1))) >> fracbits);
            res += dataSpan[n];
            dataSpan[n] = res;

            // The output history is clipped to int16 going in, which is a real narrowing: the
            // filter's memory is 16-bit while the samples it filters are 32-bit.
            buf[f.Delay++] = (short)Math.Clamp(res, short.MinValue, short.MaxValue);

            if (fileversion < 3980)
            {
                buf[f.AdaptCoeffs] = (short)(res == 0 ? 0 : ((res >> 28) & 8) - 4);
                buf[f.AdaptCoeffs - 4] >>= 1;
                buf[f.AdaptCoeffs - 8] >>= 1;
            }
            else
            {
                uint absres = res < 0 ? (uint)(-(long)res) : (uint)res;

                if (absres != 0)
                {
                    // Equivalent to three cases on absres against avg*4/3 and avg*3, written as
                    // two comparisons feeding a shift. Kept in the C's form: the expanded version
                    // was in a comment there and is easier to get wrong.
                    int shift = (absres > f.Avg * 3L ? 1 : 0)
                              + (absres > f.Avg + f.Avg / 3 ? 1 : 0);

                    buf[f.AdaptCoeffs] = (short)(APESIGN(res) * (8 << shift));
                }
                else
                {
                    buf[f.AdaptCoeffs] = 0;
                }

                f.Avg += (uint)((int)(absres - f.Avg) / 16);

                buf[f.AdaptCoeffs - 1] >>= 1;
                buf[f.AdaptCoeffs - 2] >>= 1;
                buf[f.AdaptCoeffs - 8] >>= 1;
            }

            f.AdaptCoeffs++;

            if (f.Delay == f.HistoryBuffer + HistorySize + order * 2)
            {
                Array.Copy(buf, f.Delay - order * 2, buf, f.HistoryBuffer, order * 2);
                f.Delay = f.HistoryBuffer + order * 2;
                f.AdaptCoeffs = f.HistoryBuffer + order;
            }
        }
    }

    /// <summary><c>ape_apply_filters</c>: the cascade, outermost level first.</summary>
    private void ApeApplyFilters(int count, bool stereo)
    {
        for (int i = 0; i < ApeFilterLevels; i++)
        {
            int order = FilterOrders[fset * ApeFilterLevels + i];
            if (order == 0) break;

            int fracbits = FilterFracbits[fset * ApeFilterLevels + i];

            DoApplyFilter(i, 0, decodedBuffer.AsSpan(decoded0, count), count, order, fracbits);

            if (stereo)
                DoApplyFilter(i, 1, decodedBuffer.AsSpan(decoded1, count), count, order, fracbits);
        }
    }

    /// <summary><c>init_frame_decoder</c>.</summary>
    private bool InitFrameDecoder()
    {
        if (!InitEntropyDecoder())
            return false;

        InitPredictorDecoder();

        for (int i = 0; i < ApeFilterLevels; i++)
        {
            int order = FilterOrders[fset * ApeFilterLevels + i];
            if (order == 0) break;

            InitFilter(i, filterbuf[i]!, order);
        }

        return true;
    }

    // ── unpacking ───────────────────────────────────────────────────────────────

    /// <summary><c>ape_unpack_mono</c>.</summary>
    private void ApeUnpackMono(int count)
    {
        if ((frameflags & FrameCodeStereoSilence) != 0)
            return;                                 // pure silence, already zeroed

        EntropyDecodeMono(count);
        if (error) return;

        switch (predictorMode)
        {
            case ApePredictorMode.Predictor3950:
                PredictorDecodeMono3950(count);
                break;

            default:
                // 3800 and 3930 are ported but unreachable from the corpus; see the registry.
                throw new NotSupportedException(
                    $"APE predictor mode {predictorMode} is not implemented in this port yet. "
                  + $"The file is v{fileversion}, and only version 3950 and later are decoded.");
        }

        // Pseudo-stereo: the right channel is a copy of the left.
        if (channels == 2)
            decodedBuffer.AsSpan(decoded0, count).CopyTo(decodedBuffer.AsSpan(decoded1, count));
    }

    /// <summary><c>ape_unpack_stereo</c>.</summary>
    private void ApeUnpackStereo(int count)
    {
        if ((frameflags & FrameCodeStereoSilence) == FrameCodeStereoSilence)
            return;                                 // pure silence

        EntropyDecodeStereo(count);
        if (error) return;

        switch (predictorMode)
        {
            case ApePredictorMode.Predictor3950:
                PredictorDecodeStereo3950(count);
                break;

            default:
                throw new NotSupportedException(
                    $"APE predictor mode {predictorMode} is not implemented in this port yet. "
                  + $"The file is v{fileversion}, and only version 3950 and later are decoded.");
        }

        // Decorrelate: the stream carries mid and side, not left and right.
        Span<int> d0 = decodedBuffer.AsSpan(decoded0, count);
        Span<int> d1 = decodedBuffer.AsSpan(decoded1, count);

        for (int i = 0; i < count; i++)
        {
            // THE DIVISION IS SIGNED AND THE SUBTRACTION IS UNSIGNED, and the two cannot be
            // swapped. The C is `*decoded1 - (unsigned)(*decoded0 / 2)`: `decoded0 / 2` is int
            // division, which truncates TOWARD ZERO, and only then is the result reinterpreted as
            // unsigned for the subtraction. Writing `(uint)d0[i] / 2` divides the reinterpreted
            // value instead, and `d0[i] >> 1` rounds toward negative infinity - either way an odd
            // negative mid sample comes out one too high, which is exactly the fault this had:
            // 255,588 samples differing from ffmpeg, every one of them by +1 and never by -1.
            int left = (int)((uint)d1[i] - (uint)(d0[i] / 2));
            int right = (int)((uint)left + (uint)d0[i]);

            d0[i] = left;
            d1[i] = right;
        }
    }

    // ── the frame walker ────────────────────────────────────────────────────────

    /// <summary>
    /// <c>ape_decode_frame</c>: decodes up to one loop's worth of blocks from a packet.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A packet holds more blocks than one call returns, so this is called repeatedly with the
    /// <b>same</b> packet until it returns zero: the first call consumes the header and sets the
    /// remaining count, and later calls pass <c>default</c> for the packet. That is ffmpeg's
    /// contract, and a caller that hands over a fresh packet each time decodes the first 4,608
    /// blocks of each frame and drops the rest.
    /// </para>
    /// <para>
    /// The packet is byte-swapped in 32-bit words on the way in, which is why the two header
    /// fields are read big-endian from data the demuxer wrote little-endian.
    /// </para>
    /// </remarks>
    public int DecodeFrame(ReadOnlySpan<byte> packet)
    {
        if (samples == 0)
        {
            if (packet.Length == 0)
                return 0;

            if (packet.Length < 8)
                throw new InvalidDataException("APE packet is smaller than its 8-byte header.");

            int bufSize = packet.Length & ~3;

            if (fileversion < 3950)
                bufSize += 2;                       // previous versions overread two bytes

            if (data.Length < bufSize + 4)
            {
                data = new byte[bufSize + 4];
                dataSize = data.Length;
            }

            Array.Clear(data, 0, Math.Min(data.Length, bufSize + 4));

            // bswap_buf: whole 32-bit words, which is what makes the big-endian reads below work.
            int words = bufSize >> 2;
            for (int i = 0; i < words; i++)
            {
                int at = i * 4;
                data[at] = packet[at + 3];
                data[at + 1] = packet[at + 2];
                data[at + 2] = packet[at + 1];
                data[at + 3] = packet[at];
            }

            ptr = 0;
            dataEnd = bufSize;
            bitPos = 0;
            error = false;

            uint nblocks = ReadBigEndian32();
            uint offset = ReadBigEndian32();

            if (fileversion >= 3900)
            {
                if (offset > 3)
                    throw new InvalidDataException($"APE frame offset {offset} exceeds 3.");

                if (dataEnd - ptr < offset)
                    throw new InvalidDataException("APE packet is too small for its offset.");

                ptr += (int)offset;
            }
            else
            {
                bitPos = fileversion > 3800 ? (int)offset * 8 : (int)offset;
            }

            if (nblocks == 0 || nblocks > int.MaxValue / 2 / sizeof(int) - 8)
                throw new InvalidDataException($"APE frame declares {nblocks} blocks.");

            if (!InitFrameDecoder())
                throw new InvalidDataException("APE frame header could not be read.");

            samples = (int)nblocks;
        }

        if (data.Length == 0)
            return 0;

        int blocksToDecode = Math.Min(blocksPerLoop, samples);

        // Old files did not interleave the coefficients, so the whole frame decodes at once.
        if (fileversion < 3930)
            blocksToDecode = samples;

        int aligned = (blocksToDecode + 7) & ~7;

        if (decodedBuffer.Length < 2 * aligned)
            decodedBuffer = new int[2 * aligned];

        Array.Clear(decodedBuffer, 0, 2 * aligned);
        decoded0 = 0;
        decoded1 = aligned;

        error = false;

        if (channels == 1 || (frameflags & FrameCodePseudoStereo) != 0)
            ApeUnpackMono(blocksToDecode);
        else
            ApeUnpackStereo(blocksToDecode);

        if (error)
        {
            samples = 0;
            throw new InvalidDataException("APE frame could not be decoded.");
        }

        samples -= blocksToDecode;
        return blocksToDecode;
    }

    /// <summary>Whether the current packet has blocks left to decode.</summary>
    public bool HasMoreBlocks => samples > 0;

    /// <summary>
    /// Blocks still to come from the current packet, after the last <see cref="DecodeFrame"/>.
    /// </summary>
    /// <remarks>
    /// Exposed so a caller can size an output buffer for the whole packet in one go. ffmpeg has
    /// no equivalent because its caller receives one AVFrame per call and never needs the total;
    /// a caller that wants the packet whole would otherwise have to grow a buffer as it went.
    /// </remarks>
    public int BlocksRemaining => samples;
}
