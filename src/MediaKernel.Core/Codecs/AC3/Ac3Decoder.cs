// libavcodec/ac3dec.c and ac3dec_float.c: the AC-3 and E-AC-3 decoder. What only E-AC-3 uses, from
// eac3dec.c, is in Ac3Decoder.Eac3.cs.
//
// Not here, and recorded as such in the function registry: the options to downmix inside the
// decoder, to scale the dynamic range and to aim at a level. Their defaults change nothing.

using System;
using System.Numerics;
using MediaKernel.Core.AudioResampling.Swr;
using MediaKernel.Core.Codecs.Audio;
using MediaKernel.Core.Codecs.Vorbis;
using MediaKernel.Core.Dsp.Tx;

namespace MediaKernel.Core.Codecs.AC3;

/// <summary>Decodes AC-3 and E-AC-3 to interleaved float samples.</summary>
public sealed partial class Ac3Decoder
{
    /// <summary>The most samples a frame holds for one channel. E-AC-3 frames may hold fewer.</summary>
    public const int SamplesPerFrame = MaxBlocks * BlockSize;

    /// <summary>
    /// The most channels a frame decodes to, <c>EAC3_MAX_CHANNELS</c>. AC-3 itself has six; the
    /// dependent frames of E-AC-3 add the rest.
    /// </summary>
    public const int MaxChannels = 16;

    private const int MaxBlocks = 6;
    private const int BlockSize = 256;
    private const int MaxCoefs = 256;

    /// <summary><c>AC3_MAX_CHANNELS</c>: what one frame codes, the coupling channel included.</summary>
    private const int CodedChannels = 7;

    private const int CouplingChannel = 0;
    private const int FrameBufferSize = 32768;
    private const int PaddingSize = 64;

    private const int ModeDualMono = 0, ModeMono = 1, ModeStereo = 2, Mode3F = 3,
        Mode2F1R = 4, Mode3F1R = 5, Mode2F2R = 6, Mode3F2R = 7;
    private const int OutputLfeOn = 8;
    private const int ExpReuse = 0;
    private const int DbaNew = 1, DbaNone = 2, DbaReserved = 3;

    private static readonly float[] Window = Dsp.Windows.KbdWindow(5.0f, BlockSize);

    /// <summary><c>dynamic_range_tab</c>, A/52 7.7.1.</summary>
    private static readonly float[] DynamicRangeTable = BuildDynamicRangeTable();

    private static readonly int[] Bap1Mantissas = BuildGrouped(32, 3, 3);
    private static readonly int[] Bap2Mantissas = BuildGrouped(128, 5, 3);
    private static readonly int[] Bap4Mantissas = BuildGrouped(128, 11, 2);
    private static readonly int[] Bap3Mantissas = BuildSymmetric(7);
    private static readonly int[] Bap5Mantissas = BuildSymmetric(15);

    /// <summary><c>ff_ac3_quantization_tab</c></summary>
    private static ReadOnlySpan<byte> QuantizationTab =>
        [0, 3, 5, 7, 11, 15, 5, 6, 7, 8, 9, 10, 11, 12, 14, 16];

    /// <summary><c>ff_ac3_rematrix_band_tab</c></summary>
    private static ReadOnlySpan<byte> RematrixBands => [13, 25, 37, 61, 253];

    /// <summary><c>ff_ac3_channel_layout_tab</c></summary>
    private static ReadOnlySpan<ushort> ChannelLayouts =>
        [0x3, 0x4, 0x3, 0x7, 0x103, 0x107, 0x603, 0x607];

    /// <summary><c>ff_ac3_dec_channel_map</c>, [mode][lfe][channel].</summary>
    private static ReadOnlySpan<byte> DecChannelMap =>
    [
        0, 1, 0, 0, 0, 0,   0, 1, 2, 0, 0, 0,
        0, 0, 0, 0, 0, 0,   0, 1, 0, 0, 0, 0,
        0, 1, 0, 0, 0, 0,   0, 1, 2, 0, 0, 0,
        0, 2, 1, 0, 0, 0,   0, 2, 1, 3, 0, 0,
        0, 1, 2, 0, 0, 0,   0, 1, 3, 2, 0, 0,
        0, 2, 1, 3, 0, 0,   0, 2, 1, 4, 3, 0,
        0, 1, 2, 3, 0, 0,   0, 1, 4, 2, 3, 0,
        0, 2, 1, 3, 4, 0,   0, 2, 1, 5, 3, 4,
    ];

    // Per decoder: a transform keeps scratch of its own for some lengths, and decoders run on
    // several threads at once.
    private readonly TxMdct tx128 = TxMdct.Create(128, inverse: true, full: false, scale: 1.0f);
    private readonly TxMdct tx256 = TxMdct.Create(256, inverse: true, full: false, scale: 1.0f);

    // Bit stream information.
    private int frameType, substreamId, superframeSize, frameSize, sampleRate, numBlocks;
    private int bitstreamId, channelMode, channelMap;
    private bool lfeOn, eac3;

    // Frame syntax.
    private int snrOffsetStrategy;
    private bool blockSwitchSyntax, ditherFlagSyntax, bitAllocationSyntax, fastGainSyntax;
    private bool dbaSyntax, skipSyntax;

    // Coupling.
    private readonly bool[] cplInUse = new bool[MaxBlocks];
    private readonly bool[] cplStrategyExists = new bool[MaxBlocks];
    private readonly bool[] channelInCpl = new bool[CodedChannels];
    private bool phaseFlagsInUse;
    private readonly bool[] phaseFlags = new bool[18];
    private int numCplBands;
    private readonly byte[] cplBandStruct = new byte[18];
    private readonly byte[] cplBandSizes = new byte[22];
    private readonly bool[] firstCplCoords = new bool[CodedChannels];
    private readonly int[][] cplCoords = Jagged<int>(CodedChannels, 18);

    // Channels.
    private int fbwChannels, channels, lfeCh, outputMode, prevOutputMode, outChannels;
    private bool downmixed = true;
    private readonly float[] dynamicRange = new float[2];
    private readonly int[] startFreq = new int[CodedChannels];
    private readonly int[] endFreq = new int[CodedChannels];

    // Rematrixing.
    private int numRematrixingBands;
    private readonly bool[] rematrixingFlags = new bool[4];

