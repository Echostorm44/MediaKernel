// WMA Pro decoder: a translation of libavcodec/wmaprodec.c.
//
// WHY THIS FORMAT. Windows Media Player's rip dialog offered "Windows Media Audio Pro" as a
// plain dropdown choice for about a decade, so a shelf of it required no unusual decision by
// anyone. The person with that shelf is exactly who leaves MediaMonkey or iTunes.
//
// WHAT IT IS NOT. wmaprodec.c also decodes XMA1 and XMA2 - Xbox game audio - which share this
// decoder's frame layout behind a different packet header. Those are out of scope for a library
// player and are recorded as such in the port checklist, so everything here is the WMAPRO arm:
// no XMADecodeCtx, no per-stream FIFOs, no packet skipping.
//
// HOW IT WORKS, in one paragraph. A frame holds a fixed number of samples per channel, and each
// channel may split them into subframes of DIFFERENT lengths - the tile header reconstructs that
// split by repeatedly asking which channels contain the next subframe size. A subframe is then
// decoded for every channel that shares its offset and length at once, because channel coupling
// works across that group: coefficients are coded as 4-, 2- or 1-wide Huffman vectors and then
// run-level coded, scale factors are DPCM or run-level coded against a resampled copy of the
// previous block's, and a per-group decorrelation matrix mixes the channels back apart. Each
// subframe ends in an IMDCT whose output is windowed and overlap-added into a buffer one and a
// half frames long.
//
// AND THE BIT RESERVOIR. A frame does not have to fit in a packet. Every packet says how many
// bits at its front belong to the PREVIOUS frame, and the decoder keeps a reservoir it appends
// to and decodes out of, so a frame can span packets in either direction. That is why decoding
// is driven by a packet-level state machine rather than a frame loop.

using System;
using MediaKernel.Core.Codecs;
using MediaKernel.Core.Codecs.MpegVideo;

namespace MediaKernel.Core.Codecs.Audio.Wma;

/// <summary>Limits and derived sizes: the <c>#define</c>s at the top of wmaprodec.c.</summary>
internal static class WmaProLimits
{
    public const int MaxChannels = 8;
    public const int MaxSubframes = 32;
    public const int MaxBands = 29;
    public const int MaxFrameSize = 32768;

    public const int BlockMinBits = 6;
    public const int BlockMaxBits = 13;
    public const int BlockMinSize = 1 << BlockMinBits;
    public const int BlockMaxSize = 1 << BlockMaxBits;
    public const int BlockSizes = BlockMaxBits - BlockMinBits + 1;

    public const int VlcBits = 9;
    public const int ScaleVlcBits = 8;
}

/// <summary><c>WMAProChannelCtx</c>: the per-channel frame state.</summary>
internal sealed class WmaProChannel
{
    public int PrevBlockLen;
    public bool TransmitCoefs;
    public int NumSubframes;
    public readonly int[] SubframeLen = new int[WmaProLimits.MaxSubframes];
    public readonly int[] SubframeOffset = new int[WmaProLimits.MaxSubframes];
    public int CurSubframe;
    public int DecodedSamples;
    public bool Grouped;
    public int QuantStep;
    public bool ReuseSf;
    public int ScaleFactorStep;
    public int MaxScaleFactor;

    /// <summary>
    /// <c>saved_scale_factors[2][MAX_BANDS]</c>: the transmitted values and the resampled ones.
    /// </summary>
    /// <remarks>
    /// Two buffers, not one. Scale factors can be reused across subframes of DIFFERENT lengths,
    /// and each length has its own band layout, so the values have to be resampled onto the new
    /// layout while the last transmitted set is kept intact to resample from again.
    /// </remarks>
    public readonly int[][] SavedScaleFactors =
    [
        new int[WmaProLimits.MaxBands],
        new int[WmaProLimits.MaxBands],
    ];

    public int ScaleFactorIdx;

    /// <summary>Which of <see cref="SavedScaleFactors"/> decoding reads this subframe.</summary>
    public int[] ScaleFactors = [];

    public int TableIdx;

    /// <summary>Where this channel's coefficients start inside <see cref="Out"/>.</summary>
    public int CoeffsOffset;

    public int NumVecCoeffs;

