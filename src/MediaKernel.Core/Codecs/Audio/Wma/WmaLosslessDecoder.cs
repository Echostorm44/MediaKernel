// WMA Lossless decoder: a translation of libavcodec/wmalosslessdec.c.
//
// WHY THIS FORMAT. "Windows Media Audio Lossless" was a plain dropdown choice in Windows Media
// Player's rip dialog for about a decade, beside WMA Pro. Someone who ripped their CDs on
// Windows in that period can have a whole library of it without having chosen anything unusual.
//
// IT IS NOT WMA PRO. The name is the only thing they share. There is no transform here at all:
// every sample is predicted from previous ones by a stack of adaptive filters and what the
// bitstream carries is the residue. The stack, in the order it is undone:
//
//   CDLMS   cascaded sign-sign LMS filters, up to nine per channel, each with its own order
//           and scaling. These do the bulk of the prediction.
//   MCLMS   a multichannel LMS stage predicting each channel from all channels' history.
//   decorr  inter-channel decorrelation, a mid/side step for stereo.
//   acfilter a fixed-coefficient FIR over the already-reconstructed samples.
//
// "Lossless" sets the bar for the gate: the output is not close to FFmpeg's, it is equal to it.
//
// WHAT IS NOT HERE. Arithmetic coding, which FFmpeg reports as a missing feature and refuses -
// so there is no reference decode for it - and the inverse LPC filter, which FFmpeg parses and
// then warns "expect wrong output" about, meaning its own output is not a reference either.

using System;

namespace MediaKernel.Core.Codecs.Audio.Wma;

/// <summary>Limits from the top of wmalosslessdec.c.</summary>
internal static class WmaLosslessLimits
{
    public const int MaxChannels = 8;
    public const int MaxSubframes = 32;
    public const int MaxFrameSize = 32768;
    public const int MaxOrder = 256;

    public const int BlockMinBits = 6;
    public const int BlockMaxBits = 14;
    public const int BlockMaxSize = 1 << BlockMaxBits;

    /// <summary>
    /// <c>WMALL_COEFF_PAD_SIZE</c>: 16 BYTES of zero padding past each coefficient array.
    /// </summary>
    /// <remarks>
    /// Not decoration. The LMS inner product runs over <c>FFALIGN(order, ROUND)</c> taps - 16 for
    /// the 16-bit path and 8 for the 32-bit one - so it deliberately reads past the order into
    /// this padding, and the padding must be zero for those taps to contribute nothing.
    /// </remarks>
    public const int CoeffPadBytes = 16;

    /// <summary>Entries, not bytes: the padding is 16 bytes, which is 8 shorts.</summary>
    public const int CoeffPadShorts = CoeffPadBytes / 2;
}

/// <summary>One cascaded LMS filter: <c>WmallDecodeCtx.cdlms[ch][i]</c>.</summary>
internal sealed class WmaLosslessCdlms
{
    public int Order;
    public int Scaling;
    public int CoefSend;
    public int BitSend;

    /// <summary><c>coefs[MAX_ORDER + PAD/2]</c>.</summary>
    public readonly short[] Coefs =
        new short[WmaLosslessLimits.MaxOrder + WmaLosslessLimits.CoeffPadShorts];

    /// <summary>
    /// <c>lms_prevvalues</c>, declared <c>int32_t[MAX_ORDER * 2 + PAD/2]</c> and
    /// <b>reinterpreted as <c>int16_t*</c> by the 16-bit path</b>.
    /// </summary>
    /// <remarks>
    /// The C casts this array to <c>int16_t*</c> in <c>revert_cdlms16</c> and
    /// <c>lms_update16</c>, so a 16-bit stream uses it as twice as many half-width slots. A
    /// stream is one bit depth throughout, so the two views never need to agree on content -
    /// but they must be the SAME STORAGE, because <c>clear_codec_buffers</c> zeroes it as
    /// int32 and the 16-bit path then reads it as int16.
    /// </remarks>
    public readonly int[] LmsPrevValues =
        new int[(WmaLosslessLimits.MaxOrder * 2) + WmaLosslessLimits.CoeffPadShorts];

    /// <summary><c>lms_updates[MAX_ORDER * 2 + PAD/2]</c>.</summary>
    public readonly short[] LmsUpdates =
        new short[(WmaLosslessLimits.MaxOrder * 2) + WmaLosslessLimits.CoeffPadShorts];

    public int Recent;
}

/// <summary><c>WmallChannelCtx</c>.</summary>
internal sealed class WmaLosslessChannel
{
    public int PrevBlockLen;
    public int NumSubframes;
    public readonly int[] SubframeLen = new int[WmaLosslessLimits.MaxSubframes];
    public readonly int[] SubframeOffsets = new int[WmaLosslessLimits.MaxSubframes];
    public int CurSubframe;
    public int DecodedSamples;
    public int QuantStep;
    public int TransientCounter;
}

