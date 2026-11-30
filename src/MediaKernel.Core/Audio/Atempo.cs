// libavfilter/af_atempo.c: tempo scaling by WSOLA.
//
// Replaces the VLC-derived Audio/ScaleTempo.cs, whose own header named VLC's
// modules/audio_filter/scaletempo.c as its reference. There is no af_scaletempo.c in FFmpeg to
// gate against, and the VLC-derived version had never been compared with anything - so it was a
// time-stretcher nobody could say was right. This one is a translation of FFmpeg's filter and is
// held against `ffmpeg -af atempo` sample for sample.
//
// WSOLA shifts fragments along the INPUT stream rather than the output, which is why the ring
// buffer can be rewound: the alignment search moves the next fragment's input position by up to
// half a window in either direction, and the samples it then wants may already have gone past.
// The overlap region is therefore always the same size, so the Hann blend is a constant and is
// precomputed once.
//
// Structure, naming and order are FFmpeg's. The two macros the C instantiates per sample format -
// yae_init_xdat and yae_blend - become generics over a struct with static abstract members, which
// is this project's established form for a C macro family, and the state machine keeps its five
// states and its fall-through shape rather than being split into a method per state.

using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MediaKernel.Core.Dsp.Tx;

namespace MediaKernel.Core.Audio;

/// <summary>
/// The packed sample formats <c>atempo</c> accepts. Planar formats are absent for the reason
/// FFmpeg gives: a ring buffer of planar samples is too cumbersome to be worth it.
/// </summary>
public enum AtempoSampleFormat
{
    /// <summary><c>AV_SAMPLE_FMT_U8</c>.</summary>
    U8,
    /// <summary><c>AV_SAMPLE_FMT_S16</c>.</summary>
    S16,
    /// <summary><c>AV_SAMPLE_FMT_S32</c>.</summary>
    S32,
    /// <summary><c>AV_SAMPLE_FMT_FLT</c>.</summary>
    Float,
    /// <summary><c>AV_SAMPLE_FMT_DBL</c>.</summary>
    Double,
}

/// <summary>
/// Tempo scaling without pitch change: FFmpeg's <c>atempo</c> filter, a WSOLA time-stretcher.
/// </summary>
/// <remarks>
/// One instance filters one stream. Feed it packed samples with <see cref="Apply"/> until the
/// input is exhausted, then call <see cref="Flush"/> until it reports completion.
/// </remarks>
public sealed class Atempo
{
    /// <summary><c>YAE_ATEMPO_MIN</c>.</summary>
    public const double MinimumTempo = 0.5;

    /// <summary><c>YAE_ATEMPO_MAX</c>.</summary>
    public const double MaximumTempo = 100.0;

    /// <summary><c>FilterState</c>.</summary>
    private enum FilterState
    {
        LoadFragment,
        AdjustPosition,
        ReloadFragment,
        OutputOverlapAdd,
        FlushOutput,
    }

    /// <summary><c>AudioFragment</c>: a fragment of audio waveform.</summary>
    private sealed class AudioFragment
    {
        /// <summary>
        /// Index of the first sample of this fragment in the overall waveform, in the input
        /// stream's own sample positions - the C's <c>position[0]</c>.
        /// </summary>
        public long Position0;

        /// <summary>The same index in the output stream - the C's <c>position[1]</c>.</summary>
        public long Position1;

        /// <summary>Original packed multi-channel samples.</summary>
        public byte[] Data = [];

        /// <summary>Number of samples in this fragment.</summary>
        public int NSamples;

        /// <summary>
        /// The down-mixed mono fragment, and its rDFT - used for fast waveform alignment via
        /// correlation in the frequency domain.
        /// </summary>
        public float[] XdatIn = [];

        /// <summary>The transform of <see cref="XdatIn"/>.</summary>
        public float[] Xdat = [];
    }

    // Ring buffer of input samples, necessary because sometimes the input fragment position may
    // be adjusted backwards.
    private byte[] buffer = [];

    /// <summary>Ring-buffer maximum capacity, in samples.</summary>
    private int ring;

    // Ring-buffer house keeping.
    private int size;
    private int head;
    private int tail;

    // The input sample position corresponding to the ring buffer tail, and the output sample
    // position: the C's position[0] and position[1].
    private long position0;
    private long position1;

    private readonly AtempoSampleFormat format;
    private readonly int channels;

    /// <summary>
    /// Bytes from one sample to the next across every channel:
    /// <c>channels * bits-per-sample-per-channel / 8</c>.
    /// </summary>
    private readonly int stride;