    // Exponents and bit allocation.
    private readonly int[] numExpGroups = new int[CodedChannels];
    private readonly int[][] dexps = Jagged<int>(CodedChannels, MaxCoefs);
    private readonly int[] expStrategy = new int[MaxBlocks * CodedChannels];
    private readonly int[] groupedExponents = new int[256];
    private readonly byte[] bitAllocStages = new byte[CodedChannels];
    private Ac3BitAllocParameters bitAlloc;
    private bool firstCplLeak;
    private readonly int[] snrOffset = new int[CodedChannels];
    private readonly int[] fastGain = new int[CodedChannels];
    private readonly int[][] bap = Jagged<int>(CodedChannels, MaxCoefs);
    private readonly int[][] psd = Jagged<int>(CodedChannels, MaxCoefs);
    private readonly int[][] bandPsd = Jagged<int>(CodedChannels, Ac3BitAllocator.CriticalBands);
    private readonly int[][] mask = Jagged<int>(CodedChannels, Ac3BitAllocator.CriticalBands);
    private readonly int[] excite = new int[Ac3BitAllocator.CriticalBands];
    private readonly int[] dbaMode = new int[CodedChannels];
    private readonly int[] dbaSegments = new int[CodedChannels];
    private readonly byte[][] dbaOffsets = Jagged<byte>(CodedChannels, 8);
    private readonly byte[][] dbaLengths = Jagged<byte>(CodedChannels, 8);
    private readonly byte[][] dbaValues = Jagged<byte>(CodedChannels, 8);

    // Mantissas left over from a group, mant_groups.
    private int b1, b2, b4, b1Mant0, b1Mant1, b2Mant0, b2Mant1, b4Mant;

    private readonly bool[] ditherFlag = new bool[CodedChannels];
    private readonly Ac3Lfg dither = new(0);
    private readonly bool[] blockSwitch = new bool[CodedChannels];

    private readonly int[][] fixedCoeffs = Jagged<int>(CodedChannels, MaxCoefs);
    private readonly float[][] transformCoeffs = Jagged<float>(CodedChannels, MaxCoefs);
    private readonly float[][] delay = Jagged<float>(MaxChannels, BlockSize);
    private readonly float[] tmpOutput = new float[BlockSize];
    private readonly byte[] inputBuffer = new byte[FrameBufferSize + PaddingSize];

    /// <summary>
    /// The C's <c>output</c>, one block for each channel kept for concealment, and after it
    /// <c>output_buffer</c>, one frame for each channel. One array, because <c>outptr</c> and the
    /// local <c>output</c> point into either.
    /// </summary>
    private readonly float[] pcm = new float[MaxChannels * (BlockSize + SamplesPerFrame)];
    private const int OutputBuffer = MaxChannels * BlockSize;

    private readonly int[] outPtr = new int[CodedChannels];
    private readonly int[] output = new int[CodedChannels];
    private readonly int[] extendedChannelMap = new int[MaxChannels];

    /// <summary>Sample rate of the last good frame, or 0 before there is one.</summary>
    public int SampleRate { get; private set; }

    /// <summary>Channels of the last frame, or 0 before there is one.</summary>
    public int ChannelCount { get; private set; }

    /// <summary>The speakers of the last frame as an <c>AV_CH_*</c> mask, or 0.</summary>
    public ulong ChannelMask { get; private set; }

    /// <summary>
    /// How the stream wants to be mixed down, <c>AVDownmixInfo</c>, or null when it has no more
    /// than two channels.
    /// </summary>
    internal AudioMixLevels? MixLevels { get; private set; }

    private Ac3HeaderInfo header;

    /// <summary>Why the last frame was refused or had to be concealed, or null.</summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// Whether the last frame was damaged and the previous sound was repeated in its place,
    /// <c>FF_DECODE_ERROR_INVALID_BITSTREAM</c>.
    /// </summary>
    public bool LastFrameWasConcealed { get; private set; }

    /// <summary>
    /// <c>cons_noisegen</c>: seed the noise from the frame, so that a frame sounds the same
    /// wherever decoding started.
    /// </summary>
    public bool ConsistentNoiseGeneration { get; set; }

    /// <summary><c>ac3_decode_flush</c></summary>
    public void Reset()
    {
        frameType = substreamId = superframeSize = frameSize = sampleRate = numBlocks = 0;
        bitstreamId = channelMode = channelMap = 0;
        lfeOn = eac3 = false;
        snrOffsetStrategy = 0;
        blockSwitchSyntax = ditherFlagSyntax = bitAllocationSyntax = fastGainSyntax = false;
        dbaSyntax = skipSyntax = phaseFlagsInUse = firstCplLeak = false;
        numCplBands = numRematrixingBands = 0;
        fbwChannels = channels = lfeCh = outputMode = prevOutputMode = outChannels = 0;
        downmixed = false;
        bitAlloc = default;
        b1 = b2 = b4 = 0;

        Array.Clear(cplInUse);
        Array.Clear(cplStrategyExists);
        Array.Clear(channelInCpl);
        Array.Clear(phaseFlags);
        Array.Clear(cplBandStruct);
        Array.Clear(cplBandSizes);
        Array.Clear(firstCplCoords);
        Array.Clear(dynamicRange);
        Array.Clear(startFreq);
        Array.Clear(endFreq);
        Array.Clear(rematrixingFlags);
        Array.Clear(numExpGroups);
        Array.Clear(expStrategy);
        Array.Clear(snrOffset);
        Array.Clear(fastGain);
        Array.Clear(dbaMode);
        Array.Clear(dbaSegments);
        Array.Clear(ditherFlag);
        Array.Clear(blockSwitch);
        Array.Clear(pcm);
        Array.Clear(inputBuffer);
        ClearAll(cplCoords);
        ClearAll(dexps);
        ClearAll(bap);
        ClearAll(psd);
        ClearAll(bandPsd);
        ClearAll(mask);
        ClearAll(dbaOffsets);
        ClearAll(dbaLengths);
        ClearAll(dbaValues);
        ClearAll(fixedCoeffs);
        ClearAll(transformCoeffs);
        ClearAll(delay);
        ResetEac3();

        dither.Init(0);
    }

