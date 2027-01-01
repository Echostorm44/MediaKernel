// libavcodec/eac3dec.c: what E-AC-3 adds to AC-3 - its audio frame syntax, the adaptive hybrid
// transform, spectral extension and the channels of a dependent frame.

using System;
using System.Numerics;

namespace MediaKernel.Core.Codecs.AC3;

public sealed partial class Ac3Decoder
{
    private const int MaxSpxBands = 17;

    // Spectral extension.
    private bool spxInUse;
    private readonly bool[] channelUsesSpx = new bool[CodedChannels];
    private readonly int[] spxAttenCode = new int[CodedChannels];
    private int spxSrcStartFreq, spxDstStartFreq, spxDstEndFreq, numSpxBands;
    private readonly byte[] spxBandStruct = new byte[MaxSpxBands];
    private readonly byte[] spxBandSizes = new byte[MaxSpxBands];
    private readonly bool[] firstSpxCoords = new bool[CodedChannels];
    private readonly float[][] spxNoiseBlend = Jagged<float>(CodedChannels, MaxSpxBands);
    private readonly float[][] spxSignalBlend = Jagged<float>(CodedChannels, MaxSpxBands);
    private readonly bool[] spxWrap = new bool[MaxSpxBands];
    private readonly int[] spxCopySizes = new int[MaxSpxBands * 2];
    private readonly float[] spxRms = new float[MaxSpxBands];

    // Adaptive hybrid transform.
    private readonly bool[] channelUsesAht = new bool[CodedChannels];
    private readonly int[][] preMantissa = Jagged<int>(CodedChannels, MaxCoefs * MaxBlocks);
    private readonly int[] gaqGain = new int[MaxCoefs + 2];

    private void ResetEac3()
    {
        spxInUse = false;
        spxSrcStartFreq = spxDstStartFreq = spxDstEndFreq = numSpxBands = 0;
        Array.Clear(channelUsesSpx);
        Array.Clear(spxAttenCode);
        Array.Clear(spxBandStruct);
        Array.Clear(spxBandSizes);
        Array.Clear(firstSpxCoords);
        Array.Clear(channelUsesAht);
        ClearAll(spxNoiseBlend);
        ClearAll(spxSignalBlend);
        ClearAll(preMantissa);
    }

