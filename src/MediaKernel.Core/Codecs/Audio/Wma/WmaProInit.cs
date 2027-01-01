// WMA Pro, the initialisation half: decode_init_static and decode_init's WMAPRO arm.
//
// The context lives in WmaProDecoder.cs and the decoding functions in WmaProDecode.cs.

using System;
using System.Numerics;
using MediaKernel.Core.Codecs.MpegVideo;
using MediaKernel.Core.Dsp;
using MediaKernel.Core.Dsp.Tx;

namespace MediaKernel.Core.Codecs.Audio.Wma;

/// <summary>
/// The WMA Pro decoder: a translation of <c>wmaprodec.c</c>'s WMAPRO arm.
/// </summary>
/// <remarks>
/// XMA1 and XMA2 share this decoder in the C behind a different packet header. They are Xbox
/// game audio, outside a library player's scope, and are recorded as such in the port checklist -
/// so there is no <c>XMADecodeCtx</c>, no per-stream FIFO and no packet skipping here.
/// </remarks>
public sealed partial class WmaProDecoder
{
    // ── decode_init_static ──────────────────────────────────────────────────
    // The C declares fixed sizes for its static VLC buffers; those numbers are the output of
    // running its own builder, so they are not copied across. Vlc.InitFromLengths sizes the
    // table itself.
    private static readonly VLCElem[] SfVlc = BuildFromPairs(
        WmaProLimits.ScaleVlcBits, WmaProTables.ScaleTable, WmaProTables.HuffScaleSize, -60);

    private static readonly VLCElem[] SfRlVlc = BuildFromPairs(
        WmaProLimits.VlcBits, WmaProTables.ScaleRlTable, WmaProTables.HuffScaleRlSize, 0);

    private static readonly VLCElem[] Coef0Vlc = BuildFromSeparateArrays(
        WmaProLimits.VlcBits, WmaProTables.Coef0Lens, WmaProTables.Coef0Syms,
        WmaProTables.HuffCoef0Size, 0);

    private static readonly VLCElem[] Coef1Vlc = BuildFromPairs(
        WmaProLimits.VlcBits, WmaProTables.Coef1Table, WmaProTables.HuffCoef1Size, 0);

    private static readonly VLCElem[] Vec4Vlc = BuildFromSeparateArrays(
        WmaProLimits.VlcBits, WmaProTables.Vec4Lens, WmaProTables.Vec4Syms,
        WmaProTables.HuffVec4Size, -1);

    private static readonly VLCElem[] Vec2Vlc = BuildFromPairs(
        WmaProLimits.VlcBits, WmaProTables.Vec2Table, WmaProTables.HuffVec2Size, -1);

    private static readonly VLCElem[] Vec1Vlc = BuildFromPairs(
        WmaProLimits.VlcBits, WmaProTables.Vec1Table, WmaProTables.HuffVec1Size, 0);

    /// <summary><c>sin64</c>: <c>sin(i * pi / 64)</c>, for the decorrelation rotations.</summary>
    private static readonly float[] Sin64 = BuildSin64();

    /// <summary>
    /// <c>fval_tab</c>: the integers 0..15 as float BIT PATTERNS, so the vector coefficient path
    /// never converts an integer and a sign flip is an XOR of bit 31.
    /// </summary>
    private static ReadOnlySpan<uint> FvalTab =>
    [
        0x00000000, 0x3f800000, 0x40000000, 0x40400000,
        0x40800000, 0x40a00000, 0x40c00000, 0x40e00000,
        0x41000000, 0x41100000, 0x41200000, 0x41300000,
        0x41400000, 0x41500000, 0x41600000, 0x41700000,
    ];

    private const int Vec4MaxDepth =
        (WmaProTables.HuffVec4Maxbits + WmaProLimits.VlcBits - 1) / WmaProLimits.VlcBits;
    private const int Vec2MaxDepth =
        (WmaProTables.HuffVec2Maxbits + WmaProLimits.VlcBits - 1) / WmaProLimits.VlcBits;
    private const int Vec1MaxDepth =
        (WmaProTables.HuffVec1Maxbits + WmaProLimits.VlcBits - 1) / WmaProLimits.VlcBits;
    private const int ScaleMaxDepth =
        (WmaProTables.HuffScaleMaxbits + WmaProLimits.ScaleVlcBits - 1) / WmaProLimits.ScaleVlcBits;
    private const int ScaleRlMaxDepth =
        (WmaProTables.HuffScaleRlMaxbits + WmaProLimits.VlcBits - 1) / WmaProLimits.VlcBits;

