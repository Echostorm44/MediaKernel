// Translated from ffmpeg-master/libavcodec/wavpack.c: init_ptable, DSDfilters,
// wv_unpack_dsd_high, wv_unpack_dsd_fast and wv_unpack_dsd_copy.
//
// WavPack can carry one-bit DSD instead of PCM samples, flagged by WV_DSD_DATA. None of the
// PCM entropy coder applies: the three modes here are a byte copy, a range coder over an
// adaptive histogram, and a range coder driven by a seven-tap noise-shaping filter. Which one
// a block uses is the second byte of its DSD sub-block, and the parser has already read it.
//
// All three write ONE BYTE PER SAMPLE and nothing else. Turning those bytes into audio is a
// separate stage - the same 96-tap decimating lowpass the .dsf decoder uses - and it is not in
// this file, because in FFmpeg it is not in these functions either.

using System;
using System.Buffers.Binary;

namespace MediaKernel.Core.Codecs.Audio.WavPack;

/// <summary>
/// The three DSD unpack paths, and the probability table the high mode adapts.
/// </summary>
/// <remarks>
/// <para>
/// DIVERGENCE, recorded as the porting rules require, and it is in the output buffer rather
/// than in any arithmetic. FFmpeg writes each DSD byte into the <b>float</b> output plane at a
/// stride of four (<c>dst_l += 4</c>) and then converts that same buffer in place, which saves
/// an allocation by aliasing one buffer as two types. Here the bytes go into a byte plane at
/// stride one and the filter reads from it and writes the float plane. The arithmetic is
/// identical - our DSD filter already takes a source stride, so it could do it FFmpeg's way -
/// but an aliased buffer is a trap in managed code and the byte plane is reused across frames,
/// so it costs no per-frame allocation either.
/// </para>
/// <para>
/// The CRC behaviour is FFmpeg's and is deliberate: a failing checksum is <b>not</b> an error
/// unless the caller asked for CRC checking. Without that request FFmpeg fills the output with
/// <c>0x69</c> and returns success, and 0x69 is not arbitrary - it is a byte whose bits
/// alternate closely enough to be near-silence once the DSD filter has run, where zeroes would
/// be full-scale negative. The .dsf work found that the hard way.
/// </para>
/// </remarks>
internal static class WavPackDsd
{
    // #define PTABLE_BITS 8, and the bins and mask that follow from it.
    private const int PtableBits = 8;
    private const int PtableBins = 1 << PtableBits;
    private const int PtableMask = PtableBins - 1;

    // The adaptation targets and rate. UP is not 0x01000000: the low bits matter, because the
    // table entry is read back as `*pp >> 16` and the shift makes the difference invisible
    // until it has accumulated.
    private const uint Up = 0x010000fe;
    private const uint Down = 0x00010000;
    private const int Decay = 8;

    private const int Precision = 20;
    private const int ValueOne = 1 << Precision;
    private const int PrecisionUse = 12;

    // The only rate_s the format defines. A block carrying anything else is refused rather
    // than decoded with a guess, which is what the C does.
    private const int RateS = 20;

    private const int MaxHistoryBits = 5;
    private const int MaxHistoryBins = 1 << MaxHistoryBits;

    // Per bin, for the value-lookup buffer: 2k - 512 - 256, and the comment in the C says so.
    private const int MaxBinBytes = 1280;

    /// <summary>
    /// <c>DSD_BYTE_READY</c>: whether the range coder's top byte has settled, so it can be
    /// shifted out and a fresh input byte shifted in.
    /// </summary>
    private static bool ByteReady(uint low, uint high) => ((low ^ high) & 0xff000000) == 0;

    /// <summary>
    /// <c>DSDfilters</c>: the seven-tap noise-shaping filter state for one channel, plus the
    /// byte being accumulated a bit at a time.
    /// </summary>
    /// <remarks>
    /// Fields in the C's declared order, before any of the algorithm, as the porting rules
    /// require. <c>Byte</c> is unsigned in the C and shifts left every bit, so it accumulates
    /// well past eight bits and only the low eight are ever read.
    /// </remarks>
    private struct DsdFilters
    {
        public int Value, Fltr0, Fltr1, Fltr2, Fltr3, Fltr4, Fltr5, Fltr6, Factor;
        public uint Byte;
    }

