// MediaKernel - Musepack SV7 decoder.
//
// A translation of ffmpeg-master/libavcodec/mpc7.c with the shared dequantise-and-synthesise step
// from libavcodec/mpc.c. Musepack came out of MPEG audio layer II and still ends in the same
// 32-band polyphase synthesis filterbank, in its FIXED-POINT form - MpaSynthFixed here.
//
// Four things carry the result and none of them is obvious from the shape of the code:
//
//   * THE BITSTREAM IS READ MSB-FIRST OVER A BYTE-SWAPPED COPY. ffmpeg byteswaps the packet in
//     32-bit words and then uses an ordinary big-endian bit reader, which together are an
//     LSB-first read. Doing either half alone decodes nothing at all.
//
//   * SCALE FACTORS ARE DELTA CODED ACROSS FRAMES, through oldDSCF. A frame decoded without that
//     history has every band scaled wrongly, so Flush is load-bearing rather than tidy - and
//     ffmpeg follows a flush by discarding 32 frames, because the filterbank needs them too.
//
//   * A RESOLUTION OF -1 MEANS NOISE, filled from ffmpeg's lagged Fibonacci generator seeded with
//     0xDEADBEEF. Bit-exactness therefore depends on that PRNG matching exactly; this reuses the
//     one already ported for AC-3 dither.
//
//   * THE DEQUANTISATION MULTIPLY IS FLOAT and the result is clipped into int32 range before the
//     fixed-point filterbank sees it. A double accumulator would be "more accurate" and wrong.

using System;
using System.Buffers.Binary;
using MediaKernel.Core.Codecs.AC3;
using MediaKernel.Core.Codecs.MP3;
using MediaKernel.Core.Codecs.MpegVideo;

namespace MediaKernel.Core.Codecs.Audio.Musepack;

/// <summary>
/// One subband's state for one frame, as <c>mpc.h</c>'s <c>Band</c>.
/// </summary>
internal struct MpcBand
{
    /// <summary>Mid-side flag for this band.</summary>
    public int Msf;

    /// <summary>Resolution per channel: -1 is noise, 0 is silent, 1 to 17 are coded.</summary>
    public int Res0, Res1;

    /// <summary>Which of the four scale-factor coding patterns this band uses.</summary>
    public int Scfi0, Scfi1;

    /// <summary>Three scale indexes per channel, one per twelve-sample third of the band.</summary>
    public int ScfIdx00, ScfIdx01, ScfIdx02;

    /// <inheritdoc cref="ScfIdx00"/>
    public int ScfIdx10, ScfIdx11, ScfIdx12;
}

/// <summary>
/// Musepack SV7, translated from <c>mpc7.c</c>.
/// </summary>
public sealed class Mpc7
{
    private const int Bands = 32;
    private const int SamplesPerBand = 36;

    /// <summary>Samples per frame per channel: 32 bands of 36.</summary>
    public const int FrameSize = Bands * SamplesPerBand;

    /// <summary>Channels. SV7 is always stereo, mid-side or not.</summary>
    public const int Channels = 2;

    private const int ScfiBits = 6;
    private const int DscfBits = 6;
    private const int HdrBits = 9;
    private const int QuantBits = 9;

    /// <summary>Frames discarded after a flush, as ffmpeg does.</summary>
    /// <remarks>
    /// The synthesis filterbank carries sixteen blocks of history and the scale factors are delta
    /// coded, so a frame decoded cold is not the frame decoded in sequence. ffmpeg sets
    /// <c>frames_to_skip = 32</c> and drops that many; matching it is what makes a decode after a
    /// seek agree.
    /// </remarks>
    private const int FramesToSkipAfterFlush = 32;

    // ── static VLC tables, built once ──
    private static readonly VLCElem[] ScfiVlc = BuildVlc(
        ScfiBits, MpcTables.ScfiSize, MpcTables.Scfi, symbolOffset: 0);

    private static readonly VLCElem[] DscfVlc = BuildVlc(
        DscfBits, MpcTables.DscfSize, MpcTables.Dscf, symbolOffset: -7);

    private static readonly VLCElem[] HdrVlc = BuildVlc(
        HdrBits, MpcTables.HdrSize, MpcTables.Hdr, symbolOffset: -5);

    private static readonly VLCElem[][][] QuantVlc = BuildQuantVlcs();