    private readonly WmaProDecodeContext s = new();
    private readonly TxMdct?[] mdct = new TxMdct?[WmaProLimits.BlockSizes];
    private readonly float[][] windows = new float[WmaProLimits.BlockSizes][];
    private PutBitContext reservoir = null!;
    private GetBitContext gb;
    private GetBitContext pgb;

    public int SampleRate => s.SampleRate;

    public int Channels => s.NbChannels;

    /// <summary>The WAVEFORMATEXTENSIBLE channel mask from the extradata, or zero.</summary>
    public uint ChannelMask { get; private set; }

    public int SamplesPerFrame => s.SamplesPerFrame;

    /// <summary>True once a frame has been decoded and the first one discarded.</summary>
    public bool Initialized { get; private set; }

    /// <summary>
    /// <c>decode_init</c>'s WMAPRO arm.
    /// </summary>
    /// <param name="extradata">WAVEFORMATEX codec private data, at least 18 bytes.</param>
    /// <param name="sampleRate">The container's sample rate.</param>
    /// <param name="containerChannels">Used only when the extradata carries no channel mask.</param>
    /// <param name="blockAlign">
    /// <c>avctx->block_align</c>: the PACKET size. The C refuses a stream without it, and must -
    /// <c>log2_frame_size</c> is derived from it and is the width of the field every packet
    /// header and every length-prefixed frame begins with.
    /// </param>
    public void Initialize(ReadOnlySpan<byte> extradata, int sampleRate, int containerChannels,
                           int blockAlign)
    {
        if (blockAlign <= 0)
            throw new InvalidOperationException(
                "wmapro: block_align is not set. It is the packet size, and log2_frame_size - "
              + "the width of the length field every packet header begins with - is derived from "
              + "it, so there is nothing to parse without it.");

        if (extradata.Length < 18)
            throw new NotSupportedException(
                $"wmapro: {extradata.Length} bytes of extradata, under the 18 the WMAPRO layout "
              + "needs. The shorter forms are XMA1 and XMA2, which are Xbox game audio and "
              + "deliberately not ported.");

        s.BlockAlign = blockAlign;
        s.SampleRate = sampleRate;

        s.BitsPerSample = extradata[0] | (extradata[1] << 8);
        uint channelMask = (uint)(extradata[2] | (extradata[3] << 8)
                                | (extradata[4] << 16) | (extradata[5] << 24));
        ChannelMask = channelMask;
        s.DecodeFlags = extradata[14] | (extradata[15] << 8);
        s.NbChannels = channelMask != 0 ? BitOperations.PopCount(channelMask) : containerChannels;

        if (s.BitsPerSample is > 32 or < 1)
            throw new NotSupportedException(
                $"wmapro: {s.BitsPerSample} bits per sample, which FFmpeg reports as a missing "
              + "feature - so there is no reference decode to compare against.");

        s.Log2FrameSize = Log2(blockAlign) + 4;
        if (s.Log2FrameSize > 25)
            throw new NotSupportedException(
                $"wmapro: block align {blockAlign} gives log2_frame_size {s.Log2FrameSize}, over "
              + "the 25 FFmpeg supports.");

        s.SkipFrame = true;     // "skip first frame"
        s.PacketLoss = true;
        s.LenPrefix = (s.DecodeFlags & 0x40) != 0;

        int bits = Wma.GetFrameLenBits(sampleRate, 3, (uint)s.DecodeFlags);
        if (bits > WmaProLimits.BlockMaxBits)
            throw new NotSupportedException(
                "wmapro: 14-bit block sizes, which FFmpeg reports as a missing feature.");
        s.SamplesPerFrame = 1 << bits;

        int log2MaxNumSubframes = (s.DecodeFlags & 0x38) >> 3;
        s.MaxNumSubframes = 1 << log2MaxNumSubframes;

        // Four and sixteen subframes use a one-bit "is maximum length" prefix; the other counts
        // spend the full field. Getting this wrong is a one-bit desync on the first subframe.
        if (s.MaxNumSubframes is 16 or 4)
            s.MaxSubframeLenBit = true;

        s.SubframeLenBits = Log2(log2MaxNumSubframes) + 1;

        int numPossibleBlockSizes = log2MaxNumSubframes + 1;
        s.MinSamplesPerSubframe = s.SamplesPerFrame / s.MaxNumSubframes;
        s.DynamicRangeCompression = (s.DecodeFlags & 0x80) != 0;

        if (s.MaxNumSubframes > WmaProLimits.MaxSubframes)
            throw new InvalidOperationException(
                $"wmapro: {s.MaxNumSubframes} subframes, over the {WmaProLimits.MaxSubframes} "
              + "the format allows.");

        if (s.MinSamplesPerSubframe < WmaProLimits.BlockMinSize)
            throw new InvalidOperationException(
                $"wmapro: min_samples_per_subframe {s.MinSamplesPerSubframe} is under the "
              + $"minimum block size of {WmaProLimits.BlockMinSize}.");

        if (s.NbChannels <= 0)
            throw new InvalidOperationException($"wmapro: {s.NbChannels} channels.");
        if (s.NbChannels > WmaProLimits.MaxChannels)
            throw new NotSupportedException(
                $"wmapro: {s.NbChannels} channels, over the {WmaProLimits.MaxChannels} FFmpeg "
              + "handles.");

        for (int i = 0; i < s.NbChannels; i++)
            s.Channel[i].PrevBlockLen = s.SamplesPerFrame;

        // The LFE's index is its position among the set bits of the low nibble of the mask;
        // bit 3 is the LFE in WAVEFORMATEXTENSIBLE's channel order.
        s.LfeChannel = -1;
        if ((channelMask & 8) != 0)
        {
            for (uint mask = 1; mask < 16; mask <<= 1)
                if ((channelMask & mask) != 0)
                    ++s.LfeChannel;
        }

        BuildScaleFactorBands(numPossibleBlockSizes);
        BuildScaleFactorResampleMatrix(numPossibleBlockSizes);

        // One inverse MDCT per possible block size. The scale carries both the transform's 1/N
        // and the conversion from the format's integer sample scale to [-1, 1).
        for (int i = 0; i < WmaProLimits.BlockSizes; i++)
        {
            float scale = (float)(1.0 / (1 << (WmaProLimits.BlockMinBits + i - 1))
                                      / (1L << (s.BitsPerSample - 1)));
            mdct[i] = TxMdct.Create(1 << (WmaProLimits.BlockMinBits + i),
                                    inverse: true, full: false, scale);
        }

        // windows[k] is for a block of 1 << (BLOCK_MIN_BITS + k) samples, which is
        // ff_sine_windows[BLOCK_MIN_BITS + k] - a table with that many entries, because the
        // overlap-add reads 2 * (winlen / 2) of them.
        for (int i = 0; i < WmaProLimits.BlockSizes; i++)
            windows[i] = SineWindows.Get(1 << (WmaProLimits.BlockMinBits + i));

        for (int i = 0; i < numPossibleBlockSizes; i++)
        {
            int blockSize = s.SamplesPerFrame >> i;
            int cutoff = (int)(((440L * blockSize) + (3L * (sampleRate >> 1)) - 1) / sampleRate);
            s.SubwooferCutoffs[i] = Math.Clamp(cutoff, 4, blockSize);
        }

        reservoir = new PutBitContext(s.FrameData, WmaProLimits.MaxFrameSize);
        Initialized = true;
    }