    /// <summary>
    /// Mutable state the high mode adapts across a block, and the fast mode's histogram.
    /// </summary>
    /// <remarks>
    /// One instance per decoder, reused across every block, because none of this is per-frame
    /// data and allocating it per frame would make a decoder allocate per frame. The high
    /// mode's <see cref="Ptable"/> is rebuilt from the block's own rate byte each time, and the
    /// fast mode's tables are overwritten from the block's own histogram, so nothing carries
    /// between blocks by accident.
    /// </remarks>
    internal sealed class State
    {
        public readonly int[] Ptable = new int[PtableBins];
        public readonly byte[] ValueLookupBuffer = new byte[MaxHistoryBins * MaxBinBytes];
        public readonly ushort[,] SummedProbabilities = new ushort[MaxHistoryBins, 256];
        public readonly byte[,] Probabilities = new byte[MaxHistoryBins, 256];

        /// <summary>
        /// Where each bin's run starts in <see cref="ValueLookupBuffer"/>, or -1 for a bin with
        /// no probability mass. The C holds a pointer per bin and leaves it stale for an empty
        /// bin; an index with an explicit -1 says the same thing and cannot be dereferenced.
        /// </summary>
        public readonly int[] ValueLookup = new int[MaxHistoryBins];
    }

    /// <summary>
    /// <c>init_ptable</c>: seeds the high mode's probability table from the block's rate.
    /// </summary>
    /// <remarks>
    /// The loops are decay steps, not iterations over data - <c>for (int c = (rate + 128) &gt;&gt; 8;
    /// c--;)</c> runs that many times and uses <c>c</c> for nothing - so the count is the whole
    /// meaning and it is driven by <c>rate</c>, which the second loop grows as it goes. The
    /// table is filled from both ends at once, and the far end is <c>0x100ffff - value</c>
    /// rather than a negation, which keeps both halves positive.
    /// </remarks>
    private static void InitPtable(int[] table, int rateI, int rateS)
    {
        int value = 0x808000, rate = rateI << 8;

        for (int c = (rate + 128) >> 8; c-- > 0;)
            value += ((int)Down - value) >> Decay;

        for (int i = 0; i < PtableBins / 2; i++)
        {
            table[i] = value;
            table[PtableBins - 1 - i] = 0x100ffff - value;

            if (value > 0x010000)
            {
                rate += (rate * rateS + 128) >> 8;

                for (int c = (rate + 64) >> 7; c-- > 0;)
                    value += ((int)Down - value) >> Decay;
            }
        }
    }

    /// <summary>
    /// <c>wv_unpack_dsd_copy</c>: the payload already holds one DSD byte per sample.
    /// </summary>
    internal static bool UnpackCopy(ReadOnlySpan<byte> payload, int samples, uint blockCrc,
                                    Span<byte> left, Span<byte> right, out string? refusal)
    {
        refusal = null;
        int wanted = samples * (right.IsEmpty ? 1 : 2);

        if (payload.Length != wanted)
        {
            refusal = $"DSD copy block holds {payload.Length} bytes for {samples} samples " +
                      $"of {(right.IsEmpty ? 1 : 2)} channel(s), which wants {wanted}";
            return false;
        }

        uint checksum = 0xFFFFFFFF;
        int at = 0;

        for (int i = 0; i < samples; i++)
        {
            byte b = payload[at++];
            left[i] = b;
            checksum += (checksum << 1) + b;

            if (!right.IsEmpty)
            {
                b = payload[at++];
                right[i] = b;
                checksum += (checksum << 1) + b;
            }
        }

        ApplyCrcPolicy(checksum, blockCrc, samples, left, right);
        return true;
    }