    /// <summary>
    /// Decodes one frame: a sync frame, with the dependent E-AC-3 frames that belong to it.
    /// </summary>
    /// <param name="frameData">The frame, starting at its sync word or a few bytes before.</param>
    /// <param name="output">
    /// Receives the samples, interleaved. <see cref="SamplesPerFrame"/> times
    /// <see cref="MaxChannels"/> is always enough.
    /// </param>
    /// <param name="samplesDecoded">Samples for each channel, or 0.</param>
    /// <returns>False if no sound came out; <see cref="LastError"/> says why.</returns>
    public bool DecodeFrame(ReadOnlySpan<byte> frameData, Span<float> output, out int samplesDecoded)
    {
        DecodePacket(frameData, output, out samplesDecoded);
        return samplesDecoded > 0;
    }

    /// <summary>
    /// <c>ac3_decode_frame</c>. Returns how many bytes of the packet were used, below zero for an
    /// error; the caller comes back with the rest.
    /// </summary>
    internal int DecodePacket(ReadOnlySpan<byte> packet, Span<float> destination, out int samplesDecoded)
    {
        samplesDecoded = 0;
        superframeSize = 0;
        LastError = null;
        LastFrameWasConcealed = false;

        int start = Ac3HeaderParser.FindSyncWord(packet);
        if (start < 0)
            return Refuse("there is no AC-3 sync word in the packet");
        if (start > 10)
            return start;

        ReadOnlySpan<byte> data = packet[start..];
        int size = data.Length;
        int kept = Math.Min(size, FrameBufferSize);

        // Copied so that damaged input cannot be read past its end.
        if (size >= 2 && data[0] == 0x77 && data[1] == 0x0B)
        {
            for (int i = 0; i + 1 < kept; i += 2)
            {
                inputBuffer[i] = data[i + 1];
                inputBuffer[i + 1] = data[i];
            }
        }
        else
        {
            data[..kept].CopyTo(inputBuffer);
        }

        if (ConsistentNoiseGeneration)
            dither.InitFromData(inputBuffer.AsSpan(0, kept));

        // The C bounds the reader by the packet, which may be longer than the buffer it copied
        // into. Everything past 32 KB is then outside the buffer, so the buffer bounds it here.
        size = kept;

        int at = 0;
        bool gotIndependentFrame = false;
        int skip = 0;
        bool damaged;
        int offset;

        while (true)
        {
            var gb = new Ac3BitReader(inputBuffer.AsSpan(at), size);

            int err = ParseFrameHeader(ref gb);
            damaged = err != 0;

            switch (err)
            {
                case 0:
                    if (frameSize > size)
                    {
                        LastError = $"the frame is cut short: {size} of {frameSize} bytes";
                        damaged = true;
                    }
                    break;
                case Ac3HeaderParser.ErrorSync:
                    return Refuse("the frame does not start with a sync word");
                case Ac3HeaderParser.ErrorChannelMap:
                    return Refuse("the frame states an impossible channel map");
                case Ac3HeaderParser.ErrorBsid:
                    LastError = "the frame states an unknown bit stream id";
                    break;
                case Ac3HeaderParser.ErrorSampleRate:
                    LastError = "the frame states an unknown sample rate";
                    break;
                case Ac3HeaderParser.ErrorFrameSize:
                    LastError = "the frame states an impossible size";
                    break;
                case Ac3HeaderParser.ErrorFrameType:
                    if (substreamId != 0)
                        return size; // Another program of the same stream; the first is decoded.
                    LastError = "the frame states an unknown type";
                    break;
                default:
                    return Refuse(LastError ?? "the frame header could not be read");
            }

            if (frameType == Ac3HeaderParser.FrameTypeDependent && !gotIndependentFrame)
            {
                LastError = "a dependent frame came without the frame it belongs to";
                return Math.Min(packet.Length, frameSize);
            }

            if (!damaged || (channels != 0 && outChannels != channels))
            {
                outChannels = channels;
                outputMode = channelMode | (lfeOn ? OutputLfeOn : 0);
            }
            else if (channels == 0)
            {
                return Refuse(LastError ?? "no channel mode is known yet");
            }

            ChannelMask = Layout(outputMode);

            // Decode the audio blocks. outPtr[position] is where the channel for that position of
            // the output goes; the map takes AC-3's channel order to it.
            ReadOnlySpan<byte> map = MapFor(outputMode & ~OutputLfeOn, lfeOn);
            offset = frameType == Ac3HeaderParser.FrameTypeDependent ? CodedChannels : 0;

            for (int ch = 0; ch < CodedChannels; ch++)
                output[ch] = outPtr[ch] = (ch + offset) * BlockSize;
            for (int ch = 0; ch < channels && ch < outChannels; ch++)
                outPtr[map[ch]] = OutputBuffer + (ch + offset) * SamplesPerFrame;

            for (int blk = 0; blk < numBlocks; blk++)
            {
                if (!damaged && !DecodeAudioBlock(ref gb, blk, offset))
                    damaged = true;

                if (damaged)
                    for (int ch = 0; ch < outChannels; ch++)
                        pcm.AsSpan(output[ch], BlockSize).CopyTo(pcm.AsSpan(
                            OutputBuffer + (ch + offset) * SamplesPerFrame + BlockSize * blk));

                for (int ch = 0; ch < outChannels; ch++)
                    output[ch] = outPtr[map[ch]];
                for (int ch = 0; ch < outChannels; ch++)
                    if (ch == 0 || map[ch] != 0)
                        outPtr[map[ch]] += BlockSize;
            }

            // Keep the last block for concealment in the next frame.
            for (int ch = 0; ch < outChannels; ch++)
                pcm.AsSpan(output[ch], BlockSize).CopyTo(pcm.AsSpan((ch + offset) * BlockSize));

            if (size <= frameSize)
                break;

            if (size - frameSize <= 16)
            {
                skip = size - frameSize;
                break;
            }

            var next = new Ac3BitReader(inputBuffer.AsSpan(at + frameSize), size - frameSize);
            if (Ac3HeaderParser.Parse(ref next, out Ac3HeaderInfo hdr) != 0)
                return Refuse("what follows the frame in its packet is not an AC-3 frame");

            if (hdr.FrameType != Ac3HeaderParser.FrameTypeDependent
                || hdr.NumBlocks != numBlocks || hdr.SampleRate != sampleRate)
                break;

            at += frameSize;
            size -= frameSize;
            prevOutputMode = outputMode;
            gotIndependentFrame = true;
        }

        LastFrameWasConcealed = damaged;
        // FFmpeg has the rate from its parser before the first frame is decoded, damaged or not.
        if (!damaged || SampleRate == 0)
            SampleRate = sampleRate;

        for (int ch = 0; ch < MaxChannels; ch++)
            extendedChannelMap[ch] = ch;

        if (frameType == Ac3HeaderParser.FrameTypeDependent && !ExtendLayout(offset))
            return Refuse("the dependent frame states an impossible channel map");

        ChannelCount = BitOperations.PopCount(ChannelMask);
        samplesDecoded = numBlocks * BlockSize;
        MixLevels = channelMode > ModeStereo && (outputMode & ~OutputLfeOn) > ModeStereo ? StatedMixLevels() : null;

        for (int ch = 0; ch < ChannelCount; ch++)
        {
            ReadOnlySpan<float> from = pcm.AsSpan(
                OutputBuffer + extendedChannelMap[ch] * SamplesPerFrame, samplesDecoded);
            for (int i = 0, to = ch; i < from.Length; i++, to += ChannelCount)
                destination[to] = from[i];
        }

        // The C leaves out the bytes before the sync word, and then reports as many bytes at the
        // end of the packet as an error.
        return Math.Min(packet.Length, start + (superframeSize != 0 ? superframeSize : frameSize) + skip);
    }