    // ── per-instance state ──
    private int interleavedStereo;      // IS
    private int midSideStereo;          // MSS
    private int maxBands;
    private int gapless;
    private int lastFrameLength;
    private int framesToSkip;
    private bool configured;

    private readonly int[,] oldDscf = new int[Channels, Bands];
    private readonly MpcBand[] bands = new MpcBand[Bands + 1];
    private readonly int[][] quantised = [new int[FrameSize], new int[FrameSize]];

    private readonly Ac3Lfg random = new(0xDEADBEEF);

    // Synthesis state, one set per channel.
    private readonly int[][] synthBuffer = [new int[512 * 2], new int[512 * 2]];
    private readonly int[] synthOffset = new int[Channels];

    // sb_samples[ch][time][band]
    private readonly int[][][] subbandSamples = BuildSubbandSamples();

    private byte[] swapped = [];


    /// <summary>Planar output, one array per channel, <see cref="FrameSize"/> samples each.</summary>
    public short[][] Output { get; } = [new short[FrameSize], new short[FrameSize]];

    private static int[][][] BuildSubbandSamples()
    {
        var result = new int[Channels][][];

        for (int ch = 0; ch < Channels; ch++)
        {
            result[ch] = new int[SamplesPerBand][];

            for (int t = 0; t < SamplesPerBand; t++)
                result[ch][t] = new int[Bands];
        }

        return result;
    }

    /// <summary>
    /// <c>VLC_INIT_STATIC_TABLE_FROM_LENGTHS</c> over one of the interleaved pair tables.
    /// </summary>
    /// <remarks>
    /// The tables are <c>(symbol, length)</c> pairs, so the length is at the odd index and the
    /// symbol at the even one - the C passes <c>&amp;table[1]</c> for lengths and
    /// <c>&amp;table[0]</c> for symbols with a stride of two, which is easy to read backwards.
    /// </remarks>
    private static VLCElem[] BuildVlc(int bits, int count, byte[] table, int symbolOffset) =>
        Vlc.InitFromLengths(
            bits, count,
            lengthOf: i => table[i * 2 + 1],
            symbolOf: i => table[i * 2],
            symbolOffset: symbolOffset);

    /// <summary>
    /// The quantiser VLCs: seven pairs, carved out of one pooled table.
    /// </summary>
    /// <remarks>
    /// Two tables per resolution, selected by a bit in the bitstream, and the pool is walked in
    /// order - so the offset advances by each table's size after it is built. The sizes summing to
    /// the pool's length is what the generator asserts, because nothing in the C states the pool
    /// length anywhere.
    /// </remarks>
    private static VLCElem[][][] BuildQuantVlcs()
    {
        var result = new VLCElem[MpcTables.QuantVlcTables][][];
        int at = 0;

        for (int i = 0; i < MpcTables.QuantVlcTables; i++)
        {
            result[i] = new VLCElem[2][];
            int size = MpcTables.QuantVlcSizes[i];

            for (int j = 0; j < 2; j++)
            {
                int start = at;

                result[i][j] = Vlc.InitFromLengths(
                    QuantBits, size,
                    lengthOf: k => MpcTables.QuantVlcs[(start + k) * 2 + 1],
                    symbolOf: k => MpcTables.QuantVlcs[(start + k) * 2],
                    symbolOffset: MpcTables.QuantVlcOff[i]);

                at += size;
            }
        }

        return result;
    }

    /// <summary>
    /// <c>mpc7_decode_init</c>: the sixteen bytes of extradata.
    /// </summary>
    /// <remarks>
    /// Byte-swapped in 32-bit words first and then read MSB-first, which together read it
    /// LSB-first. The 88 skipped bits in the middle are reserved; the fields that matter are the
    /// two stereo flags, the band count, and the length of the final frame.
    /// </remarks>
    public bool Initialize(ReadOnlySpan<byte> extradata)
    {
        if (extradata.Length < 16)
            return false;

        // InitGetBits8 takes a byte[], but the writes below MUST go through a Span: the range
        // operator slices a Span in place and COPIES an array, so writing to buf[x..] directly
        // would fill a temporary that is then discarded, leaving the extradata all zeroes - which
        // parses as maxbands 0 and mid-side off, and decodes the whole file as near-silence.
        byte[] buf = new byte[16];
        Span<byte> target = buf;

        for (int i = 0; i < 4; i++)
        {
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(extradata[(i * 4)..]);
            BinaryPrimitives.WriteUInt32BigEndian(target[(i * 4)..], word);
        }

        var reader = new GetBitContext();
        reader.InitGetBits8(buf, 0, 16);

        interleavedStereo = (int)reader.GetBits(1);
        midSideStereo = (int)reader.GetBits(1);
        maxBands = (int)reader.GetBits(6);

        if (maxBands >= Bands)
            return false;

        reader.SkipBits(88);

        gapless = (int)reader.GetBits(1);
        lastFrameLength = (int)reader.GetBits(11);

        Array.Clear(oldDscf);
        framesToSkip = 0;
        configured = true;
        return true;
    }