    /// <summary>
    /// <c>wv_unpack_dsd_fast</c>: a range coder over a histogram the block carries, indexed by
    /// the previous byte.
    /// </summary>
    /// <remarks>
    /// The histogram arrives either raw or run-length coded, chosen by a <c>max_probability</c>
    /// byte of 0xff or less. In the coded form a code ABOVE the maximum is a run of that many
    /// zeroes and a code of zero ends the stream early, which is why the decode then asserts
    /// that the output pointer reached the end - a truncated histogram would otherwise decode
    /// every sample against a table that is partly whatever the last block left behind.
    /// </remarks>
    internal static bool UnpackFast(ReadOnlySpan<byte> payload, int samples, uint blockCrc,
                                    State state, Span<byte> left, Span<byte> right,
                                    out string? refusal)
    {
        refusal = null;
        var reader = new ByteReader(payload);

        if (reader.Remaining == 0)
        {
            refusal = "DSD fast block is empty";
            return false;
        }

        int historyBits = reader.ReadByte();

        if (reader.Remaining == 0 || historyBits > MaxHistoryBits)
        {
            refusal = $"DSD fast block declares {historyBits} history bits, above " +
                      $"{MaxHistoryBits}, or carries nothing after them";
            return false;
        }

        int historyBins = 1 << historyBits;
        int maxProbability = reader.ReadByte();

        // The whole table is rewritten or refused, so a short histogram cannot leave the
        // previous block's numbers in the bins this one does not reach.
        Array.Clear(state.Probabilities);

        if (maxProbability < 0xff)
        {
            int written = 0;
            int end = 256 * historyBins;

            while (written < end && reader.Remaining > 0)
            {
                int code = reader.ReadByte();

                if (code > maxProbability)
                {
                    int zeroCount = code - maxProbability;

                    // Already cleared above, so a run of zeroes only has to advance.
                    while (written < end && zeroCount-- > 0)
                        written++;
                }
                else if (code != 0)
                {
                    state.Probabilities[written / 256, written % 256] = (byte)code;
                    written++;
                }
                else
                {
                    break;
                }
            }

            if (written < end || (reader.Remaining > 0 && reader.ReadByte() != 0))
            {
                refusal = "DSD fast block's run-length coded histogram does not fill its bins";
                return false;
            }
        }
        else if (reader.Remaining > 256 * historyBins)
        {
            for (int bin = 0; bin < historyBins; bin++)
                for (int i = 0; i < 256; i++)
                    state.Probabilities[bin, i] = reader.ReadByte();
        }
        else
        {
            refusal = "DSD fast block has no room for a raw histogram";
            return false;
        }

        // Running sums per bin, and a flattened list of byte values weighted by probability so
        // a range-coder index can be turned into a byte by one lookup.
        int totalSummedProbabilities = 0;
        int vlb = 0;

        for (int p = 0; p < historyBins; p++)
        {
            int sumValues = 0;

            for (int i = 0; i < 256; i++)
            {
                sumValues += state.Probabilities[p, i];
                state.SummedProbabilities[p, i] = (ushort)sumValues;
            }

            state.ValueLookup[p] = -1;

            if (sumValues != 0)
            {
                totalSummedProbabilities += sumValues;

                if (totalSummedProbabilities > historyBins * MaxBinBytes)
                {
                    refusal = "DSD fast block's histogram sums beyond the lookup buffer";
                    return false;
                }

                state.ValueLookup[p] = vlb;

                for (int i = 0; i < 256; i++)
                {
                    int c = state.Probabilities[p, i];

                    while (c-- > 0)
                        state.ValueLookupBuffer[vlb++] = (byte)i;
                }
            }
        }

        if (reader.Remaining < 4)
        {
            refusal = "DSD fast block has no room for the range coder's initial value";
            return false;
        }

        int chan = 0, p0 = 0, p1 = 0;
        uint low = 0, high = 0xffffffff;
        uint value = reader.ReadBe32();

        // ONE LOOP OVER BOTH CHANNELS, interleaved sample by sample, not one pass per channel:
        // the two channels share the range coder and the bin history alternates between them
        // through p0/p1, so splitting the loop would decode the second channel against the
        // first's state.
        int totalSamples = right.IsEmpty ? samples : samples * 2;
        int leftAt = 0, rightAt = 0;
        uint checksum = 0xFFFFFFFF;

        while (totalSamples-- > 0)
        {
            if (state.SummedProbabilities[p0, 255] == 0)
            {
                refusal = "DSD fast block reached a histogram bin with no probability mass";
                return false;
            }

            uint mult = (high - low) / state.SummedProbabilities[p0, 255];

            if (mult == 0)
            {
                // The range collapsed. The C REFILLS and carries on rather than failing, and
                // only refuses if the reset still leaves no room.
                if (reader.Remaining >= 4)
                    value = reader.ReadBe32();

                low = 0;
                high = 0xffffffff;
                mult = high / state.SummedProbabilities[p0, 255];

                if (mult == 0)
                {
                    refusal = "DSD fast block's range coder cannot make progress";
                    return false;
                }
            }

            uint index = (value - low) / mult;

            if (index >= state.SummedProbabilities[p0, 255])
            {
                refusal = "DSD fast block's range coder produced an out-of-range index";
                return false;
            }

            int lookup = state.ValueLookup[p0];
            uint code = state.ValueLookupBuffer[lookup + (int)index];

            if (code != 0)
                low += state.SummedProbabilities[p0, (int)code - 1] * mult;

            if (right.IsEmpty)
            {
                left[leftAt++] = (byte)code;
            }
            else if (chan != 0)
            {
                right[rightAt++] = (byte)code;
                chan = 0;
            }
            else
            {
                left[leftAt++] = (byte)code;
                chan = 1;
            }

            high = low + state.Probabilities[p0, (int)code] * mult - 1;
            checksum += (checksum << 1) + code;

            if (right.IsEmpty)
            {
                p0 = (int)code & (historyBins - 1);
            }
            else
            {
                p0 = p1;
                p1 = (int)code & (historyBins - 1);
            }

            while (ByteReady(low, high) && reader.Remaining > 0)
            {
                value = (value << 8) | reader.ReadByte();
                high = (high << 8) | 0xff;
                low <<= 8;
            }
        }

        ApplyCrcPolicy(checksum, blockCrc, samples, left, right);
        return true;
    }