    /// <summary>
    /// The scale factor band offsets for every possible block size, from the critical bands.
    /// </summary>
    /// <remarks>
    /// Offsets are forced to multiples of four and must strictly increase, so a candidate that
    /// does not exceed the previous one is DROPPED rather than stored - two bands at one offset
    /// would leave one empty and its scale factor meaningless.
    /// </remarks>
    private void BuildScaleFactorBands(int numPossibleBlockSizes)
    {
        for (int i = 0; i < numPossibleBlockSizes; i++)
        {
            int subframeLen = s.SamplesPerFrame >> i;
            int band = 1;
            int at = i * WmaProLimits.MaxBands;

            s.SfbOffsets[at] = 0;

            for (int x = 0; x < WmaProLimits.MaxBands - 1
                            && s.SfbOffsets[at + band - 1] < subframeLen; x++)
            {
                int offset = (subframeLen * 2 * WmaProTables.CriticalFreq[x]) / s.SampleRate + 2;
                offset &= ~3;
                if (offset > s.SfbOffsets[at + band - 1])
                    s.SfbOffsets[at + band++] = offset;

                if (offset >= subframeLen)
                    break;
            }

            s.SfbOffsets[at + band - 1] = subframeLen;
            s.NumSfb[i] = band - 1;

            if (s.NumSfb[i] <= 0)
                throw new InvalidOperationException(
                    $"wmapro: a block size of {subframeLen} produced no scale factor bands.");
        }
    }