    /// <summary>
    /// <c>mpc7_decode_flush</c>: forget the delta-coded scale factors and discard 32 frames.
    /// </summary>
    public void Flush()
    {
        Array.Clear(oldDscf);
        framesToSkip = FramesToSkipAfterFlush;

        foreach (int[] buffer in synthBuffer)
            Array.Clear(buffer);

        Array.Clear(synthOffset);
    }

    /// <summary>
    /// <c>mpc7_decode_frame</c>: one packet to <see cref="FrameSize"/> planar samples.
    /// </summary>
    /// <remarks>
    /// Returns the sample count, which is <see cref="FrameSize"/> except for the last frame -
    /// the extradata states how much of it is real, and the rest is padding the encoder added to
    /// fill the block.
    /// </remarks>
    public int DecodeFrame(ReadOnlySpan<byte> packet, out bool emit)
    {
        emit = false;

        if (!configured)
            throw new InvalidOperationException("Musepack SV7: DecodeFrame before Initialize.");

        Array.Clear(bands, 0, maxBands + 1);

        int size = packet.Length & ~3;
        if (size <= 4)
            return 0;

        int skip = packet[0];
        bool lastFrame = packet[1] != 0;

        ReadOnlySpan<byte> payload = packet[4..size];
        int payloadSize = size - 4;

        if (swapped.Length < payloadSize)
            swapped = new byte[payloadSize];

        // Byteswap in 32-bit words, then read MSB-first.
        for (int i = 0; i + 4 <= payloadSize; i += 4)
        {
            swapped[i] = payload[i + 3];
            swapped[i + 1] = payload[i + 2];
            swapped[i + 2] = payload[i + 1];
            swapped[i + 3] = payload[i];
        }

        var gb = new GetBitContext();
        gb.InitGetBits8(swapped, 0, payloadSize);
        gb.SkipBits(skip);

        int mb = -1;

        // ── subband resolutions, delta coded against the previous band ──
        for (int i = 0; i <= maxBands; i++)
        {
            for (int ch = 0; ch < Channels; ch++)
            {
                int t = i != 0 ? gb.GetVlc2(HdrVlc, HdrBits, 1) : 4;

                int previous = i != 0 ? GetRes(bands[i - 1], ch) : 0;
                int res = t == 4 ? (int)gb.GetBits(4) : previous + t;

                if (res < -1 || res > 17)
                    return 0;

                SetRes(ref bands[i], ch, res);
            }

            if (GetRes(bands[i], 0) != 0 || GetRes(bands[i], 1) != 0)
            {
                mb = i;

                if (midSideStereo != 0)
                    bands[i].Msf = (int)gb.GetBits(1);
            }
        }

        // ── which scale-factor pattern each band uses ──
        for (int i = 0; i <= mb; i++)
        {
            for (int ch = 0; ch < Channels; ch++)
            {
                if (GetRes(bands[i], ch) != 0)
                    SetScfi(ref bands[i], ch, gb.GetVlc2(ScfiVlc, ScfiBits, 1));
            }
        }

        // ── the scale indexes themselves ──
        for (int i = 0; i <= mb; i++)
        {
            for (int ch = 0; ch < Channels; ch++)
            {
                if (GetRes(bands[i], ch) == 0)
                    continue;

                // The third index carries over from the previous frame, which is what makes the
                // coding delta rather than absolute.
                int idx2 = oldDscf[ch, i];
                int idx0 = GetScaleIdx(ref gb, idx2);
                int idx1;

                switch (GetScfi(bands[i], ch))
                {
                    case 0:
                        idx1 = GetScaleIdx(ref gb, idx0);
                        idx2 = GetScaleIdx(ref gb, idx1);
                        break;

                    case 1:
                        idx1 = GetScaleIdx(ref gb, idx0);
                        idx2 = idx1;
                        break;

                    case 2:
                        idx1 = idx0;
                        idx2 = GetScaleIdx(ref gb, idx1);
                        break;

                    default:
                        idx1 = idx0;
                        idx2 = idx0;
                        break;
                }

                SetScfIdx(ref bands[i], ch, idx0, idx1, idx2);
                oldDscf[ch, i] = idx2;
            }
        }

        // ── the quantised samples ──
        Array.Clear(quantised[0]);
        Array.Clear(quantised[1]);

        for (int i = 0, off = 0; i < Bands; i++, off += SamplesPerBand)
        {
            for (int ch = 0; ch < Channels; ch++)
                IdxToQuant(ref gb, GetRes(bands[i], ch), quantised[ch], off);
        }

        DequantizeAndSynth(mb);

        int produced = lastFrame && lastFrameLength > 0 ? lastFrameLength : FrameSize;

        // A flush is followed by discarded frames: the filterbank and the delta-coded scale
        // factors both need history, so the first frames after a seek are decoded and dropped.
        if (framesToSkip > 0)
        {
            framesToSkip--;
            emit = false;
            return produced;
        }

        emit = true;
        return produced;
    }