    /// <summary>
    /// <c>wv_unpack_dsd_high</c>: a range coder whose probability comes from a seven-tap
    /// noise-shaping filter run per bit.
    /// </summary>
    /// <remarks>
    /// The C unrolls the two channels by hand into two near-identical blocks inside the bit
    /// loop, with <c>if (!stereo) continue;</c> between them. That shape is kept: the channels
    /// are not independent, because they take turns consuming from one range coder, so a loop
    /// over channels would have to carry the same interleaving anyway and the unrolled form is
    /// what can be read against the C.
    /// </remarks>
    internal static bool UnpackHigh(ReadOnlySpan<byte> payload, int samples, uint blockCrc,
                                    State state, Span<byte> left, Span<byte> right,
                                    out string? refusal)
    {
        refusal = null;
        var reader = new ByteReader(payload);
        bool stereo = !right.IsEmpty;

        if (reader.Remaining < (stereo ? 20 : 13))
        {
            refusal = $"DSD high block holds {reader.Remaining} bytes, below the " +
                      $"{(stereo ? 20 : 13)} its filter state needs";
            return false;
        }

        int rateI = reader.ReadByte();
        int rateS = reader.ReadByte();

        if (rateS != RateS)
        {
            refusal = $"DSD high block declares rate_s {rateS}, and the format defines only {RateS}";
            return false;
        }

        InitPtable(state.Ptable, rateI, rateS);

        var filters = new DsdFilters[2];

        for (int channel = 0; channel < (stereo ? 2 : 1); channel++)
        {
            ref DsdFilters f = ref filters[channel];

            f.Fltr1 = reader.ReadByte() << (Precision - 8);
            f.Fltr2 = reader.ReadByte() << (Precision - 8);
            f.Fltr3 = reader.ReadByte() << (Precision - 8);
            f.Fltr4 = reader.ReadByte() << (Precision - 8);
            f.Fltr5 = reader.ReadByte() << (Precision - 8);
            f.Fltr6 = 0;

            // TWO BYTES, LITTLE-ENDIAN, THEN SIGN-EXTENDED FROM 16 BITS - the C writes that as
            // `(int32_t)((uint32_t)factor << 16) >> 16` precisely because the factor is signed
            // and the shift pair is how it says so without relying on an implementation-defined
            // right shift of a negative. A port reading it as an unsigned 16-bit value decodes
            // every block whose filter leans negative into noise.
            int factor = reader.ReadByte() & 0xff;
            factor |= (reader.ReadByte() << 8) & 0xff00;
            f.Factor = (short)factor;
        }

        uint value = reader.ReadBe32();
        uint high = 0xffffffff;
        uint low = 0;

        int[] ptable = state.Ptable;
        uint checksum = 0xFFFFFFFF;

        for (int sample = 0; sample < samples; sample++)
        {
            int bitcount = 8;

            filters[0].Value = filters[0].Fltr1 - filters[0].Fltr5
                             + ((filters[0].Fltr6 * filters[0].Factor) >> 2);

            if (stereo)
                filters[1].Value = filters[1].Fltr1 - filters[1].Fltr5
                                 + ((filters[1].Fltr6 * filters[1].Factor) >> 2);

            while (bitcount-- > 0)
            {
                int pp = (filters[0].Value >> (Precision - PrecisionUse)) & PtableMask;
                uint split = low + ((high - low) >> 8) * ((uint)ptable[pp] >> 16);

                if (value <= split)
                {
                    high = split;
                    ptable[pp] += ((int)Up - ptable[pp]) >> Decay;
                    filters[0].Fltr0 = -1;
                }
                else
                {
                    low = split + 1;
                    ptable[pp] += ((int)Down - ptable[pp]) >> Decay;
                    filters[0].Fltr0 = 0;
                }

                if (ByteReady(low, high) && reader.Remaining == 0)
                {
                    refusal = "DSD high block ran out of bytes mid-symbol";
                    return false;
                }

                while (ByteReady(low, high) && reader.Remaining > 0)
                {
                    value = (value << 8) | reader.ReadByte();
                    high = (high << 8) | 0xff;
                    low <<= 8;
                }

                AdvanceFilter(ref filters[0]);

                if (!stereo)
                    continue;

                pp = (filters[1].Value >> (Precision - PrecisionUse)) & PtableMask;
                split = low + ((high - low) >> 8) * ((uint)ptable[pp] >> 16);

                if (value <= split)
                {
                    high = split;
                    ptable[pp] += ((int)Up - ptable[pp]) >> Decay;
                    filters[1].Fltr0 = -1;
                }
                else
                {
                    low = split + 1;
                    ptable[pp] += ((int)Down - ptable[pp]) >> Decay;
                    filters[1].Fltr0 = 0;
                }

                if (ByteReady(low, high) && reader.Remaining == 0)
                {
                    refusal = "DSD high block ran out of bytes mid-symbol";
                    return false;
                }

                while (ByteReady(low, high) && reader.Remaining > 0)
                {
                    value = (value << 8) | reader.ReadByte();
                    high = (high << 8) | 0xff;
                    low <<= 8;
                }

                AdvanceFilter(ref filters[1]);
            }

            byte b = (byte)(filters[0].Byte & 0xff);
            left[sample] = b;
            checksum += (checksum << 1) + b;
            filters[0].Factor -= (filters[0].Factor + 512) >> 10;

            if (stereo)
            {
                b = (byte)(filters[1].Byte & 0xff);
                right[sample] = b;
                checksum += (checksum << 1) + b;
                filters[1].Factor -= (filters[1].Factor + 512) >> 10;
            }
        }

        ApplyCrcPolicy(checksum, blockCrc, samples, left, right);
        return true;
    }