    /// <summary>
    /// The end of <c>ac3_decode_frame</c>, and what af_aresample.c makes of it.
    /// </summary>
    private AudioMixLevels StatedMixLevels()
    {
        ReadOnlySpan<float> gain = Ac3HeaderParser.GainLevels;
        float lfe = header.LfeMixLevel < 0 ? 0 : Ac3HeaderParser.LfeGainLevels[header.LfeMixLevel];

        return header.PreferredDownmix is 1 or 3
            ? new AudioMixLevels(gain[header.CentreMixLevelLtRt], gain[header.SurroundMixLevelLtRt], lfe,
                header.PreferredDownmix == 1 ? SwrMatrixEncoding.Dolby : SwrMatrixEncoding.DolbyProLogicII)
            : new AudioMixLevels(gain[header.CentreMixLevel], gain[header.SurroundMixLevel], lfe, SwrMatrixEncoding.None);
    }

    private int Refuse(string why)
    {
        LastError = why;
        return -1;
    }

    private static ulong Layout(int mode) =>
        ChannelLayouts[mode & ~OutputLfeOn] | ((mode & OutputLfeOn) != 0 ? 0x8UL : 0);

    private static ReadOnlySpan<byte> MapFor(int mode, bool lfe) =>
        DecChannelMap.Slice((mode * 2 + (lfe ? 1 : 0)) * 6, 6);

    /// <summary><c>parse_frame_header</c></summary>
    private int ParseFrameHeader(ref Ac3BitReader gb)
    {
        int err = Ac3HeaderParser.Parse(ref gb, out Ac3HeaderInfo hdr);
        if (err != 0)
            return err;

        header = hdr;
        bitAlloc.SampleRateCode = hdr.SampleRateCode;
        bitAlloc.SampleRateShift = hdr.SampleRateShift;
        bitstreamId = hdr.BitstreamId;
        channelMode = hdr.ChannelMode;
        lfeOn = hdr.LfeOn;
        sampleRate = hdr.SampleRate;
        channels = hdr.Channels;
        fbwChannels = channels - (lfeOn ? 1 : 0);
        lfeCh = fbwChannels + 1;
        frameSize = hdr.FrameSize;
        superframeSize += hdr.FrameSize;
        numBlocks = hdr.NumBlocks;
        frameType = hdr.FrameType;
        substreamId = hdr.SubstreamId;

        if (lfeOn)
        {
            startFreq[lfeCh] = 0;
            endFreq[lfeCh] = 7;
            numExpGroups[lfeCh] = 2;
            channelInCpl[lfeCh] = false;
        }

        eac3 = bitstreamId > 10;
        if (eac3)
            return ParseEac3Header(ref gb, in hdr);

        snrOffsetStrategy = 2;
        blockSwitchSyntax = true;
        ditherFlagSyntax = true;
        bitAllocationSyntax = true;
        fastGainSyntax = false;
        firstCplLeak = false;
        dbaSyntax = true;
        skipSyntax = true;
        Array.Clear(channelUsesAht);
        return 0;
    }

    private bool Broken(string what)
    {
        LastError = what;
        return false;
    }