    /// <summary>
    /// <c>sf_offsets</c>: for each pair of block sizes, which band of one holds the centre of
    /// each band of the other.
    /// </summary>
    /// <remarks>
    /// Scale factors are shared between subframes of different lengths and every length has its
    /// own band layout, so reuse means a band-to-band map. The centre of band <c>b</c> is
    /// compared at the FINEST scale - each offset shifted up by its own block index - which is
    /// why the comparison shifts <c>sfb_offsets[x][v + 1]</c> by <c>x</c> against an offset
    /// already shifted by <c>i</c>.
    /// </remarks>
    private void BuildScaleFactorResampleMatrix(int numPossibleBlockSizes)
    {
        for (int i = 0; i < numPossibleBlockSizes; i++)
        {
            for (int b = 0; b < s.NumSfb[i]; b++)
            {
                int offset = ((s.SfbOffsets[(i * WmaProLimits.MaxBands) + b]
                             + s.SfbOffsets[(i * WmaProLimits.MaxBands) + b + 1] - 1) << i) >> 1;

                for (int x = 0; x < numPossibleBlockSizes; x++)
                {
                    int v = 0;
                    while (s.SfbOffsets[(x * WmaProLimits.MaxBands) + v + 1] << x < offset)
                    {
                        v++;
                        if (v >= WmaProLimits.MaxBands)
                            throw new InvalidOperationException(
                                "wmapro: the scale factor resample matrix ran past "
                              + WmaProLimits.MaxBands + " bands.");
                    }

                    s.SfOffsets[(i * WmaProLimits.BlockSizes * WmaProLimits.MaxBands)
                              + (x * WmaProLimits.MaxBands) + b] = v;
                }
            }
        }
    }

    private static float[] BuildSin64()
    {
        var table = new float[33];
        for (int i = 0; i < 33; i++)
            table[i] = (float)Math.Sin(i * Math.PI / 64.0);
        return table;
    }

    /// <summary><c>av_log2</c>.</summary>
    private static int Log2(int value)
    {
        int result = 0;
        while ((value >>= 1) != 0) result++;
        return result;
    }

    /// <summary>
    /// A VLC from a table of <c>{length, symbol}</c> pairs - the shape
    /// <c>VLC_INIT_STATIC_TABLE_FROM_LENGTHS</c> gets from <c>&amp;table[0][1]</c> and
    /// <c>&amp;table[0][0]</c> with a stride of two.
    /// </summary>
    private static VLCElem[] BuildFromPairs(int nbBits, ReadOnlySpan<byte> table, int entries,
                                            int symbolOffset)
    {
        byte[] pairs = table[..(entries * 2)].ToArray();
        return Vlc.InitFromLengths(nbBits, entries,
                                   i => pairs[(i * 2) + 1],
                                   i => pairs[(i * 2) + 0],
                                   symbolOffset);
    }

    /// <summary>A VLC whose lengths and symbols are separate arrays.</summary>
    private static VLCElem[] BuildFromSeparateArrays(int nbBits, ReadOnlySpan<byte> lengths,
                                                     ReadOnlySpan<ushort> symbols, int entries,
                                                     int symbolOffset)
    {
        byte[] lengthArray = lengths[..entries].ToArray();
        ushort[] symbolArray = symbols[..entries].ToArray();
        return Vlc.InitFromLengths(nbBits, entries,
                                   i => lengthArray[i],
                                   i => symbolArray[i],
                                   symbolOffset);
    }
}
