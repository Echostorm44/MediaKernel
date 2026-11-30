// MediaKernel - Direct Stream Digital (DSD) decoder.
//
// A translation of ffmpeg-master/libavcodec/dsd.c and dsddec.c, which are in turn based on
// Sebastian Gesemann's BSD-licensed dsd2pcm.
//
// DSD is one bit per sample at 2.8 MHz or higher, and "decoding" it is a 96-tap symmetric lowpass
// filter that also downsamples by eight - so the decoder is really one FIR applied through lookup
// tables, eight input samples at a time. Three details carry the whole result:
//
//   * THE ACCUMULATOR IS DOUBLE and only the store is float. Six table lookups per output sample,
//     summed in double precision, narrowed once. Accumulating in float instead is the mistake this
//     project has already made three times in one day elsewhere.
//
//   * THE FIFO BYTE AT (pos - CTABLES) IS BIT-REVERSED IN PLACE, on every sample. It is a
//     mutation of the history and not a read-time transform: a port that reverses on read agrees
//     with ffmpeg for the first six samples and then diverges, because the reversed byte is itself
//     read again later through the second half of the filter.
//
//   * THE FIFO STARTS AS A SILENCE PATTERN, not as zeros. 0x69 repeated - or 0x96, its bit
//     reversal, for least-significant-bit-first streams - is a tone far above the audible band
//     that this filter removes completely. Zeros are a DC offset, and the difference is an audible
//     click at the start of every stream.

using System;
using System.Runtime.CompilerServices;

namespace MediaKernel.Core.Codecs.Audio.Dsd;

/// <summary>
/// Direct Stream Digital, translated from <c>dsd.c</c> and <c>dsddec.c</c>.
/// </summary>
public sealed class DsdDec
{
    /// <summary>Number of FIR constants: the second half of a 96-tap symmetric filter.</summary>
    private const int Htaps = 48;

    /// <summary>Must be a power of two, and at least <c>Htaps * 2 / 8</c>.</summary>
    private const int FifoSize = 16;

    private const int FifoMask = FifoSize - 1;

    /// <summary>Number of "8 MACs" lookup tables.</summary>
    private const int CTables = (Htaps + 7) / 8;

    /// <summary>
    /// The repeating byte that decodes to silence through this filter.
    /// </summary>
    /// <remarks>
    /// 0x69 is 01101001. Repeated, it is a low-energy 352.8 kHz tone and a high-energy 1.0584 MHz
    /// one, both of which the lowpass removes entirely — so it is silence rather than merely
    /// quiet. It is what the FIFO is primed with, and zeros would not do: they are a constant
    /// input, which this filter passes as a DC offset.
    /// </remarks>
    private const byte Silence = 0x69;

    /// <summary>0x69 bit-reversed, for least-significant-bit-first streams.</summary>
    private const byte SilenceReversed = 0x96;

    /// <summary>
    /// The second half of the 96-tap symmetric lowpass, as <c>double</c>.
    /// </summary>
    /// <remarks>
    /// Applied to a 44100*64 Hz signal this is flat to 48 kHz with about 160 dB of stopband
    /// rejection, and downsampling by eight afterwards leaves the spectrum below 70 kHz
    /// practically alias-free. Kept at full written precision: these feed a double accumulator and
    /// narrowing them to float would move every output sample.
    /// </remarks>
    private static readonly double[] HtapsTable =
    [
         0.09950731974056658,    0.09562845727714668,    0.08819647126516944,
         0.07782552527068175,    0.06534876523171299,    0.05172629311427257,
         0.0379429484910187,     0.02490921351762261,    0.0133774746265897,
         0.003883043418804416,  -0.003284703416210726,  -0.008080250212687497,
        -0.01067241812471033,   -0.01139427235000863,   -0.0106813877974587,
        -0.009007905078766049,  -0.006828859761015335,  -0.004535184322001496,
        -0.002425035959059578,  -0.0006922187080790708,  0.0005700762133516592,
         0.001353838005269448,   0.001713709169690937,   0.001742046839472948,
         0.001545601648013235,   0.001226696225277855,   0.0008704322683580222,
         0.0005381636200535649,  0.000266446345425276,   7.002968738383528e-05,
        -5.279407053811266e-05, -0.0001140625650874684, -0.0001304796361231895,
        -0.0001189970287491285, -9.396247155265073e-05, -6.577634378272832e-05,
        -4.07492895872535e-05,  -2.17407957554587e-05,  -9.163058931391722e-06,
        -2.017460145032201e-06,  1.249721855219005e-06,  2.166655190537392e-06,
         1.930520892991082e-06,  1.319400334374195e-06,  7.410039764949091e-07,
         3.423230509967409e-07,  1.244182214744588e-07,  3.130441005359396e-08,
    ];