    /// <summary><c>decode_audio_block</c>. False for a block that cannot be right.</summary>
    private bool DecodeAudioBlock(ref Ac3BitReader gb, int blk, int offset)
    {
        byte[] stages = bitAllocStages;
        Array.Clear(stages);

        bool differentTransforms = false;
        if (blockSwitchSyntax)
        {
            for (int ch = 1; ch <= fbwChannels; ch++)
            {
                blockSwitch[ch] = gb.Flag();
                if (ch > 1 && blockSwitch[ch] != blockSwitch[1])
                    differentTransforms = true;
            }
        }

        if (ditherFlagSyntax)
            for (int ch = 1; ch <= fbwChannels; ch++)
                ditherFlag[ch] = gb.Flag();

        // Dynamic range. In dual mono the first value is the second channel's slot.
        for (int i = channelMode == ModeDualMono ? 1 : 0; i >= 0; i--)
        {
            if (gb.Flag())
                dynamicRange[i] = DynamicRangeTable[gb.Get(8)];
            else if (blk == 0)
                dynamicRange[i] = 1.0f;
        }

        if (eac3 && (blk == 0 || gb.Flag()))
        {
            spxInUse = gb.Flag();
            if (spxInUse && !SpxStrategy(ref gb, blk))
                return false;
        }

        if (!eac3 || !spxInUse)
        {
            spxInUse = false;
            for (int ch = 1; ch <= fbwChannels; ch++)
            {
                channelUsesSpx[ch] = false;
                firstSpxCoords[ch] = true;
            }
        }

        if (spxInUse)
            SpxCoordinates(ref gb);

        if (eac3 ? cplStrategyExists[blk] : gb.Flag())
        {
            if (!CouplingStrategy(ref gb, blk, stages))
                return false;
        }
        else if (!eac3)
        {
            if (blk == 0)
                return Broken("the first block has no coupling strategy");
            cplInUse[blk] = cplInUse[blk - 1];
        }

        bool coupling = cplInUse[blk];
        int first = coupling ? CouplingChannel : 1;

        if (coupling && !CouplingCoordinates(ref gb, blk))
            return false;

        // Stereo rematrixing strategy and band structure.
        if (channelMode == ModeStereo)
        {
            if ((eac3 && blk == 0) || gb.Flag())
            {
                numRematrixingBands = 4;
                if (coupling && startFreq[CouplingChannel] <= 61)
                    numRematrixingBands -= 1 + (startFreq[CouplingChannel] == 37 ? 1 : 0);
                else if (spxInUse && spxSrcStartFreq <= 61)
                    numRematrixingBands--;
                for (int bnd = 0; bnd < numRematrixingBands; bnd++)
                    rematrixingFlags[bnd] = gb.Flag();
            }
            else if (blk == 0)
            {
                numRematrixingBands = 0;
            }
        }

        Span<int> strategy = expStrategy.AsSpan(blk * CodedChannels, CodedChannels);
        for (int ch = first; ch <= channels; ch++)
        {
            if (!eac3)
                strategy[ch] = gb.Get(ch == lfeCh && lfeOn ? 1 : 2);
            if (strategy[ch] != ExpReuse)
                stages[ch] = 3;
        }

        for (int ch = 1; ch <= fbwChannels; ch++)
        {
            startFreq[ch] = 0;
            if (strategy[ch] == ExpReuse)
                continue;

            int previous = endFreq[ch];
            if (channelInCpl[ch])
            {
                endFreq[ch] = startFreq[CouplingChannel];
            }
            else if (channelUsesSpx[ch])
            {
                endFreq[ch] = spxSrcStartFreq;
            }
            else
            {
                int code = gb.Get(6);
                if (code > 60)
                    return Broken($"bandwidth code {code} is out of range");
                endFreq[ch] = code * 3 + 73;
            }

            int groupSize = 3 << (strategy[ch] - 1);
            numExpGroups[ch] = (endFreq[ch] + groupSize - 4) / groupSize;
            if (blk > 0 && endFreq[ch] != previous)
                stages.AsSpan().Fill(3);
        }

        if (coupling && strategy[CouplingChannel] != ExpReuse)
            numExpGroups[CouplingChannel] =
                (endFreq[CouplingChannel] - startFreq[CouplingChannel])
                / (3 << (strategy[CouplingChannel] - 1));

        for (int ch = first; ch <= channels; ch++)
        {
            if (strategy[ch] == ExpReuse)
                continue;

            int absolute = gb.Get(4) << (ch == CouplingChannel ? 1 : 0);
            dexps[ch][0] = absolute;
            if (!DecodeExponents(ref gb, strategy[ch], numExpGroups[ch], absolute,
                                 dexps[ch].AsSpan(startFreq[ch] + (ch != CouplingChannel ? 1 : 0))))
                return false;
            if (ch != CouplingChannel && !(lfeOn && ch == lfeCh))
                gb.Skip(2); // gainrng
        }

        if (!ReadBitAllocation(ref gb, blk, coupling, first, stages) || !AllocateBits(first, stages))
            return false;

        if (skipSyntax && gb.Flag())
            gb.Skip(8 * gb.Get(9));

        DecodeTransformCoeffs(ref gb, blk);

        if (channelMode == ModeStereo)
            DoRematrixing();

        for (int ch = 1; ch <= channels; ch++)
        {
            int program = channelMode == ModeDualMono && ch <= 2 ? 2 - ch : 0;
            float gain = dynamicRange[program] * (1.0f / 4194304.0f);
            int[] from = fixedCoeffs[ch];
            float[] to = transformCoeffs[ch];
            for (int i = 0; i < to.Length && i < from.Length; i++)
                to[i] = from[i] * gain;
        }

        if (spxInUse)
            ApplySpectralExtension();

        if (differentTransforms && downmixed)
        {
            downmixed = false;
            UpmixDelay();
        }

        DoImdct(offset);
        return true;
    }