    /// <summary>
    /// <c>out</c>: one and a half frames. The IMDCT writes a whole block, the window overlaps it
    /// with the previous block's tail, and the second half carries over to the next frame.
    /// </summary>
    public readonly float[] Out =
        new float[WmaProLimits.BlockMaxSize + (WmaProLimits.BlockMaxSize / 2)];
}

/// <summary><c>WMAProChannelGrp</c>: a set of channels that share a decorrelation transform.</summary>
internal sealed class WmaProChannelGroup
{
    public int NumChannels;
    public bool Transform;
    public readonly bool[] TransformBand = new bool[WmaProLimits.MaxBands];

    public readonly float[] DecorrelationMatrix =
        new float[WmaProLimits.MaxChannels * WmaProLimits.MaxChannels];

    /// <summary>Indexes into <see cref="WmaProDecodeContext.Channel"/>, in group order.</summary>
    public readonly int[] ChannelIndex = new int[WmaProLimits.MaxChannels];
}

/// <summary><c>WMAProDecodeCtx</c>: everything the decoder carries between calls.</summary>
internal sealed class WmaProDecodeContext
{
    // ── Set once, from the extradata ─────────────────────────────────────────
    public int DecodeFlags;
    public bool LenPrefix;
    public bool DynamicRangeCompression;
    public int BitsPerSample;
    public int SamplesPerFrame;
    public int Log2FrameSize;
    public int LfeChannel = -1;
    public int MaxNumSubframes;
    public int SubframeLenBits;
    public bool MaxSubframeLenBit;
    public int MinSamplesPerSubframe;
    public int NbChannels;
    public int BlockAlign;
    public int SampleRate;

    public readonly int[] NumSfb = new int[WmaProLimits.BlockSizes];

    /// <summary><c>sfb_offsets[BLOCK_SIZES][MAX_BANDS]</c>, flattened.</summary>
    public readonly int[] SfbOffsets =
        new int[WmaProLimits.BlockSizes * WmaProLimits.MaxBands];

    /// <summary><c>sf_offsets[BLOCK_SIZES][BLOCK_SIZES][MAX_BANDS]</c>, flattened.</summary>
    public readonly int[] SfOffsets =
        new int[WmaProLimits.BlockSizes * WmaProLimits.BlockSizes * WmaProLimits.MaxBands];

    public readonly int[] SubwooferCutoffs = new int[WmaProLimits.BlockSizes];

    // ── Packet-level state: the bit reservoir ────────────────────────────────
    public readonly byte[] FrameData = new byte[WmaProLimits.MaxFrameSize + 64];
    public int NextPacketStart;
    public int PacketOffset;
    public int PacketSequenceNumber;
    public int NumSavedBits;
    public int FrameOffset;
    public int SubframeOffsetBits;
    public bool PacketLoss = true;
    public bool PacketDone;
    public bool EofDone;

    // ── Frame-level state ────────────────────────────────────────────────────
    public uint FrameNum;
    public int BufBitSize;
    public int DrcGain;
    public bool SkipFrame = true;
    public bool ParsedAllSubframes;
    public int TrimStart;
    public int TrimEnd;

    // ── Subframe-level state ────────────────────────────────────────────────
    public int SubframeLen;
    public int ChannelsForCurSubframe;
    public readonly int[] ChannelIndexesForCurSubframe = new int[WmaProLimits.MaxChannels];
    public int NumBands;
    public bool TransmitNumVecCoeffs;
    public int CurSfbOffsetsBase;
    public int TableIdx;
    public int EscLen;

    public int NumChGroups;

    public readonly WmaProChannelGroup[] ChGroup =
        CreateGroups();

    public readonly WmaProChannel[] Channel = CreateChannels();

    /// <summary>IMDCT scratch, <c>tmp</c>.</summary>
    public readonly float[] Tmp = new float[WmaProLimits.BlockMaxSize];

    private static WmaProChannelGroup[] CreateGroups()
    {
        var groups = new WmaProChannelGroup[WmaProLimits.MaxChannels];
        for (int i = 0; i < groups.Length; i++) groups[i] = new WmaProChannelGroup();
        return groups;
    }

    private static WmaProChannel[] CreateChannels()
    {
        var channels = new WmaProChannel[WmaProLimits.MaxChannels];
        for (int i = 0; i < channels.Length; i++) channels[i] = new WmaProChannel();
        return channels;
    }
}