    /// <summary><c>get_scale_idx</c>: a delta, or an escape to an absolute six-bit value.</summary>
    private static int GetScaleIdx(ref GetBitContext gb, int reference)
    {
        int t = gb.GetVlc2(DscfVlc, DscfBits, 1);

        return t == 8 ? (int)gb.GetBits(6) : reference + t;
    }

    /// <summary>
    /// <c>idx_to_quant</c>: one band's thirty-six samples, by resolution.
    /// </summary>
    /// <remarks>
    /// Five different codings in one switch. Resolution -1 is noise from the PRNG; 1 and 2 are
    /// vector quantised, three or two samples per symbol, which is what the index tables unpack;
    /// 3 to 7 are one VLC symbol per sample; 8 to 17 are raw bits biased by half their range. A
    /// resolution of 0 or below -1 writes nothing and leaves the band silent.
    /// </remarks>
    private void IdxToQuant(ref GetBitContext gb, int idx, int[] destination, int offset)
    {
        int at = offset;

        switch (idx)
        {
            case -1:
                for (int i = 0; i < SamplesPerBand; i++)
                    destination[at++] = (int)(random.Next() & 0x3FC) - 510;
                break;

            case 1:
            {
                int table = (int)gb.GetBits(1);

                for (int i = 0; i < SamplesPerBand / 3; i++)
                {
                    int t = gb.GetVlc2(QuantVlc[0][table], QuantBits, 2);
                    destination[at++] = MpcTables.Idx30[t];
                    destination[at++] = MpcTables.Idx31[t];
                    destination[at++] = MpcTables.Idx32[t];
                }

                break;
            }

            case 2:
            {
                int table = (int)gb.GetBits(1);

                for (int i = 0; i < SamplesPerBand / 2; i++)
                {
                    int t = gb.GetVlc2(QuantVlc[1][table], QuantBits, 2);
                    destination[at++] = MpcTables.Idx50[t];
                    destination[at++] = MpcTables.Idx51[t];
                }

                break;
            }

            case 3:
            case 4:
            case 5:
            case 6:
            case 7:
            {
                int table = (int)gb.GetBits(1);

                for (int i = 0; i < SamplesPerBand; i++)
                    destination[at++] = gb.GetVlc2(QuantVlc[idx - 1][table], QuantBits, 2);

                break;
            }

            case >= 8 and <= 17:
            {
                int bias = (1 << (idx - 2)) - 1;

                for (int i = 0; i < SamplesPerBand; i++)
                    destination[at++] = (int)gb.GetBits(idx - 1) - bias;

                break;
            }

            default:
                // 0, and -2 to -17: nothing coded, band stays silent.
                break;
        }
    }