    /// <summary>The part of <c>decode_audio_block</c> that reads the bit allocation side information.</summary>
    private bool ReadBitAllocation(ref Ac3BitReader gb, int blk, bool coupling, int first, byte[] stages)
    {
        if (bitAllocationSyntax)
        {
            if (gb.Flag())
            {
                bitAlloc.SlowDecay = Ac3Tables.SlowDecayTable[gb.Get(2)] >> bitAlloc.SampleRateShift;
                bitAlloc.FastDecay = Ac3Tables.FastDecayTable[gb.Get(2)] >> bitAlloc.SampleRateShift;
                bitAlloc.SlowGain = Ac3Tables.SlowGainTable[gb.Get(2)];
                bitAlloc.DbPerBit = Ac3Tables.DbPerBitTable[gb.Get(2)];
                bitAlloc.Floor = Ac3Tables.FloorTable[gb.Get(3)];
                for (int ch = first; ch <= channels; ch++)
                    AtLeast(stages, ch, 2);
            }
            else if (blk == 0)
            {
                return Broken("the first block has no bit allocation information");
            }
        }

        // Signal to noise ratio offsets and, in AC-3, fast gains.
        if (!eac3 || blk == 0)
        {
            if (snrOffsetStrategy != 0 && gb.Flag())
            {
                int snr = 0;
                int coarse = (gb.Get(6) - 15) << 4;
                for (int ch = first; ch <= channels; ch++)
                {
                    if (ch == first || snrOffsetStrategy == 2)
                        snr = (coarse + gb.Get(4)) << 2;
                    if (blk != 0 && snrOffset[ch] != snr)
                        AtLeast(stages, ch, 1);
                    snrOffset[ch] = snr;

                    if (!eac3)
                        ReadFastGain(ref gb, blk, ch, stages);
                }
            }
            else if (!eac3 && blk == 0)
            {
                return Broken("the first block has no signal to noise ratio offsets");
            }
        }

        if (fastGainSyntax && gb.Flag())
        {
            for (int ch = first; ch <= channels; ch++)
                ReadFastGain(ref gb, blk, ch, stages);
        }
        else if (eac3 && blk == 0)
        {
            for (int ch = first; ch <= channels; ch++)
                fastGain[ch] = Ac3Tables.FastGainTable[4];
        }

        if (frameType == Ac3HeaderParser.FrameTypeIndependent && gb.Flag())
            gb.Skip(10); // converter signal to noise ratio offset

        if (coupling)
        {
            if (firstCplLeak || gb.Flag())
            {
                int fast = gb.Get(3);
                int slow = gb.Get(3);
                if (blk != 0 && (fast != bitAlloc.CouplingFastLeak || slow != bitAlloc.CouplingSlowLeak))
                    AtLeast(stages, CouplingChannel, 2);
                bitAlloc.CouplingFastLeak = fast;
                bitAlloc.CouplingSlowLeak = slow;
            }
            else if (!eac3 && blk == 0)
            {
                return Broken("the first block has no coupling leak information");
            }

            firstCplLeak = false;
        }

        if (dbaSyntax && gb.Flag())
        {
            for (int ch = first; ch <= fbwChannels; ch++)
            {
                dbaMode[ch] = gb.Get(2);
                if (dbaMode[ch] == DbaReserved)
                    return Broken("the delta bit allocation strategy is the reserved one");
                AtLeast(stages, ch, 2);
            }

            for (int ch = first; ch <= fbwChannels; ch++)
            {
                if (dbaMode[ch] != DbaNew)
                    continue;

                dbaSegments[ch] = gb.Get(3) + 1;
                for (int seg = 0; seg < dbaSegments[ch]; seg++)
                {
                    dbaOffsets[ch][seg] = (byte)gb.Get(5);
                    dbaLengths[ch][seg] = (byte)gb.Get(4);
                    dbaValues[ch][seg] = (byte)gb.Get(3);
                }
            }
        }
        else if (blk == 0)
        {
            for (int ch = 0; ch <= channels; ch++)
                dbaMode[ch] = DbaNone;
        }

        return true;
    }

    private void ReadFastGain(ref Ac3BitReader gb, int blk, int ch, byte[] stages)
    {
        int previous = fastGain[ch];
        fastGain[ch] = Ac3Tables.FastGainTable[gb.Get(3)];
        if (blk != 0 && previous != fastGain[ch])
            AtLeast(stages, ch, 2);
    }

    private static void AtLeast(byte[] stages, int ch, byte stage)
    {
        if (stages[ch] < stage)
            stages[ch] = stage;
    }

    /// <summary>The part of <c>decode_audio_block</c> that turns exponents into bit counts.</summary>
    private bool AllocateBits(int first, byte[] stages)
    {
        for (int ch = first; ch <= channels; ch++)
        {
            int start = startFreq[ch], end = endFreq[ch];

            if (stages[ch] > 2)
                Ac3BitAllocator.CalculatePsd(dexps[ch], start, end, psd[ch], bandPsd[ch]);

            if (stages[ch] > 1 && !Ac3BitAllocator.CalculateMask(
                    in bitAlloc, bandPsd[ch], start, end, fastGain[ch], lfeOn && ch == lfeCh,
                    dbaMode[ch], dbaSegments[ch], dbaOffsets[ch], dbaLengths[ch], dbaValues[ch],
                    mask[ch], excite))
                return Broken("the bit allocation is impossible");

            if (stages[ch] > 0)
                Ac3BitAllocator.CalculateBap(
                    mask[ch], psd[ch], start, end, snrOffset[ch], bitAlloc.Floor,
                    channelUsesAht[ch] ? Eac3Tables.HebapTable : Ac3Tables.BapTable, bap[ch]);
        }

        return true;
    }

    /// <summary><c>decode_exponents</c>, A/52 7.1.3.</summary>
    private bool DecodeExponents(ref Ac3BitReader gb, int strategy, int groups, int absolute, Span<int> to)
    {
        int[] grouped = groupedExponents;
        int count = 0;
        for (int grp = 0; grp < groups; grp++)
        {
            int acc = gb.Get(7);
            if (acc >= 125)
                return Broken($"exponent group {acc} is out of range");
            grouped[count++] = acc / 25;
            grouped[count++] = acc % 25 / 5;
            grouped[count++] = acc % 25 % 5;
        }

        int repeat = strategy + (strategy == 3 ? 1 : 0);
        int exponent = absolute;
        for (int i = 0, j = 0; i < count; i++)
        {
            exponent += grouped[i] - 2;
            if ((uint)exponent > 24)
                return Broken($"exponent {exponent} is out of range");
            for (int k = 0; k < repeat; k++)
                to[j++] = exponent;
        }

        return true;
    }

    /// <summary><c>coupling_strategy</c></summary>
    private bool CouplingStrategy(ref Ac3BitReader gb, int blk, byte[] stages)
    {
        stages.AsSpan().Fill(3);
        if (!eac3)
            cplInUse[blk] = gb.Flag();

        if (!cplInUse[blk])
        {
            for (int ch = 1; ch <= fbwChannels; ch++)
            {
                channelInCpl[ch] = false;
                firstCplCoords[ch] = true;
            }

            firstCplLeak = eac3;
            phaseFlagsInUse = false;
            return true;
        }

        if (channelMode < ModeStereo)
            return Broken("coupling is used with a single channel");

        if (eac3 && gb.Flag())
            return Broken("the frame uses enhanced coupling, which is not supported");

        if (eac3 && channelMode == ModeStereo)
        {
            channelInCpl[1] = true;
            channelInCpl[2] = true;
        }
        else
        {
            for (int ch = 1; ch <= fbwChannels; ch++)
                channelInCpl[ch] = gb.Flag();
        }

        if (channelMode == ModeStereo)
            phaseFlagsInUse = gb.Flag();

        int start = gb.Get(4);
        int end = spxInUse ? (spxSrcStartFreq - 37) / 12 : gb.Get(4) + 3;
        if (start >= end)
            return Broken($"the coupling range {start} to {end} is impossible");

        startFreq[CouplingChannel] = start * 12 + 37;
        endFreq[CouplingChannel] = end * 12 + 37;

        numCplBands = DecodeBandStructure(
            ref gb, blk, start, end, Eac3Tables.DefaultCplBandStruct, cplBandSizes, cplBandStruct);
        return true;
    }