    /// <summary><c>ff_reverse</c>: every byte with its bits reversed.</summary>
    private static readonly byte[] Reverse = BuildReverseTable();

    private static readonly double[][] CTablesMsbf = BuildCoefficientTables(lsbFirst: false);
    private static readonly double[][] CTablesLsbf = BuildCoefficientTables(lsbFirst: true);

    private byte[][] fifo = [];
    private int[] positions = [];

    private int channels;
    private bool lsbFirst;
    private bool planar;
    private bool configured;

    /// <summary>Planar float output, one array per channel.</summary>
    public float[][] Output { get; private set; } = [];

    /// <summary>
    /// <c>decode_init</c>: one FIFO per channel, primed with silence.
    /// </summary>
    /// <remarks>
    /// The silence byte depends on the bit order, because the pattern has to read as 0x69 to the
    /// filter whichever way the bits arrive.
    /// </remarks>
    public bool Initialize(int channelCount, bool leastSignificantBitFirst, bool isPlanar)
    {
        if (channelCount is < 1 or > 8)
            return false;

        channels = channelCount;
        lsbFirst = leastSignificantBitFirst;
        planar = isPlanar;

        fifo = new byte[channels][];
        positions = new int[channels];

        byte silence = lsbFirst ? SilenceReversed : Silence;

        for (int ch = 0; ch < channels; ch++)
        {
            fifo[ch] = new byte[FifoSize];
            Array.Fill(fifo[ch], silence);
            positions[ch] = 0;
        }

        Output = new float[channels][];
        configured = true;
        return true;
    }

    /// <summary>
    /// Re-primes every channel's FIFO, as a fresh <c>decode_init</c> would.
    /// </summary>
    /// <remarks>
    /// The filter has 96 taps of memory, so a seek that does not reset it carries up to twelve
    /// bytes of the old position into the new one. Silence rather than zeros, for the same reason
    /// as at initialisation.
    /// </remarks>
    public void Flush()
    {
        if (!configured) return;

        byte silence = lsbFirst ? SilenceReversed : Silence;

        for (int ch = 0; ch < channels; ch++)
        {
            Array.Fill(fifo[ch], silence);
            positions[ch] = 0;
        }
    }

    /// <summary>
    /// <c>decode_frame</c>: one packet to planar float.
    /// </summary>
    /// <remarks>
    /// The sample count is the packet size divided by the channel count, which silently truncates
    /// a packet that is not a multiple of it — the C does the same, and a DSF's block alignment
    /// guarantees it in practice.
    /// </remarks>
    public int DecodeFrame(ReadOnlySpan<byte> packet)
    {
        if (!configured)
            throw new InvalidOperationException("DSD: DecodeFrame before Initialize.");

        if (packet.Length == 0)
            return 0;

        int samples = packet.Length / channels;

        if (samples == 0)
            return 0;

        for (int ch = 0; ch < channels; ch++)
        {
            if (Output[ch] is null || Output[ch].Length < samples)
                Output[ch] = new float[samples];
        }

        for (int ch = 0; ch < channels; ch++)
            DecodeChannel(packet, ch, samples);

        return samples;
    }

    /// <summary>
    /// <c>dsd_channel</c>: the stride for one channel's bytes.
    /// </summary>
    /// <remarks>
    /// Planar means each channel is a contiguous run, so the stride is 1 and the runs start
    /// <c>samples</c> apart. Interleaved means the stride is the channel count and the channels
    /// start one byte apart. ffmpeg runs these on separate threads; this port does them in
    /// sequence, because the per-channel state is independent and the project gates determinism.
    /// </remarks>
    private void DecodeChannel(ReadOnlySpan<byte> packet, int channel, int samples)
    {
        int sourceStart = planar ? channel * samples : channel;
        int sourceStride = planar ? 1 : channels;

        Translate(channel, samples, packet, sourceStart, sourceStride, Output[channel]);
    }

    /// <summary>
    /// Convert one channel's DSD bytes into floats, for a caller that unpacked the bytes itself.
    /// </summary>
    /// <remarks>
    /// The WavPack decoder needs this. DSD inside WavPack is entropy coded rather than stored,
    /// so by the time the bytes exist they are already one plane per channel and there is no
    /// packet to hand to <see cref="DecodeFrame"/> - but the filter that turns DSD into audio is
    /// the same 96-tap decimating lowpass, with the same per-channel FIFO that has to persist
    /// across blocks, so it would be wrong to have a second copy of it. FFmpeg shares it the
    /// same way, calling ff_dsd2pcm_translate directly from wavpack.c's dsd_channel.
    ///
    /// Stride one, because the caller owns a contiguous byte plane. FFmpeg passes stride FOUR
    /// here, since its WavPack unpack wrote each byte into the float buffer and converts in
    /// place; the stride is the only difference and the filter takes it as an argument in both.
    /// </remarks>
    public void TranslateChannel(int channel, int samples, ReadOnlySpan<byte> source,
                                 float[] destination) =>
        Translate(channel, samples, source, 0, 1, destination);