    /// <summary>Fragment window size, a power-of-two integer.</summary>
    private int window;

    /// <summary>Hann window coefficients, for feathering the overlapping fragment region.</summary>
    private float[] hann = [];

    private double tempo = 1.0;

    // A snapshot of the previous fragment's input and output positions, captured when the tempo
    // scale factor was set most recently: the C's origin[0] and origin[1].
    private long origin0;
    private long origin1;

    private readonly AudioFragment[] frag = [new AudioFragment(), new AudioFragment()];

    /// <summary>Current fragment index.</summary>
    private ulong nfrag;

    private FilterState state;

    // For fast correlation calculation in the frequency domain.
    private TxRdft realToComplex = null!;
    private TxRdft complexToReal = null!;
    private float[] correlationIn = [];
    private float[] correlation = [];

    /// <summary>Bytes per sample across every channel; every buffer length must be a multiple.</summary>
    public int Stride => stride;

    /// <summary>The ring buffer's capacity in samples, which is three windows.</summary>
    public int RingSamples => ring;

    /// <summary>The fragment window, in samples.</summary>
    public int WindowSamples => window;

    /// <summary>
    /// How many fragments have been laid down, and how many of them the correlation search moved.
    /// </summary>
    /// <remarks>
    /// Diagnostics, not state: nothing in the filter reads them. They exist because a WSOLA
    /// alignment search that always returned the same offset would still produce plausible audio,
    /// so a gate has to be able to say the search actually fired rather than assume it. Counting
    /// how often a path runs is the only way to know a test covered it.
    /// </remarks>
    public long FragmentsLaid { get; private set; }

    /// <summary>Of those fragments, how many the correlation peak moved off its nominal position.</summary>
    public long AlignmentCorrections { get; private set; }