    /// <summary>
    /// The per-bit filter update shared by the two unrolled channel bodies in
    /// <see cref="UnpackHigh"/>.
    /// </summary>
    /// <remarks>
    /// Extracted because the C's two copies are identical apart from which element of
    /// <c>filters</c> they touch, and a second copy here would be a second place for a typo to
    /// hide. The arithmetic is unchanged and in the C's order.
    ///
    /// <c>Fltr0</c> is 0 or -1, so <c>Fltr0 &amp; ValueOne</c> is 0 or ValueOne and
    /// <c>Fltr0 &amp; 1</c> is the decoded bit. The <c>Factor</c> update is two sign tests
    /// combined with AND: <c>((Value ^ Fltr0) &gt;&gt; 31) | 1</c> is the direction, +1 or -1,
    /// and the second term is 0 or -1 depending on whether adding <c>Fltr6 * 16</c> would have
    /// changed the sign of <c>Value</c> - so the factor only moves when it is worth moving.
    /// Both halves rely on an ARITHMETIC right shift of a signed int, which is what C# does
    /// for <c>int</c> and is why none of these are <c>uint</c>.
    /// </remarks>
    private static void AdvanceFilter(ref DsdFilters f)
    {
        f.Value += f.Fltr6 * 8;
        f.Byte = (f.Byte << 1) | (uint)(f.Fltr0 & 1);
        f.Factor += (((f.Value ^ f.Fltr0) >> 31) | 1) &
                    ((f.Value ^ (f.Value - (f.Fltr6 * 16))) >> 31);
        f.Fltr1 += ((f.Fltr0 & ValueOne) - f.Fltr1) >> 6;
        f.Fltr2 += ((f.Fltr0 & ValueOne) - f.Fltr2) >> 4;
        f.Fltr3 += (f.Fltr2 - f.Fltr3) >> 4;
        f.Fltr4 += (f.Fltr3 - f.Fltr4) >> 4;
        f.Value = (f.Fltr4 - f.Fltr5) >> 4;
        f.Fltr5 += f.Value;
        f.Fltr6 += (f.Value - f.Fltr6) >> 3;
        f.Value = f.Fltr1 - f.Fltr5 + ((f.Fltr6 * f.Factor) >> 2);
    }