    /// <summary>
    /// <c>ff_eac3_parse_header</c>: the audio frame syntax, from the end of the bit stream
    /// information to the first block.
    /// </summary>
    private int ParseEac3Header(ref Ac3BitReader gb, in Ac3HeaderInfo hdr)
    {
        if (bitAlloc.SampleRateCode == 3)
        {
            LastError = "the frame uses a reduced sample rate, which is not supported";
            return int.MinValue;
        }

        channelMap = hdr.ChannelMap;

        bool ac3ExponentStrategy = true, parseAht = false;
        if (numBlocks == 6)
        {
            ac3ExponentStrategy = gb.Flag();
            parseAht = gb.Flag();
        }

        snrOffsetStrategy = gb.Get(2);
        bool parseTransient = gb.Flag();

        blockSwitchSyntax = gb.Flag();
        if (!blockSwitchSyntax)
            Array.Clear(blockSwitch);

        ditherFlagSyntax = gb.Flag();
        if (!ditherFlagSyntax)
            for (int ch = 1; ch <= fbwChannels; ch++)
                ditherFlag[ch] = true;
        ditherFlag[CouplingChannel] = false;
        ditherFlag[lfeCh] = false;

        bitAllocationSyntax = gb.Flag();
        if (!bitAllocationSyntax)
        {
            bitAlloc.SlowDecay = Ac3Tables.SlowDecayTable[2];
            bitAlloc.FastDecay = Ac3Tables.FastDecayTable[1];
            bitAlloc.SlowGain = Ac3Tables.SlowGainTable[1];
            bitAlloc.DbPerBit = Ac3Tables.DbPerBitTable[2];
            bitAlloc.Floor = Ac3Tables.FloorTable[7];
        }

        fastGainSyntax = gb.Flag();
        dbaSyntax = gb.Flag();
        skipSyntax = gb.Flag();
        bool parseSpxAtten = gb.Flag();

        // Where the coupling strategy changes, and whether each block couples.
        int cplBlocks = 0;
        if (channelMode > ModeMono)
        {
            for (int blk = 0; blk < numBlocks; blk++)
            {
                cplStrategyExists[blk] = blk == 0 || gb.Flag();
                cplInUse[blk] = cplStrategyExists[blk] ? gb.Flag() : cplInUse[blk - 1];
                if (cplInUse[blk])
                    cplBlocks++;
            }
        }
        else
        {
            Array.Clear(cplInUse);
        }

        if (ac3ExponentStrategy)
        {
            for (int blk = 0; blk < numBlocks; blk++)
                for (int ch = cplInUse[blk] ? 0 : 1; ch <= fbwChannels; ch++)
                    expStrategy[blk * CodedChannels + ch] = gb.Get(2);
        }
        else
        {
            for (int ch = channelMode > ModeMono && cplBlocks != 0 ? 0 : 1; ch <= fbwChannels; ch++)
            {
                int row = gb.Get(5) * 6;
                for (int blk = 0; blk < 6; blk++)
                    expStrategy[blk * CodedChannels + ch] = Eac3Tables.FrameExponentStrategy[row + blk];
            }
        }

        if (lfeOn)
            for (int blk = 0; blk < numBlocks; blk++)
                expStrategy[blk * CodedChannels + lfeCh] = gb.Get(1);

        if (frameType == Ac3HeaderParser.FrameTypeIndependent && (numBlocks == 6 || gb.Flag()))
            gb.Skip(5 * fbwChannels); // converter exponent strategies

        // A channel can use the hybrid transform if every block reuses the first one's exponents,
        // and the coupling channel only if the strategy never changes either.
        if (parseAht)
        {
            channelUsesAht[CouplingChannel] = false;
            for (int ch = cplBlocks != 6 ? 1 : 0; ch <= channels; ch++)
            {
                bool can = true;
                for (int blk = 1; blk < 6 && can; blk++)
                    can = expStrategy[blk * CodedChannels + ch] == ExpReuse
                          && (ch != CouplingChannel || !cplStrategyExists[blk]);
                channelUsesAht[ch] = can && gb.Flag();
            }
        }
        else
        {
            Array.Clear(channelUsesAht);
        }

        if (snrOffsetStrategy == 0)
        {
            int coarse = (gb.Get(6) - 15) << 4;
            int snr = (coarse + gb.Get(4)) << 2;
            for (int ch = 0; ch <= channels; ch++)
                snrOffset[ch] = snr;
        }

        if (parseTransient)
            for (int ch = 1; ch <= fbwChannels; ch++)
                if (gb.Flag())
                    gb.Skip(18); // transient processing location and length

        for (int ch = 1; ch <= fbwChannels; ch++)
            spxAttenCode[ch] = parseSpxAtten && gb.Flag() ? gb.Get(5) : -1;

        if (numBlocks > 1 && gb.Flag())
            gb.Skip((numBlocks - 1) * (4 + BitOperations.Log2((uint)(frameSize - 2) | 1))); // block starts

        for (int ch = 1; ch <= fbwChannels; ch++)
        {
            firstSpxCoords[ch] = true;
            firstCplCoords[ch] = true;
        }

        firstCplLeak = true;
        return 0;
    }