/// <summary><c>WmallDecodeCtx</c>.</summary>
internal sealed class WmaLosslessContext
{
    // ── From the extradata ──────────────────────────────────────────────────
    public int DecodeFlags;
    public bool LenPrefix;
    public bool DynamicRangeCompression;
    public int BitsPerSample;
    public int SamplesPerFrame;
    public int Log2FrameSize;
    public int NumChannels;
    public int LfeChannel = -1;
    public int MaxNumSubframes;
    public int SubframeLenBits;
    public int MinSamplesPerSubframe;
    public bool BV3Rtm;
    public int BlockAlign;
    public int SampleRate;
    public int MaxFrameSize;

    // ── The bit reservoir ───────────────────────────────────────────────────
    public byte[] FrameData = [];
    public int NextPacketStart;
    public int PacketOffset;
    public int PacketSequenceNumber;
    public int NumSavedBits;
    public int FrameOffset;
    public int SubframeOffsetBits;
    public bool PacketLoss = true;
    public bool PacketDone;

    // ── Frame state ─────────────────────────────────────────────────────────
    public uint FrameNum;
    public int BufBitSize;
    public int DrcGain;
    public bool SkipFrame = true;
    public bool ParsedAllSubframes;

    /// <summary>Samples written into each output plane so far this frame.</summary>
    public readonly int[] SamplesWritten = new int[WmaLosslessLimits.MaxChannels];

    /// <summary>How many samples the frame says it holds, after any end skip.</summary>
    public int FrameSamples;

    // ── Subframe state ──────────────────────────────────────────────────────
    public int SubframeLen;
    public int ChannelsForCurSubframe;
    public readonly int[] ChannelIndexesForCurSubframe = new int[WmaLosslessLimits.MaxChannels];

    public readonly WmaLosslessChannel[] Channel = CreateChannels();

    // ── The filter stack ────────────────────────────────────────────────────
    public bool DoArithCoding;
    public bool DoAcFilter;
    public bool DoInterChDecorr;
    public bool DoMclms;
    public bool DoLpc;

    public int AcFilterOrder;
    public int AcFilterScaling;
    public readonly short[] AcFilterCoeffs = new short[16];

    /// <summary><c>acfilter_prevvalues[MAX_CHANNELS][16]</c>, flattened 16 wide.</summary>
    public readonly int[] AcFilterPrevValues = new int[WmaLosslessLimits.MaxChannels * 16];

    public int MclmsOrder;
    public int MclmsScaling;

    public readonly short[] MclmsCoeffs =
        new short[WmaLosslessLimits.MaxChannels * WmaLosslessLimits.MaxChannels * 32];

    public readonly short[] MclmsCoeffsCur =
        new short[WmaLosslessLimits.MaxChannels * WmaLosslessLimits.MaxChannels];

    public readonly int[] MclmsPrevValues = new int[WmaLosslessLimits.MaxChannels * 2 * 32];
    public readonly int[] MclmsUpdates = new int[WmaLosslessLimits.MaxChannels * 2 * 32];

    public int MclmsRecent;
    public int MovaveScaling;
    public int QuantStepsize;

    /// <summary><c>cdlms[MAX_CHANNELS][9]</c>.</summary>
    public readonly WmaLosslessCdlms[][] Cdlms = CreateCdlms();

    public readonly int[] CdlmsTtl = new int[WmaLosslessLimits.MaxChannels];

    public readonly bool[] IsChannelCoded = new bool[WmaLosslessLimits.MaxChannels];
    public readonly int[] UpdateSpeed = new int[WmaLosslessLimits.MaxChannels];
    public readonly bool[] Transient = new bool[WmaLosslessLimits.MaxChannels];
    public readonly int[] TransientPos = new int[WmaLosslessLimits.MaxChannels];
    public bool SeekableTile;
    public readonly uint[] AveSum = new uint[WmaLosslessLimits.MaxChannels];

    /// <summary><c>channel_residues[MAX_CHANNELS][BLOCK_MAX_SIZE]</c>.</summary>
    public readonly int[][] ChannelResidues = CreateResidues();

    /// <summary><c>lpc_coefs[MAX_CHANNELS][40]</c>, flattened 40 wide.</summary>
    public readonly int[] LpcCoefs = new int[WmaLosslessLimits.MaxChannels * 40];

    public int LpcOrder;
    public int LpcScaling;
    public int LpcIntbits;

    private static WmaLosslessChannel[] CreateChannels()
    {
        var channels = new WmaLosslessChannel[WmaLosslessLimits.MaxChannels];
        for (int i = 0; i < channels.Length; i++) channels[i] = new WmaLosslessChannel();
        return channels;
    }

    private static WmaLosslessCdlms[][] CreateCdlms()
    {
        var all = new WmaLosslessCdlms[WmaLosslessLimits.MaxChannels][];
        for (int c = 0; c < all.Length; c++)
        {
            all[c] = new WmaLosslessCdlms[9];
            for (int i = 0; i < 9; i++) all[c][i] = new WmaLosslessCdlms();
        }

        return all;
    }

    private static int[][] CreateResidues()
    {
        var all = new int[WmaLosslessLimits.MaxChannels][];
        for (int c = 0; c < all.Length; c++)
            all[c] = new int[WmaLosslessLimits.BlockMaxSize];
        return all;
    }
}