    /// <summary>
    /// <c>wv_check_crc</c> as the DSD paths use it: a mismatch fills the output with 0x69 and
    /// reports success.
    /// </summary>
    /// <remarks>
    /// Deliberately not a failure. FFmpeg only turns a DSD checksum mismatch into an error
    /// under <c>AV_EF_CRCCHECK</c>, which it does not set by default, so a damaged DSD block
    /// conceals rather than refuses - and concealing with 0x69 rather than 0 matters, because
    /// all-zero DSD is full-scale negative once the filter has run, not silence.
    /// </remarks>
    private static void ApplyCrcPolicy(uint checksum, uint blockCrc, int samples,
                                       Span<byte> left, Span<byte> right)
    {
        if (checksum == blockCrc)
            return;

        left[..samples].Fill(0x69);

        if (!right.IsEmpty)
            right[..samples].Fill(0x69);
    }

    /// <summary>
    /// <c>bytestream2</c> over a DSD payload: byte reads and one big-endian 32-bit read, with
    /// the remaining count the range coder tests constantly.
    /// </summary>
    /// <remarks>
    /// A reader rather than an index pair because the C's loops ask <c>get_bytes_left</c>
    /// between every symbol and reading past the end has to be impossible rather than merely
    /// unlikely. Past the end <c>bytestream2</c> returns zero and does not fault, and
    /// <see cref="ReadByte"/> matches that - the callers' <c>Remaining</c> tests are what stop
    /// them, exactly as in the C.
    /// </remarks>
    private ref struct ByteReader
    {
        private readonly ReadOnlySpan<byte> data;
        private int position;

        public ByteReader(ReadOnlySpan<byte> data)
        {
            this.data = data;
            position = 0;
        }

        public int Remaining => data.Length - position;

        public byte ReadByte() => position < data.Length ? data[position++] : (byte)0;

        public uint ReadBe32()
        {
            if (Remaining < 4)
            {
                uint v = 0;
                for (int i = 0; i < 4; i++)
                    v = (v << 8) | ReadByte();
                return v;
            }

            uint value = BinaryPrimitives.ReadUInt32BigEndian(data[position..]);
            position += 4;
            return value;
        }
    }
}