    /// <summary>
    /// The tempo scale factor: 2.0 plays twice as fast, 0.5 half as fast. Assigning it mid-stream
    /// is supported, as FFmpeg supports it as a runtime command, and takes effect from the next
    /// fragment.
    /// </summary>
    public double Tempo
    {
        get => tempo;
        set
        {
            if (!(value >= MinimumTempo && value <= MaximumTempo))
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    $"atempo: a tempo of {value} is outside FFmpeg's range of {MinimumTempo} to "
                  + $"{MaximumTempo}. Outside it the ring buffer cannot hold a fragment's worth "
                  + "of input and the filter would silently skip samples.");

            tempo = value;
            YaeUpdate();
        }
    }

    /// <summary>
    /// <c>config_props</c> plus <c>yae_reset</c>: prepare the filter for one stream.
    /// </summary>
    public static Atempo Create(AtempoSampleFormat format, int sampleRate, int channels,
                                double tempo = 1.0)
    {
        if (sampleRate < 24)
            throw new ArgumentOutOfRangeException(nameof(sampleRate),
                $"atempo: a sample rate of {sampleRate} gives a window of {sampleRate / 24} "
              + "samples, which has no transform. The window is sample_rate/24.");
        if (channels <= 0)
            throw new ArgumentOutOfRangeException(nameof(channels),
                $"atempo: {channels} channels is not a stream.");
        if (!(tempo >= MinimumTempo && tempo <= MaximumTempo))
            throw new ArgumentOutOfRangeException(nameof(tempo),
                $"atempo: a tempo of {tempo} is outside FFmpeg's range of {MinimumTempo} to "
              + $"{MaximumTempo}.");

        return new Atempo(format, sampleRate, channels, tempo);
    }

    private Atempo(AtempoSampleFormat format, int sampleRate, int channels, double tempo)
    {
        this.format = format;
        this.channels = channels;
        this.tempo = tempo;
        stride = BytesPerSample(format) * channels;

        YaeReset(sampleRate);
    }

    /// <summary><c>av_get_bytes_per_sample</c> for the five formats atempo accepts.</summary>
    private static int BytesPerSample(AtempoSampleFormat format) => format switch
    {
        AtempoSampleFormat.U8 => 1,
        AtempoSampleFormat.S16 => 2,
        AtempoSampleFormat.S32 => 4,
        AtempoSampleFormat.Float => 4,
        AtempoSampleFormat.Double => 8,
        _ => throw new ArgumentOutOfRangeException(nameof(format),
            $"atempo: sample format {format} is not one of the five packed formats the filter "
          + "declares. Unknown input must fail loudly rather than be treated as something else."),
    };

    private AudioFragment CurrentFragment => frag[(int)(nfrag % 2)];
    private AudioFragment PreviousFragment => frag[(int)((nfrag + 1) % 2)];

    /// <summary><c>yae_clear</c>: reset to the initial state, keeping the buffers.</summary>
    private void YaeClear()
    {
        size = 0;
        head = 0;
        tail = 0;

        nfrag = 0;
        state = FilterState.LoadFragment;

        position0 = 0;
        position1 = 0;

        origin0 = 0;
        origin1 = 0;

        frag[0].Position0 = 0;
        frag[0].Position1 = 0;
        frag[0].NSamples = 0;

        frag[1].Position0 = 0;
        frag[1].Position1 = 0;
        frag[1].NSamples = 0;

        // Shift left position of the 1st fragment by half a window so that no re-normalisation
        // would be required for the left half of the 1st fragment.
        frag[0].Position0 = -(long)(window / 2);
        frag[0].Position1 = -(long)(window / 2);
    }

    /// <summary>
    /// <c>yae_reset</c>: prepare the filter for audio of the given format, rate and channel count.
    /// </summary>
    private void YaeReset(int sampleRate)
    {
        // Pick a segment window size.
        window = sampleRate / 24;

        // Adjust window size to be a power-of-two integer.
        int nlevels = AvLog2(window);
        int pot = 1 << nlevels;
        if (pot > window)
            throw new InvalidOperationException(
                $"atempo: av_log2({window}) gave {nlevels}, whose power of two {pot} exceeds it. "
              + "This is the C's av_assert0 and it cannot fire; if it does, AvLog2 is wrong.");

        if (pot < window)
        {
            window = pot * 2;
            nlevels++;
        }

        for (int i = 0; i < 2; i++)
        {
            frag[i].Data = new byte[window * stride];
            frag[i].XdatIn = new float[2 * (window + 1)];
            frag[i].Xdat = new float[2 * (window + 1)];
        }

        // The rDFT contexts. The transform is twice the window, so the correlation it computes is
        // linear rather than circular: the second half of its input is the zero padding that
        // yae_downmix leaves behind.
        realToComplex = TxRdft.Create(1 << (nlevels + 1), inverse: false, scale: 1.0f);
        complexToReal = TxRdft.Create(1 << (nlevels + 1), inverse: true, scale: 1.0f);

        correlationIn = new float[2 * (window + 1)];
        correlation = new float[2 * window];

        ring = window * 3;
        buffer = new byte[ring * stride];

        // The Hann window function.
        hann = new float[window];
        for (int i = 0; i < window; i++)
        {
            double t = (double)i / (double)(window - 1);
            double h = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * t));
            hann[i] = (float)h;
        }

        YaeClear();
    }

    /// <summary><c>av_log2</c>.</summary>
    private static int AvLog2(int v)
    {
        if (v <= 0)
            throw new ArgumentOutOfRangeException(nameof(v),
                $"atempo: av_log2({v}) is undefined.");
        return 31 - BitOperations.LeadingZeroCount((uint)v);
    }

    /// <summary><c>yae_update</c>: snapshot the positions the new tempo is measured from.</summary>
    private void YaeUpdate()
    {
        AudioFragment prev = PreviousFragment;
        origin0 = prev.Position0 + window / 2;
        origin1 = prev.Position1 + window / 2;
    }

    // ── The two macro families ──────────────────────────────────────────────

    /// <summary>
    /// The per-format half of <c>yae_init_xdat</c> and <c>yae_blend</c>: the scalar type's
    /// saturation point and its conversions to and from float.
    /// </summary>
    private interface IAtempoFormat<TSample> where TSample : unmanaged
    {
        /// <summary>The macro's <c>scalar_max</c>.</summary>
        static abstract float ScalarMax { get; }

        /// <summary>The C's <c>(float)tmp</c>.</summary>
        static abstract float Widen(TSample value);

        /// <summary>
        /// The C's <c>(scalar_type)(t0 * w0 + t1 * w1)</c>. For the integer formats this is a C
        /// float-to-integer cast - truncation toward zero, through int, which is what the x86
        /// code generated for the C does. The two Hann weights are half a window apart and so
        /// sum to exactly one, which is why no clamp is needed and why .NET's saturating
        /// out-of-range conversion cannot be reached.
        /// </summary>
        static abstract TSample Narrow(float value);
    }

    private readonly struct U8Format : IAtempoFormat<byte>
    {
        public static float ScalarMax => 127f;
        public static float Widen(byte value) => value;
        public static byte Narrow(float value) => (byte)(int)value;
    }

    private readonly struct S16Format : IAtempoFormat<short>
    {
        public static float ScalarMax => 32767f;
        public static float Widen(short value) => value;
        public static short Narrow(float value) => (short)(int)value;
    }

    private readonly struct S32Format : IAtempoFormat<int>
    {
        public static float ScalarMax => 2147483647f;
        public static float Widen(int value) => value;
        public static int Narrow(float value) => (int)value;
    }

    private readonly struct FloatFormat : IAtempoFormat<float>
    {
        public static float ScalarMax => 1f;
        public static float Widen(float value) => value;
        public static float Narrow(float value) => value;
    }

    private readonly struct DoubleFormat : IAtempoFormat<double>
    {
        public static float ScalarMax => 1f;
        public static float Widen(double value) => (float)value;
        public static double Narrow(float value) => value;
    }

    /// <summary><c>yae_init_xdat</c>: the down-mix, which keeps the loudest channel per sample.</summary>
    private void YaeInitXdat<TSample, TFormat>(AudioFragment fragment)
        where TSample : unmanaged
        where TFormat : IAtempoFormat<TSample>
    {
        ReadOnlySpan<TSample> src = MemoryMarshal.Cast<byte, TSample>(fragment.Data);
        float[] xdat = fragment.XdatIn;
        int count = fragment.NSamples * channels;
        int s0 = 0;
        int x = 0;

        if (channels == 1)
        {
            for (; s0 < count; x++)
                xdat[x] = TFormat.Widen(src[s0++]);
        }
        else
        {
            float scalarMax = TFormat.ScalarMax;

            for (; s0 < count; x++)
            {
                float max = TFormat.Widen(src[s0++]);
                float s = Math.Min(scalarMax, Math.Abs(max));

                for (int i = 1; i < channels; i++)
                {
                    float ti = TFormat.Widen(src[s0++]);
                    float si = Math.Min(scalarMax, Math.Abs(ti));

                    if (s < si)
                    {
                        s = si;
                        max = ti;
                    }
                }

                xdat[x] = max;
            }
        }
    }

    /// <summary>
    /// <c>yae_downmix</c>: fill a fragment's complex buffer with its down-mixed mono data.
    /// </summary>
    private void YaeDownmix(AudioFragment fragment)
    {
        Array.Clear(fragment.XdatIn, 0, 2 * (window + 1));

        switch (format)
        {
            case AtempoSampleFormat.U8: YaeInitXdat<byte, U8Format>(fragment); break;
            case AtempoSampleFormat.S16: YaeInitXdat<short, S16Format>(fragment); break;
            case AtempoSampleFormat.S32: YaeInitXdat<int, S32Format>(fragment); break;
            case AtempoSampleFormat.Float: YaeInitXdat<float, FloatFormat>(fragment); break;
            case AtempoSampleFormat.Double: YaeInitXdat<double, DoubleFormat>(fragment); break;
            default:
                throw new InvalidOperationException(
                    $"atempo: no down-mix for sample format {format}. The C's chain of ifs falls "
                  + "through silently here and leaves the correlation buffer zeroed, which makes "
                  + "every alignment search pick the same offset and still produce audio.");
        }
    }

    /// <summary><c>yae_blend</c>.</summary>
    /// <returns>The number of destination bytes written.</returns>
    private int YaeBlend<TSample, TFormat>(
            AudioFragment prev, AudioFragment fragment, long overlap,
            long ia, long ib, Span<byte> dst, int dstPos)
        where TSample : unmanaged
        where TFormat : IAtempoFormat<TSample>
    {
        ReadOnlySpan<TSample> aaa = MemoryMarshal.Cast<byte, TSample>(prev.Data);
        ReadOnlySpan<TSample> bbb = MemoryMarshal.Cast<byte, TSample>(fragment.Data);
        Span<TSample> outSpan = MemoryMarshal.Cast<byte, TSample>(dst);

        int a = (int)(ia * channels);
        int b = (int)(ib * channels);
        int o = dstPos / Unsafe.SizeOf<TSample>();
        int outEnd = outSpan.Length;

        int wa = (int)ia;
        int wb = (int)ib;

        // The C checks out < out_end once per sample frame and then writes every channel
        // unconditionally. That is safe because the destination length is a whole number of
        // frames, which CheckStride asserts, so the remaining space is always a multiple of the
        // channel count.
        for (long i = 0; i < overlap && o < outEnd; i++, position1++, wa++, wb++)
        {
            float w0 = hann[wa];
            float w1 = hann[wb];

            for (int j = 0; j < channels; j++, a++, b++, o++)
            {
                float t0 = TFormat.Widen(aaa[a]);
                float t1 = TFormat.Widen(bbb[b]);

                outSpan[o] = fragment.Position0 + i < 0
                    ? aaa[a]
                    : TFormat.Narrow(t0 * w0 + t1 * w1);
            }
        }

        return o * Unsafe.SizeOf<TSample>() - dstPos;
    }

    // ── Loading ─────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>yae_load_data</c>: populate the internal data buffer on an as-needed basis.
    /// </summary>
    /// <returns><c>true</c> if the requested data is available; <c>false</c> for EAGAIN.</returns>
    private bool YaeLoadData(ReadOnlySpan<byte> src, ref int srcPos, long stopHere)
    {
        if (stopHere <= position0)
            return true;

        // Samples are not expected to be skipped, unless tempo is greater than 2.
        if (!(stopHere - position0 <= ring || tempo > 2.0))
            throw new InvalidOperationException(
                $"atempo: a read of {stopHere - position0} samples exceeds the {ring}-sample ring "
              + $"at tempo {tempo}. This is the C's av_assert0; reaching it means the fragment "
              + "step and the ring size have drifted apart.");

        while (position0 < stopHere && srcPos < src.Length)
        {
            // THE ONE DIVERGENCE IN THIS FILE, and it is a bug fix rather than a change of
            // behaviour. The C computes read_size once, above the loop, as
            // `stop_here - position[0]`. On a second iteration position[0] has moved and
            // read_size has not, so the loop can copy past stop_here and trip its own
            // av_assert0 two lines below. ffmpeg never reaches it because its raw demuxer hands
            // the filter 1024 samples at a time, so the loop body runs once per call; a caller
            // that passes a whole buffer makes it run repeatedly, and at a tempo high enough for
            // the fragment step to exceed the ring - 100 at a 2048-sample window steps 102,400
            // samples - it aborts.
            //
            // Recomputing it here takes exactly the remainder on the final iteration, which is
            // where the 1024-sample path arrives anyway, so the ring ends up holding the same
            // samples and the output is identical. That is asserted, not assumed: the atempo
            // gate runs the same case fed whole, in frames and one sample at a time, and
            // requires all three to produce the same bytes - and compares the lot against an
            // ffmpeg that was fed in frames.
            int readSize = (int)(stopHere - position0);

            int srcSamples = (src.Length - srcPos) / stride;

            // Load data piece-wise, in order to avoid complicating the logic.
            int nsamples = Math.Min(readSize, srcSamples);

            nsamples = Math.Min(nsamples, ring);
            int na = Math.Min(nsamples, ring - tail);
            int nb = Math.Min(nsamples - na, ring);

            if (na != 0)
            {
                src.Slice(srcPos, na * stride).CopyTo(buffer.AsSpan(tail * stride));

                srcPos += na * stride;
                position0 += na;

                size = Math.Min(size + na, ring);
                tail = (tail + na) % ring;
                head = size < ring ? tail - size : tail;
            }

            if (nb != 0)
            {
                src.Slice(srcPos, nb * stride).CopyTo(buffer.AsSpan(0));

                srcPos += nb * stride;
                position0 += nb;

                size = Math.Min(size + nb, ring);
                tail = (tail + nb) % ring;
                head = size < ring ? tail - size : tail;
            }

            // The C cannot spin here because nsamples is at least one whenever both loop
            // conditions hold; this is belt and braces against a future edit that makes it zero,
            // because the symptom would be a hang rather than wrong audio.
            if (na == 0 && nb == 0)
                break;
        }

        if (position0 > stopHere)
            throw new InvalidOperationException(
                $"atempo: loaded past the requested stop ({position0} > {stopHere}). This is the "
              + "C's second av_assert0.");

        return position0 == stopHere;
    }

    /// <summary><c>yae_load_frag</c>: populate the current fragment's data buffer.</summary>
    /// <returns><c>true</c> when the fragment is ready; <c>false</c> for EAGAIN.</returns>
    private bool YaeLoadFrag(ReadOnlySpan<byte> src, ref int srcPos, bool hasSource)
    {
        AudioFragment fragment = CurrentFragment;

        long stopHere = fragment.Position0 + window;
        if (hasSource && !YaeLoadData(src, ref srcPos, stopHere))
            return false;

        // Calculate the number of samples we don't have.
        long missing = stopHere > position0 ? stopHere - position0 : 0;

        int nsamples = missing < (long)window ? (int)(window - missing) : 0;

        // Set up the output buffer.
        fragment.NSamples = nsamples;
        int dst = 0;

        long start = position0 - size;

        // What we don't have we substitute with zeros.
        long zeros = fragment.Position0 < start
            ? Math.Min(start - fragment.Position0, (long)nsamples)
            : 0;

        if (zeros == nsamples)
            return true;

        if (fragment.Position0 < start)
        {
            fragment.Data.AsSpan(dst, (int)zeros * stride).Clear();
            dst += (int)zeros * stride;
        }

        // Get the remaining data from the ring buffer.
        int na = head < tail ? tail - head : ring - head;
        int nb = head < tail ? 0 : tail;

        if (nsamples > zeros + na + nb)
            throw new InvalidOperationException(
                $"atempo: the ring holds {zeros + na + nb} of the {nsamples} samples the "
              + "fragment needs. This is the C's av_assert0 in yae_load_frag.");

        int a = head * stride;
        int b = 0;

        int i0 = (int)(fragment.Position0 + zeros - start);
        int i1 = i0 < na ? 0 : i0 - na;

        int n0 = i0 < na ? Math.Min(na - i0, (int)(nsamples - zeros)) : 0;
        int n1 = (int)(nsamples - zeros - n0);

        if (n0 != 0)
        {
            buffer.AsSpan(a + i0 * stride, n0 * stride).CopyTo(fragment.Data.AsSpan(dst));
            dst += n0 * stride;
        }

        if (n1 != 0)
            buffer.AsSpan(b + i1 * stride, n1 * stride).CopyTo(fragment.Data.AsSpan(dst));

        return true;
    }

    /// <summary><c>yae_advance_to_next_frag</c>.</summary>
    private void YaeAdvanceToNextFrag()
    {
        double fragmentStep = tempo * (double)(window / 2);

        nfrag++;
        AudioFragment prev = PreviousFragment;
        AudioFragment fragment = CurrentFragment;

        fragment.Position0 = prev.Position0 + (long)fragmentStep;
        fragment.Position1 = prev.Position1 + window / 2;
        fragment.NSamples = 0;
    }

    // ── Alignment ───────────────────────────────────────────────────────────

    /// <summary>
    /// <c>yae_xcorr_via_rdft</c>: multiply two spectra, conjugating the second, and transform back.
    /// </summary>
    private void YaeXcorrViaRdft(ReadOnlySpan<float> xa, ReadOnlySpan<float> xb)
    {
        Span<float> xc = correlationIn;

        for (int i = 0; i <= window; i++)
        {
            float are = xa[2 * i], aim = xa[2 * i + 1];
            float bre = xb[2 * i], bim = xb[2 * i + 1];

            xc[2 * i] = are * bre + aim * bim;
            xc[2 * i + 1] = aim * bre - are * bim;
        }

        // Apply inverse rDFT.
        complexToReal.Transform(correlation, correlationIn);
    }

    /// <summary>
    /// <c>yae_align</c>: the alignment offset of the current fragment relative to the previous one.
    /// </summary>
    private int YaeAlign(AudioFragment fragment, AudioFragment prev, int deltaMax, int drift)
    {
        int bestOffset = -drift;
        float bestMetric = float.MinValue;

        YaeXcorrViaRdft(prev.Xdat, fragment.Xdat);

        // Identify search window boundaries.
        int i0 = Math.Max(window / 2 - deltaMax - drift, 0);
        i0 = Math.Min(i0, window);

        int i1 = Math.Min(window / 2 + deltaMax - drift, window - window / 16);
        i1 = Math.Max(i1, 0);

        // Identify cross-correlation peaks within the search window.
        for (int i = i0; i < i1; i++)
        {
            float metric = correlation[i];

            // Normalise.
            float drifti = (float)(drift + i);
            metric *= drifti * (float)(i - i0) * (float)(i1 - i);

            if (metric > bestMetric)
            {
                bestMetric = metric;
                bestOffset = i - window / 2;
            }
        }

        return bestOffset;
    }

    /// <summary>
    /// <c>yae_adjust_position</c>: move the current fragment for better alignment.
    /// </summary>
    /// <returns>The alignment correction, zero when none is needed.</returns>
    private int YaeAdjustPosition()
    {
        AudioFragment prev = PreviousFragment;
        AudioFragment fragment = CurrentFragment;

        double prevOutputPosition =
            (double)(prev.Position1 - origin1 + window / 2) * tempo;

        double idealOutputPosition =
            (double)(prev.Position0 - origin0 + window / 2);

        int drift = (int)(prevOutputPosition - idealOutputPosition);

        int deltaMax = window / 2;
        int correction = YaeAlign(fragment, prev, deltaMax, drift);

        FragmentsLaid++;
        if (correction != 0) AlignmentCorrections++;

        if (correction != 0)
        {
            // Adjust fragment position.
            fragment.Position0 -= correction;

            // Clear so that the fragment can be reloaded.
            fragment.NSamples = 0;
        }

        return correction;
    }

    // ── Output ──────────────────────────────────────────────────────────────

    /// <summary>
    /// <c>yae_overlap_add</c>: blend the overlap region of the previous and current fragment.
    /// </summary>
    /// <returns><c>true</c> when the whole overlap fitted; <c>false</c> for EAGAIN.</returns>
    private bool YaeOverlapAdd(Span<byte> dst, ref int dstPos)
    {
        AudioFragment prev = PreviousFragment;
        AudioFragment fragment = CurrentFragment;

        long startHere = Math.Max(position1, fragment.Position1);
        long stopHere = Math.Min(prev.Position1 + prev.NSamples,
                                 fragment.Position1 + fragment.NSamples);

        long overlap = stopHere - startHere;

        long ia = startHere - prev.Position1;
        long ib = startHere - fragment.Position1;

        if (!(startHere <= stopHere && fragment.Position1 <= startHere
              && overlap <= fragment.NSamples))
            throw new InvalidOperationException(
                $"atempo: overlap-add asked for {overlap} samples from {startHere} to {stopHere} "
              + $"against a {fragment.NSamples}-sample fragment at {fragment.Position1}. This is "
              + "the C's av_assert0 in yae_overlap_add.");

        int written = format switch
        {
            AtempoSampleFormat.U8 =>
                YaeBlend<byte, U8Format>(prev, fragment, overlap, ia, ib, dst, dstPos),
            AtempoSampleFormat.S16 =>
                YaeBlend<short, S16Format>(prev, fragment, overlap, ia, ib, dst, dstPos),
            AtempoSampleFormat.S32 =>
                YaeBlend<int, S32Format>(prev, fragment, overlap, ia, ib, dst, dstPos),
            AtempoSampleFormat.Float =>
                YaeBlend<float, FloatFormat>(prev, fragment, overlap, ia, ib, dst, dstPos),
            AtempoSampleFormat.Double =>
                YaeBlend<double, DoubleFormat>(prev, fragment, overlap, ia, ib, dst, dstPos),
            _ => throw new InvalidOperationException(
                $"atempo: no blend for sample format {format}. The C's chain of ifs falls through "
              + "silently here and emits whatever the destination buffer already held."),
        };

        dstPos += written;

        return position1 == stopHere;
    }

    /// <summary>
    /// <c>yae_apply</c>: consume as much input and produce as much output as both buffers allow.
    /// </summary>
    /// <param name="source">Packed input samples; its length must be a multiple of the stride.</param>
    /// <param name="destination">Where filtered samples go; also a multiple of the stride.</param>
    /// <param name="sourceConsumed">Input bytes taken.</param>
    /// <param name="destinationWritten">Output bytes produced.</param>
    /// <remarks>
    /// Neither buffer has to be any particular size, and the byte sequence this produces does not
    /// depend on how the caller chops the stream up: the state machine resumes mid-overlap when a
    /// destination buffer fills. A caller that stops before <paramref name="sourceConsumed"/>
    /// reaches the source length will lose samples, so loop until it does.
    /// </remarks>
    public void Apply(ReadOnlySpan<byte> source, Span<byte> destination,
                      out int sourceConsumed, out int destinationWritten)
    {
        CheckStride(source.Length, nameof(source));
        CheckStride(destination.Length, nameof(destination));

        int srcPos = 0;
        int dstPos = 0;

        while (true)
        {
            if (state == FilterState.LoadFragment)
            {
                // Load additional data for the current fragment.
                if (!YaeLoadFrag(source, ref srcPos, hasSource: true))
                    break;

                // Down-mix to mono.
                YaeDownmix(CurrentFragment);

                // Apply rDFT.
                realToComplex.Transform(CurrentFragment.Xdat, CurrentFragment.XdatIn);

                // Must load the second fragment before alignment can start.
                if (nfrag == 0)
                {
                    YaeAdvanceToNextFrag();
                    continue;
                }

                state = FilterState.AdjustPosition;
            }

            if (state == FilterState.AdjustPosition)
            {
                // Adjust position for better alignment.
                if (YaeAdjustPosition() != 0)
                {
                    // Reload the fragment at the corrected position, so that the Hann window
                    // blending would not require normalisation.
                    state = FilterState.ReloadFragment;
                }
                else
                {
                    state = FilterState.OutputOverlapAdd;
                }
            }

            if (state == FilterState.ReloadFragment)
            {
                // Load additional data if necessary due to position adjustment.
                if (!YaeLoadFrag(source, ref srcPos, hasSource: true))
                    break;

                YaeDownmix(CurrentFragment);
                realToComplex.Transform(CurrentFragment.Xdat, CurrentFragment.XdatIn);

                state = FilterState.OutputOverlapAdd;
            }

            if (state == FilterState.OutputOverlapAdd)
            {
                // Overlap-add and output the result.
                if (!YaeOverlapAdd(destination, ref dstPos))
                    break;

                // Advance to the next fragment, repeat.
                YaeAdvanceToNextFrag();
                state = FilterState.LoadFragment;
            }
        }

        sourceConsumed = srcPos;
        destinationWritten = dstPos;
    }

    /// <summary>
    /// <c>yae_flush</c>: drain whatever the filter is still holding.
    /// </summary>
    /// <returns>
    /// <c>true</c> when everything has been written; <c>false</c> when more destination space is
    /// needed and the call must be repeated. FFmpeg's own flush loop passes a buffer of
    /// <see cref="RingSamples"/> samples each time.
    /// </returns>
    public bool Flush(Span<byte> destination, out int destinationWritten)
    {
        CheckStride(destination.Length, nameof(destination));

        AudioFragment fragment = CurrentFragment;
        int dstPos = 0;
        int unused = 0;

        state = FilterState.FlushOutput;

        if (nfrag == 0)
        {
            // There is nothing to flush.
            destinationWritten = 0;
            return true;
        }

        if (position0 == fragment.Position0 + fragment.NSamples &&
            position1 == fragment.Position1 + fragment.NSamples)
        {
            // The current fragment is already flushed.
            destinationWritten = 0;
            return true;
        }

        if (fragment.Position0 + fragment.NSamples < position0)
        {
            // Finish loading the current (possibly partial) fragment.
            YaeLoadFrag(default, ref unused, hasSource: false);

            if (nfrag != 0)
            {
                YaeDownmix(fragment);
                realToComplex.Transform(fragment.Xdat, fragment.XdatIn);

                // Align the current fragment to the previous fragment.
                if (YaeAdjustPosition() != 0)
                {
                    // Reload the current fragment due to the adjusted position.
                    YaeLoadFrag(default, ref unused, hasSource: false);
                }
            }
        }

        // Flush the overlap region.
        long overlapEnd = fragment.Position1 + Math.Min(window / 2, fragment.NSamples);

        while (position1 < overlapEnd)
        {
            if (!YaeOverlapAdd(destination, ref dstPos))
            {
                destinationWritten = dstPos;
                return false;
            }
        }

        // Check whether all of the input samples have been consumed.
        if (fragment.Position0 + fragment.NSamples < position0)
        {
            YaeAdvanceToNextFrag();
            destinationWritten = dstPos;
            return false;
        }

        // Flush the remainder of the current fragment.
        long startHere = Math.Max(position1, overlapEnd);
        long stopHere = fragment.Position1 + fragment.NSamples;
        long offset = startHere - fragment.Position1;

        if (!(startHere <= stopHere && fragment.Position1 <= startHere))
            throw new InvalidOperationException(
                $"atempo: flush asked for {startHere} to {stopHere} against a fragment at "
              + $"{fragment.Position1}. This is the C's av_assert0 in yae_flush.");

        int srcSize = (int)(stopHere - startHere) * stride;
        int dstSize = destination.Length - dstPos;
        int nbytes = Math.Min(srcSize, dstSize);

        fragment.Data.AsSpan((int)offset * stride, nbytes).CopyTo(destination[dstPos..]);
        dstPos += nbytes;

        position1 += nbytes / stride;

        destinationWritten = dstPos;
        return position1 == stopHere;
    }

    private void CheckStride(int length, string name)
    {
        if (length % stride != 0)
            throw new ArgumentException(
                $"atempo: a buffer of {length} bytes is not a whole number of {stride}-byte "
              + "samples. The blend writes one frame at a time and relies on the buffer ending "
              + "on a frame boundary.", name);
    }
}