    /// <summary><c>spx_strategy</c></summary>
    private bool SpxStrategy(ref Ac3BitReader gb, int blk)
    {
        if (channelMode == ModeMono)
            channelUsesSpx[1] = true;
        else
            for (int ch = 1; ch <= fbwChannels; ch++)
                channelUsesSpx[ch] = gb.Flag();

        int dstStart = gb.Get(2);
        int startSubband = gb.Get(3) + 2;
        if (startSubband > 7)
            startSubband += startSubband - 7;
        int endSubband = gb.Get(3) + 5;
        if (endSubband > 7)
            endSubband += endSubband - 7;

        dstStart = dstStart * 12 + 25;
        int srcStart = startSubband * 12 + 25;

        if (startSubband >= endSubband)
            return Broken($"the spectral extension range {startSubband} to {endSubband} is impossible");
        if (dstStart >= srcStart)
            return Broken($"the spectral extension copies from bin {dstStart} to {srcStart}");

        spxDstStartFreq = dstStart;
        spxSrcStartFreq = srcStart;
        spxDstEndFreq = endSubband * 12 + 25;

        numSpxBands = DecodeBandStructure(
            ref gb, blk, startSubband, endSubband, Eac3Tables.DefaultSpxBandStruct,
            spxBandSizes, spxBandStruct);
        return true;
    }

    /// <summary><c>spx_coordinates</c></summary>
    private void SpxCoordinates(ref Ac3BitReader gb)
    {
        for (int ch = 1; ch <= fbwChannels; ch++)
        {
            if (!channelUsesSpx[ch])
            {
                firstSpxCoords[ch] = true;
                continue;
            }

            if (!firstSpxCoords[ch] && !gb.Flag())
                continue;

            firstSpxCoords[ch] = false;
            float blend = gb.Get(5) * (1.0f / 32);
            int master = gb.Get(2) * 3;
            int bin = spxSrcStartFreq;

            for (int bnd = 0; bnd < numSpxBands; bnd++)
            {
                int size = spxBandSizes[bnd];
                float ratio = (float)(bin + (size >> 1)) / spxDstEndFreq - blend;
                ratio = Math.Clamp(ratio, 0.0f, 1.0f);
                float noise = MathF.Sqrt(3.0f * ratio); // sqrt(3) gives the noise unity variance
                float signal = MathF.Sqrt(1.0f - ratio);
                bin += size;

                int exponent = gb.Get(4);
                int mantissa = gb.Get(2);
                if (exponent == 15)
                    mantissa <<= 1;
                else
                    mantissa += 4;
                mantissa <<= 25 - exponent - master;

                float coordinate = mantissa * (1.0f / (1 << 23));
                spxNoiseBlend[ch][bnd] = noise * coordinate;
                spxSignalBlend[ch][bnd] = signal * coordinate;
            }
        }
    }