    /// <summary>
    /// <c>ff_dsd2pcm_translate</c>: the conversion itself.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A local copy of the FIFO, as the C takes, so the mutation below works on the copy and is
    /// written back once — which also keeps the hot loop off a field.
    /// </para>
    /// <para>
    /// <b>The in-place bit reversal is the step to preserve exactly.</b> On every sample the byte
    /// at <c>(pos - CTables) &amp; FifoMask</c> is replaced by its own bit reversal. It is not a
    /// read-time transform: that byte is read again by the second half of the filter on later
    /// samples, so reversing on read instead agrees for the first six outputs and then drifts.
    /// </para>
    /// </remarks>
    private void Translate(int channel, int samples, ReadOnlySpan<byte> source,
                           int sourceStart, int sourceStride, float[] destination)
    {
        double[][] tables = lsbFirst ? CTablesLsbf : CTablesMsbf;

        // IN PLACE, AND NOT BEHIND A stackalloc. The C copies s->buf into a local, mutates the
        // local and copies it back, which is a cache choice rather than a semantic one: nothing
        // else touches the FIFO while the loop runs, so working on the field array directly is
        // identical and saves both copies.
        //
        // It also keeps this method tierable. A method containing stackalloc never reaches Tier1
        // or Dynamic PGO, and this is the hottest method in the decoder - it runs the per-sample
        // loop, millions of iterations per file. The first draft had `stackalloc byte[16]` here
        // for a buffer that is copied once per call, which would have cost the whole loop its
        // optimisation for sixteen bytes. See the "one stackalloc blocks tiering" note, which was
        // written after this cost 22 H.264 methods and about 44% of decode time.
        byte[] buf = fifo[channel];

        int pos = positions[channel];
        int at = sourceStart;

        for (int n = 0; n < samples; n++)
        {
            buf[pos] = source[at];
            at += sourceStride;

            int p = (pos - CTables) & FifoMask;
            buf[p] = Reverse[buf[p]];

            double sum = 0.0;

            for (int i = 0; i < CTables; i++)
            {
                byte a = buf[(pos - i) & FifoMask];
                byte b = buf[(pos - (CTables * 2 - 1) + i) & FifoMask];
                sum += tables[i][a] + tables[i][b];
            }

            destination[n] = (float)sum;

            pos = (pos + 1) & FifoMask;
        }

        positions[channel] = pos;
    }

    /// <summary>
    /// <c>dsd_ctables_tableinit</c>: six tables of 256 doubles.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For each possible byte, each of its eight bits is a ±1 sign applied to one tap, and the
    /// eight products are accumulated into the table for that group of taps. So one lookup
    /// replaces eight multiply-accumulates, which is the whole reason this is a table.
    /// </para>
    /// <para>
    /// Two details that are easy to transcribe wrongly. The destination index is
    /// <c>CTables - 1 - t</c>, not <c>t</c> — the tables come out in reverse order. And the
    /// least-significant-bit-first table holds <i>the same values</i> indexed by the bit-reversed
    /// byte, which is why there is no separate filter for that bit order.
    /// </para>
    /// </remarks>
    private static double[][] BuildCoefficientTables(bool lsbFirst)
    {
        var tables = new double[CTables][];

        for (int t = 0; t < CTables; t++)
            tables[t] = new double[256];

        var accumulator = new double[CTables];
        byte[] reverse = Reverse;

        for (int e = 0; e < 256; e++)
        {
            Array.Clear(accumulator);

            for (int m = 0; m < 8; m++)
            {
                int sign = ((e >> (7 - m)) & 1) * 2 - 1;

                for (int t = 0; t < CTables; t++)
                    accumulator[t] += sign * HtapsTable[t * 8 + m];
            }

            for (int t = 0; t < CTables; t++)
            {
                int index = lsbFirst ? reverse[e] : e;
                tables[CTables - 1 - t][index] = accumulator[t];
            }
        }

        return tables;
    }

    /// <summary>
    /// <c>ff_reverse</c>, built rather than pasted: every byte with its bit order inverted.
    /// </summary>
    private static byte[] BuildReverseTable()
    {
        var table = new byte[256];

        for (int i = 0; i < 256; i++)
        {
            int value = 0;

            for (int bit = 0; bit < 8; bit++)
            {
                if ((i & (1 << bit)) != 0)
                    value |= 1 << (7 - bit);
            }

            table[i] = (byte)value;
        }

        return table;
    }

    /// <summary>
    /// Nothing to do: the CLR runs a static initialiser exactly once, which is what
    /// <c>ff_init_dsd_data</c>'s thread-once provides.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void EnsureTables() { }
}