    /// <summary>
    /// <c>ff_mpc_dequantize_and_synth</c>: scale, undo mid-side, then the filterbank.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The multiply is float and the store is a clipped int32.</b> ffmpeg writes
    /// <c>av_clipf(mul * Q, INT32_MIN, INT32_MAX)</c>, so the product is computed in single
    /// precision and then saturated - using double would be "more accurate" and would not match.
    /// </para>
    /// <para>
    /// <see cref="MpcTables.CC"/> is indexed from -1, so the lookup is <c>CC[res + 1]</c>; and the
    /// scale index is <b>masked</b> to a byte rather than clamped, which is defined behaviour
    /// here.
    /// </para>
    /// </remarks>
    private void DequantizeAndSynth(int maxBand)
    {
        foreach (int[][] channel in subbandSamples)
        {
            foreach (int[] slot in channel)
                Array.Clear(slot);
        }

        for (int i = 0, off = 0; i <= maxBand; i++, off += SamplesPerBand)
        {
            for (int ch = 0; ch < Channels; ch++)
            {
                int res = GetRes(bands[i], ch);
                if (res == 0)
                    continue;

                (int idx0, int idx1, int idx2) = GetScfIdx(bands[i], ch);
                int[] q = quantised[ch];

                for (int third = 0; third < 3; third++)
                {
                    int scfIdx = third == 0 ? idx0 : third == 1 ? idx1 : idx2;
                    float mul = MpcTables.CC[res + 1] * MpcTables.SCF[scfIdx & 0xFF];

                    for (int j = third * 12; j < (third + 1) * 12; j++)
                    {
                        float value = mul * q[j + off];
                        subbandSamples[ch][j][i] =
                            (int)Math.Clamp(value, int.MinValue, int.MaxValue);
                    }
                }
            }

            if (bands[i].Msf == 0)
                continue;

            // Mid-side: the two channels hold sum and difference.
            for (int j = 0; j < SamplesPerBand; j++)
            {
                uint t1 = (uint)subbandSamples[0][j][i];
                uint t2 = (uint)subbandSamples[1][j][i];
                subbandSamples[0][j][i] = (int)(t1 + t2);
                subbandSamples[1][j][i] = (int)(t1 - t2);
            }
        }

        Synth();
    }

    /// <summary>
    /// <c>mpc_synth</c>: the filterbank over every subband of every channel.
    /// </summary>
    /// <remarks>
    /// <b>The dither state is a local in the C</b> — reset per frame, but carried across both
    /// channels <i>within</i> a frame, so channel 1 starts from whatever channel 0 left behind.
    /// That looks like an oversight rather than a design, and it has to be reproduced exactly:
    /// giving each channel its own state changes the low bit of a great many samples.
    /// </remarks>
    private void Synth()
    {
        int ditherState = 0;

        for (int ch = 0; ch < Channels; ch++)
        {
            for (int i = 0; i < SamplesPerBand; i++)
            {
                MpaSynthFixed.SynthFilter(
                    synthBuffer[ch], ref synthOffset[ch], MpaSynthFixed.Window,
                    ref ditherState, Output[ch].AsSpan(32 * i, 32), 1,
                    subbandSamples[ch][i]);
            }
        }
    }

    // ── the Band struct's per-channel fields, without an array in a hot struct ──

    private static int GetRes(in MpcBand band, int channel) => channel == 0 ? band.Res0 : band.Res1;

    private static void SetRes(ref MpcBand band, int channel, int value)
    {
        if (channel == 0) band.Res0 = value;
        else band.Res1 = value;
    }

    private static int GetScfi(in MpcBand band, int channel) =>
        channel == 0 ? band.Scfi0 : band.Scfi1;

    private static void SetScfi(ref MpcBand band, int channel, int value)
    {
        if (channel == 0) band.Scfi0 = value;
        else band.Scfi1 = value;
    }

    private static (int, int, int) GetScfIdx(in MpcBand band, int channel) =>
        channel == 0
            ? (band.ScfIdx00, band.ScfIdx01, band.ScfIdx02)
            : (band.ScfIdx10, band.ScfIdx11, band.ScfIdx12);

    private static void SetScfIdx(ref MpcBand band, int channel, int a, int b, int c)
    {
        if (channel == 0)
        {
            band.ScfIdx00 = a;
            band.ScfIdx01 = b;
            band.ScfIdx02 = c;
        }
        else
        {
            band.ScfIdx10 = a;
            band.ScfIdx11 = b;
            band.ScfIdx12 = c;
        }
    }
}