    /// <summary>
    /// <c>decode_band_structure</c>, without the enhanced coupling its callers refuse. Returns
    /// the number of bands.
    /// </summary>
    private int DecodeBandStructure(
        ref Ac3BitReader gb, int blk, int startSubband, int endSubband,
        ReadOnlySpan<byte> defaults, Span<byte> bandSizes, Span<byte> structure)
    {
        int subbands = endSubband - startSubband;

        if (blk == 0)
            defaults.CopyTo(structure);

        structure = structure[(startSubband + 1)..];

        if (!eac3 || gb.Flag())
            for (int i = 0; i < subbands - 1; i++)
                structure[i] = (byte)gb.Get(1);

        int bands = subbands;
        int band = 0;
        bandSizes[0] = 12;
        for (int i = 1; i < subbands; i++)
        {
            if (structure[i - 1] != 0)
            {
                bands--;
                bandSizes[band] += 12;
            }
            else
            {
                bandSizes[++band] = 12;
            }
        }

        return bands;
    }

    /// <summary><c>coupling_coordinates</c></summary>
    private bool CouplingCoordinates(ref Ac3BitReader gb, int blk)
    {
        bool exist = false;

        for (int ch = 1; ch <= fbwChannels; ch++)
        {
            if (!channelInCpl[ch])
            {
                firstCplCoords[ch] = true;
            }
            else if ((eac3 && firstCplCoords[ch]) || gb.Flag())
            {
                firstCplCoords[ch] = false;
                exist = true;
                int master = 3 * gb.Get(2);
                for (int bnd = 0; bnd < numCplBands; bnd++)
                {
                    int exponent = gb.Get(4);
                    int mantissa = gb.Get(4);
                    int coordinate = exponent == 15 ? mantissa << 22 : (mantissa + 16) << 21;
                    cplCoords[ch][bnd] = coordinate >> (exponent + master);
                }
            }
            else if (blk == 0)
            {
                return Broken("the first block has no coupling coordinates");
            }
        }

        if (channelMode == ModeStereo && exist)
            for (int bnd = 0; bnd < numCplBands; bnd++)
                phaseFlags[bnd] = phaseFlagsInUse && gb.Flag();

        return true;
    }

    /// <summary><c>calc_transform_coeffs_cpl</c>, A/52 7.4.3.</summary>
    private void CalcTransformCoeffsCpl()
    {
        int[] shared = fixedCoeffs[CouplingChannel];
        int bin = startFreq[CouplingChannel];

        for (int band = 0; band < numCplBands; band++)
        {
            int bandStart = bin;
            int bandEnd = bin + cplBandSizes[band];
            for (int ch = 1; ch <= fbwChannels; ch++)
            {
                if (!channelInCpl[ch])
                    continue;

                int[] to = fixedCoeffs[ch];
                int coordinate = cplCoords[ch][band] << 5;
                for (bin = bandStart; bin < bandEnd; bin++)
                    to[bin] = (int)((long)(shared[bin] * 16) * coordinate >> 32);

                if (ch == 2 && phaseFlags[band])
                    for (bin = bandStart; bin < bandEnd; bin++)
                        to[bin] = -to[bin];
            }

            bin = bandEnd;
        }
    }

    /// <summary><c>ac3_decode_transform_coeffs_ch</c>, A/52 7.3.</summary>
    private void DecodeMantissas(ref Ac3BitReader gb, int ch)
    {
        int end = endFreq[ch];
        int[] baps = bap[ch];
        int[] exponents = dexps[ch];
        int[] coeffs = fixedCoeffs[ch];
        bool dithered = ch == CouplingChannel || ditherFlag[ch];

        for (int freq = startFreq[ch]; freq < end; freq++)
        {
            int mantissa;
            int code = baps[freq];
            switch (code)
            {
                case 0:
                    mantissa = dithered ? dither.NextDitherMantissa() : 0;
                    break;
                case 1:
                    if (b1 != 0)
                    {
                        mantissa = --b1 == 0 ? b1Mant0 : b1Mant1;
                    }
                    else
                    {
                        int at = gb.Get(5) * 3;
                        mantissa = Bap1Mantissas[at];
                        b1Mant1 = Bap1Mantissas[at + 1];
                        b1Mant0 = Bap1Mantissas[at + 2];
                        b1 = 2;
                    }
                    break;
                case 2:
                    if (b2 != 0)
                    {
                        mantissa = --b2 == 0 ? b2Mant0 : b2Mant1;
                    }
                    else
                    {
                        int at = gb.Get(7) * 3;
                        mantissa = Bap2Mantissas[at];
                        b2Mant1 = Bap2Mantissas[at + 1];
                        b2Mant0 = Bap2Mantissas[at + 2];
                        b2 = 2;
                    }
                    break;
                case 3:
                    mantissa = Bap3Mantissas[gb.Get(3)];
                    break;
                case 4:
                    if (b4 != 0)
                    {
                        b4 = 0;
                        mantissa = b4Mant;
                    }
                    else
                    {
                        int at = gb.Get(7) * 2;
                        mantissa = Bap4Mantissas[at];
                        b4Mant = Bap4Mantissas[at + 1];
                        b4 = 1;
                    }
                    break;
                case 5:
                    mantissa = Bap5Mantissas[gb.Get(4)];
                    break;
                default:
                    int bits = QuantizationTab[Math.Min(code, 15)];
                    mantissa = gb.GetSigned(bits) << (24 - bits);
                    break;
            }

            coeffs[freq] = mantissa >> exponents[freq];
        }
    }

    /// <summary><c>decode_transform_coeffs_ch</c></summary>
    private void DecodeTransformCoeffsCh(ref Ac3BitReader gb, int blk, int ch)
    {
        if (!channelUsesAht[ch])
        {
            DecodeMantissas(ref gb, ch);
            return;
        }

        // The mantissas of every block are in the first one.
        if (blk == 0)
            DecodeTransformCoeffsAht(ref gb, ch);
        for (int bin = startFreq[ch]; bin < endFreq[ch]; bin++)
            fixedCoeffs[ch][bin] = preMantissa[ch][bin * MaxBlocks + blk] >> dexps[ch][bin];
    }