    /// <summary><c>ff_eac3_apply_spectral_extension</c></summary>
    private void ApplySpectralExtension()
    {
        // Where the copied region runs out and starts again. The notch filter goes there.
        Array.Clear(spxWrap);
        spxWrap[0] = true;
        int sections = 0;
        int bin = spxDstStartFreq;

        for (int bnd = 0; bnd < numSpxBands; bnd++)
        {
            int size = spxBandSizes[bnd];
            if (bin + size > spxSrcStartFreq)
            {
                spxCopySizes[sections++] = bin - spxDstStartFreq;
                bin = spxDstStartFreq;
                spxWrap[bnd] = true;
            }

            for (int i = 0, copied; i < size; i += copied)
            {
                if (bin == spxSrcStartFreq)
                {
                    spxCopySizes[sections++] = bin - spxDstStartFreq;
                    bin = spxDstStartFreq;
                }

                copied = Math.Min(size - i, spxSrcStartFreq - bin);
                bin += copied;
            }
        }

        spxCopySizes[sections++] = bin - spxDstStartFreq;

        for (int ch = 1; ch <= fbwChannels; ch++)
        {
            if (!channelUsesSpx[ch])
                continue;

            float[] coeffs = transformCoeffs[ch];

            bin = spxSrcStartFreq;
            for (int i = 0; i < sections; i++)
            {
                coeffs.AsSpan(spxDstStartFreq, spxCopySizes[i]).CopyTo(coeffs.AsSpan(bin));
                bin += spxCopySizes[i];
            }

            bin = spxSrcStartFreq;
            for (int bnd = 0; bnd < numSpxBands; bnd++)
            {
                int size = spxBandSizes[bnd];
                float sum = 0.0f;
                for (int i = 0; i < size; i++)
                {
                    float c = coeffs[bin++];
                    sum += c * c;
                }

                spxRms[bnd] = MathF.Sqrt(sum / size);
            }

            if (spxAttenCode[ch] >= 0)
            {
                ReadOnlySpan<float> attenuation = Eac3Tables.SpxAttenuation.Slice(spxAttenCode[ch] * 3, 3);
                bin = spxSrcStartFreq - 2;
                for (int bnd = 0; bnd < numSpxBands; bnd++)
                {
                    if (spxWrap[bnd])
                    {
                        coeffs[bin] *= attenuation[0];
                        coeffs[bin + 1] *= attenuation[1];
                        coeffs[bin + 2] *= attenuation[2];
                        coeffs[bin + 3] *= attenuation[1];
                        coeffs[bin + 4] *= attenuation[0];
                    }

                    bin += spxBandSizes[bnd];
                }
            }

            bin = spxSrcStartFreq;
            for (int bnd = 0; bnd < numSpxBands; bnd++)
            {
                float noiseScale = spxNoiseBlend[ch][bnd] * spxRms[bnd] * (1.0f / int.MinValue);
                float signalScale = spxSignalBlend[ch][bnd];
                for (int i = 0; i < spxBandSizes[bnd]; i++, bin++)
                {
                    float noise = noiseScale * (int)dither.Next();
                    coeffs[bin] *= signalScale;
                    coeffs[bin] += noise;
                }
            }
        }
    }

    /// <summary>
    /// <c>idct6</c>: the second transform of the hybrid, over the six blocks of one bin, in 24-bit
    /// fixed point.
    /// </summary>
    private static void Idct6(Span<int> m)
    {
        const long C0 = 10273905; // lrint(M_SQRT2 * cos(2 * M_PI / 12) * (1 << 23))
        const long C1 = 11863283; // lrint(M_SQRT2 * (1 << 23))
        const long C2 = 3070444;  // lrint(M_SQRT2 * cos(5 * M_PI / 12) * (1 << 23))

        int odd1 = m[1] - m[3] - m[5];

        int even2 = (int)(m[2] * C0 >> 23);
        int tmp = (int)(m[4] * C1 >> 23);
        int odd0 = (int)((m[1] + m[5]) * C2 >> 23);

        int even0 = m[0] + (tmp >> 1);
        int even1 = m[0] - tmp;

        tmp = even0;
        even0 = tmp + even2;
        even2 = tmp - even2;

        tmp = odd0;
        odd0 = tmp + m[1] + m[3];
        int odd2 = tmp + m[5] - m[3];

        m[0] = even0 + odd0;
        m[1] = even1 + odd1;
        m[2] = even2 + odd2;
        m[3] = even2 - odd2;
        m[4] = even1 - odd1;
        m[5] = even0 - odd0;
    }

    /// <summary><c>ff_eac3_decode_transform_coeffs_aht_ch</c></summary>
    private void DecodeTransformCoeffsAht(ref Ac3BitReader gb, int ch)
    {
        int start = startFreq[ch], end = endFreq[ch];
        int[] baps = bap[ch];

        // How the gain adaptive quantisation states its gains, and up to which pointer.
        int mode = gb.Get(2);
        int endBap = mode < 2 ? 12 : 17;

        int gs = 0;
        if (mode is 1 or 2)
        {
            for (int bin = start; bin < end; bin++)
                if (baps[bin] > 7 && baps[bin] < endBap)
                    gaqGain[gs++] = gb.Get(1) << (mode - 1);
        }
        else if (mode == 3)
        {
            // Three gains in five bits.
            int gc = 2;
            for (int bin = start; bin < end; bin++)
            {
                if (baps[bin] <= 7 || baps[bin] >= 17 || gc++ != 2)
                    continue;
                int group = Math.Min(gb.Get(5), 26);
                gaqGain[gs++] = group / 9;
                gaqGain[gs++] = group % 9 / 3;
                gaqGain[gs++] = group % 3;
                gc = 0;
            }
        }

        gs = 0;
        for (int bin = start; bin < end; bin++)
        {
            int hebap = baps[bin];
            int bits = Eac3Tables.BitsVsHebap[hebap];
            Span<int> mantissas = preMantissa[ch].AsSpan(bin * MaxBlocks, MaxBlocks);

            if (hebap == 0)
            {
                for (int blk = 0; blk < MaxBlocks; blk++)
                    mantissas[blk] = (int)(dither.Next() & 0x7FFFFF) - 0x400000;
            }
            else if (hebap < 8)
            {
                int row = (Eac3Tables.MantissaVqStart[hebap] + gb.Get(bits)) * 6;
                for (int blk = 0; blk < MaxBlocks; blk++)
                    mantissas[blk] = Eac3Tables.MantissaVq[row + blk] * 256;
            }
            else
            {
                int logGain = mode != 0 && hebap < endBap ? gaqGain[gs++] : 0;
                int gainBits = bits - logGain;

                for (int blk = 0; blk < MaxBlocks; blk++)
                {
                    int mant = gb.GetSigned(gainBits);
                    if (logGain != 0 && mant == -(1 << (gainBits - 1)))
                    {
                        // A large mantissa, remapped for asymmetric quantisation.
                        int largeBits = bits - (2 - logGain);
                        mant = gb.GetSigned(largeBits) << (23 - (largeBits - 1));
                        int at = (hebap - 8) * 2 + logGain - 1;
                        int b = mant >= 0 ? 1 << (23 - logGain) : Eac3Tables.GaqRemap24B[at] * 256;
                        mant += (int)(Eac3Tables.GaqRemap24A[at] * (long)mant >> 15) + b;
                    }
                    else
                    {
                        mant *= 1 << (24 - bits);
                        if (logGain == 0)
                            mant += (int)(Eac3Tables.GaqRemap1[hebap - 8] * (long)mant >> 15);
                    }

                    mantissas[blk] = mant;
                }
            }

            Idct6(mantissas);
        }
    }

    /// <summary>
    /// The end of <c>ac3_decode_frame</c> for a dependent frame: adds its channels to the layout
    /// of the frame before it, or puts them in the place of channels that frame already has.
    /// </summary>
    private bool ExtendLayout(int offset)
    {
        ReadOnlySpan<byte> map = MapFor(outputMode & ~OutputLfeOn, lfeOn);
        int available = Ac3HeaderParser.ChannelsTab[outputMode & ~OutputLfeOn] + (lfeOn ? 1 : 0);

        ulong layout = Layout(prevOutputMode);
        for (int ch = 0; ch < 16; ch++)
            if ((channelMap & 1 << (15 - ch)) != 0)
                layout |= Ac3HeaderParser.CustomChannelMap[ch];

        if (BitOperations.PopCount(layout) > MaxChannels)
            return false;

        ChannelMask = layout;

        int extend = 0;
        for (int ch = 0; ch < 16; ch++)
        {
            if ((channelMap & 1 << (15 - ch)) == 0)
                continue;

            for (ulong left = Ac3HeaderParser.CustomChannelMap[ch]; left != 0; left &= left - 1)
            {
                if (extend >= available)
                    break;
                ulong channel = left & (~left + 1);
                int index = BitOperations.PopCount(layout & (channel - 1));
                extendedChannelMap[index] = offset + map[extend++];
            }
        }

        return true;
    }
}