    /// <summary><c>decode_transform_coeffs</c></summary>
    private void DecodeTransformCoeffs(ref Ac3BitReader gb, int blk)
    {
        bool gotCoupling = false;
        b1 = b2 = b4 = 0;

        for (int ch = 1; ch <= channels; ch++)
        {
            DecodeTransformCoeffsCh(ref gb, blk, ch);

            // The coupling channel comes right after the first coupled one.
            int end = endFreq[ch];
            if (channelInCpl[ch])
            {
                if (!gotCoupling)
                {
                    DecodeTransformCoeffsCh(ref gb, blk, CouplingChannel);
                    CalcTransformCoeffsCpl();
                    gotCoupling = true;
                }

                end = endFreq[CouplingChannel];
            }

            fixedCoeffs[ch].AsSpan(end).Clear();
        }

        RemoveDithering();
    }

    /// <summary>
    /// <c>remove_dithering</c>: the noise in the coupling channel is not for a coupled channel
    /// that asked for none. A/52 7.3.4.
    /// </summary>
    private void RemoveDithering()
    {
        for (int ch = 1; ch <= fbwChannels; ch++)
        {
            if (ditherFlag[ch] || !channelInCpl[ch])
                continue;
            for (int i = startFreq[CouplingChannel]; i < endFreq[CouplingChannel]; i++)
                if (bap[CouplingChannel][i] == 0)
                    fixedCoeffs[ch][i] = 0;
        }
    }

    /// <summary><c>do_rematrixing</c>, A/52 7.5.4.</summary>
    private void DoRematrixing()
    {
        int end = Math.Min(endFreq[1], endFreq[2]);
        int[] left = fixedCoeffs[1], right = fixedCoeffs[2];

        for (int bnd = 0; bnd < numRematrixingBands; bnd++)
        {
            if (!rematrixingFlags[bnd])
                continue;
            int bandEnd = Math.Min(end, RematrixBands[bnd + 1]);
            for (int i = RematrixBands[bnd]; i < bandEnd; i++)
            {
                int was = left[i];
                left[i] += right[i];
                right[i] = was - right[i];
            }
        }
    }

    /// <summary><c>do_imdct</c>, A/52 7.9.4.</summary>
    private void DoImdct(int offset)
    {
        for (int ch = 1; ch <= channels; ch++)
        {
            float[] coeffs = transformCoeffs[ch];
            float[] tail = delay[ch - 1 + offset];
            Span<float> to = pcm.AsSpan(outPtr[ch - 1], BlockSize);

            if (blockSwitch[ch])
            {
                Span<float> half = tmpOutput.AsSpan(128, 128);
                for (int i = 0; i < 128; i++)
                    half[i] = coeffs[2 * i];
                tx128.Transform(tmpOutput.AsSpan(0, 128), half);
                VorbisMdct.VectorFmulWindow(to, tail, tmpOutput, Window, 128);

                for (int i = 0; i < 128; i++)
                    half[i] = coeffs[2 * i + 1];
                tx128.Transform(tail.AsSpan(0, 128), half);
            }
            else
            {
                tx256.Transform(tmpOutput, coeffs);
                VorbisMdct.VectorFmulWindow(to, tail, tmpOutput, Window, 128);
                tmpOutput.AsSpan(128, 128).CopyTo(tail);
            }
        }
    }

    /// <summary><c>ac3_upmix_delay</c></summary>
    private void UpmixDelay()
    {
        switch (channelMode)
        {
            case ModeDualMono:
            case ModeStereo:
                delay[0].AsSpan().CopyTo(delay[1]);
                break;
            case Mode2F2R:
                Array.Clear(delay[3]);
                Array.Clear(delay[2]);
                break;
            case Mode2F1R:
                Array.Clear(delay[2]);
                break;
            case Mode3F2R:
                Array.Clear(delay[4]);
                goto case Mode3F1R;
            case Mode3F1R:
                Array.Clear(delay[3]);
                goto case Mode3F;
            case Mode3F:
                delay[1].AsSpan().CopyTo(delay[2]);
                Array.Clear(delay[1]);
                break;
        }
    }

    private static float[] BuildDynamicRangeTable()
    {
        var table = new float[256];
        for (int i = 0; i < 256; i++)
        {
            int v = (i >> 5) - ((i >> 7) << 3) - 5;
            table[i] = MathF.ScaleB(1.0f, v) * ((i & 0x1F) | 0x20);
        }

        return table;
    }

    /// <summary>
    /// <c>ff_ac3_bap1/2/4_mantissas</c>: the group's values, most significant first. Codes past
    /// the last whole group still index the C's tables, so they are worked out the same way.
    /// </summary>
    private static int[] BuildGrouped(int codes, int levels, int values)
    {
        var table = new int[codes * values];
        for (int i = 0; i < codes; i++)
        {
            if (values == 3)
            {
                int square = levels * levels;
                table[i * 3] = Ac3Dequantizer.SymmetricDequant(i / square, levels);
                table[i * 3 + 1] = Ac3Dequantizer.SymmetricDequant(i % square / levels, levels);
                table[i * 3 + 2] = Ac3Dequantizer.SymmetricDequant(i % square % levels, levels);
            }
            else
            {
                table[i * 2] = Ac3Dequantizer.SymmetricDequant(i / levels, levels);
                table[i * 2 + 1] = Ac3Dequantizer.SymmetricDequant(i % levels, levels);
            }
        }

        return table;
    }

    /// <summary>The values for one mantissa, and a zero where the code is one past the last.</summary>
    private static int[] BuildSymmetric(int levels)
    {
        var table = new int[levels + 1];
        for (int i = 0; i < levels; i++)
            table[i] = Ac3Dequantizer.SymmetricDequant(i, levels);
        return table;
    }

    private static T[][] Jagged<T>(int rows, int columns)
    {
        var rowsOf = new T[rows][];
        for (int i = 0; i < rows; i++)
            rowsOf[i] = new T[columns];
        return rowsOf;
    }

    private static void ClearAll<T>(T[][] rows)
    {
        foreach (T[] row in rows)
            Array.Clear(row);
    }
}
