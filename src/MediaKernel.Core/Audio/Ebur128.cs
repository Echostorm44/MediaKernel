namespace MediaKernel.Core.Audio;

/// <summary>
/// One biquad section of the K-weighting filter.
/// </summary>
/// <remarks>
/// <c>b0</c> is applied to the current input and the <c>a</c> terms are the feedback; there is no
/// <c>a0</c> because the coefficients are already normalised by it where they are derived.
/// Translated from <c>EBUR128Biquad</c> in <c>libavfilter/f_ebur128.c</c>.
/// </remarks>
public readonly struct Ebur128Biquad
{
    public double B0 { get; init; }
    public double B1 { get; init; }
    public double B2 { get; init; }
    public double A1 { get; init; }
    public double A2 { get; init; }
}

/// <summary>
/// Integrated loudness, loudness range and peaks to ITU-R BS.1770 / EBU R128, translated from
/// <c>libavfilter/f_ebur128.c</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists when <c>Ripping/ReplayGainScanner.cs</c> already did something similar.</b>
/// That class holds K-weighting coefficients for 48 kHz, a second hand-written set for 44.1 kHz,
/// and for every other rate it falls through to a comment reading "Default to 48 kHz coefficients
/// (approximate for other rates)". The coefficients are not approximately right at another rate —
/// they are a different filter, so the loudness of a 32 kHz or 22.05 kHz file came out wrong, and
/// the library this feeds has 8,959 audiobook MP3s at assorted rates. It also had no caller
/// anywhere in <c>src</c> or <c>tests</c>, so nothing was measuring the wrongness.
/// </para>
/// <para>
/// Here the coefficients are <b>derived from the sample rate</b>, exactly as the C derives them:
/// a bilinear-transformed shelf at 1681.974450955533 Hz and a high-pass at 38.13547087602444 Hz.
/// Those two frequencies, the gain, and the two Q values are BS.1770's and are copied rather than
/// rounded — <c>0.7071752369554196</c> is not 1/sqrt(2), and the difference is audible in the
/// third decimal place of a LUFS reading.
/// </para>
/// <para>
/// <b>The histogram is the algorithm, not an optimisation.</b> Integrated loudness is gated: the
/// mean energy of every 400 ms block above an absolute −70 LUFS floor, then re-measured above a
/// relative threshold 10 LU below that mean. Doing it by keeping every block would mean keeping
/// every block of an hour-long file; the histogram with 1/100 LU bins is how the C gets a
/// single-pass streaming answer, and the bin count follows from the −70 to +10 LUFS range.
/// </para>
/// </remarks>
public sealed class Ebur128 : IDisposable
{
    /// <summary>Silence gate: anything below this absolute LUFS threshold is discarded.</summary>
    public const double AbsoluteThreshold = -70.0;

    /// <summary>Upper limit of the histogram, in LUFS.</summary>
    private const int AbsoluteUpperThreshold = 10;

    /// <summary>Histogram bins per LU, so 1/100 LU of precision.</summary>
    private const int HistogramGrain = 100;

    private const int HistogramSize = ((AbsoluteUpperThreshold - (int)AbsoluteThreshold) * HistogramGrain) + 1;

    /// <summary>The energy each histogram bin stands for, which the C precomputes per entry too.</summary>
    private static readonly double[] HistogramEnergies = BuildHistogramEnergies();

    /// <summary>Relative gate for integrated loudness. −8 LU in the first EBU standard.</summary>
    private const double IntegratedGateThreshold = -10.0;

    /// <summary>Relative gate for loudness range.</summary>
    private const double RangeGateThreshold = -20.0;

    private const double RangeLowerPercentile = 10.0;
    private const double RangeHigherPercentile = 95.0;

    private readonly int sampleRate;
    private readonly int channels;
    private readonly double[] channelWeighting;

    private readonly Ebur128Biquad pre;
    private readonly Ebur128Biquad rlb;

    // Two taps of filter state per channel, carried in the transposed form the C uses.
    private readonly double[] y;
    private readonly double[] z;

    private readonly Integrator i400;
    private readonly Integrator i3000;

    private readonly double[] samplePeaks;
    private long samplesSeen;

    // True peak. Null unless asked for, because it costs a resample of the whole stream.
    private readonly AudioResampling.AudioResampler? truePeakResampler;
    private readonly double[]? truePeaks;
    private float[] truePeakScratch = [];

    /// <summary>
    /// Creates a scanner for one stream's format.
    /// </summary>
    /// <param name="sampleRate">Sample rate in Hz. The filter is derived from it.</param>
    /// <param name="channels">Channel count.</param>
    /// <param name="channelLayout">
    /// Which channels are which, so the surround weighting and the LFE exclusion can be applied.
    /// Null weights every channel at 1.0, which is correct for mono and stereo.
    /// </param>
    public Ebur128(int sampleRate, int channels, Ebur128ChannelRole[]? channelLayout = null,
                   bool measureTruePeak = false)
    {
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "A loudness measurement needs a real sample rate.");
        if (channels <= 0)
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "A loudness measurement needs at least one channel.");
        if (channelLayout is not null && channelLayout.Length != channels)
        {
            throw new ArgumentException(
                $"The layout names {channelLayout.Length} channels and the format has {channels}.",
                nameof(channelLayout));
        }

        this.sampleRate = sampleRate;
        this.channels = channels;

        (pre, rlb) = DeriveFilters(sampleRate);

        y = new double[3 * channels];
        z = new double[3 * channels];

        channelWeighting = new double[channels];
        for (int ch = 0; ch < channels; ch++)
        {
            // BS.1770: the surround channels are weighted up by 1.41 and the LFE is not counted
            // at all. Everything else is 1.0.
            channelWeighting[ch] = (channelLayout?[ch] ?? Ebur128ChannelRole.Normal) switch
            {
                Ebur128ChannelRole.LowFrequency => 0.0,
                Ebur128ChannelRole.Surround => 1.41,
                Ebur128ChannelRole.Normal => 1.0,
                _ => throw new ArgumentOutOfRangeException(nameof(channelLayout), channelLayout?[ch],
                        "Unknown channel role; a silently-1.0 default would mis-weight a surround mix."),
            };
        }

        // I400_BINS / I3000_BINS: 400 ms and 3 s of history, one bin per sample.
        i400 = new Integrator(sampleRate * 4 / 10, channels);
        i3000 = new Integrator(sampleRate * 3, channels);

        samplePeaks = new double[channels];

        if (measureTruePeak)
        {
            // 192 kHz, which is what f_ebur128.c resamples to for this. Not 4x the input rate:
            // a fixed target, so the oversampling ratio depends on the source and a 48 kHz file
            // gets 4x while a 44.1 kHz file gets 4.35x. Matching the C matters more than a round
            // ratio, since the C is the oracle.
            // True peak is the inter-sample maximum of the band-limited signal, found by
            // oversampling to a fixed 192 kHz exactly as f_ebur128.c:490 does.
            //
            // This throw/refuse for a while, on a diagnosis that was wrong. The probe was a
            // 15 kHz tone, whose oversampled peak sat 0.002 dB below its sample peak, and that
            // was read as "the resampler cannot reconstruct an inter-sample peak". It is not:
            // a 15 kHz tone at 44.1 kHz has a sample grid of period 147 that lands within
            // 0.0017 of a cycle of the crest, so its true peak is only about 0.0005 dB above
            // its sample peak and there is nothing there to find. The larger figures on both
            // sides - ours and ffmpeg's 1.1 dB - were ringing at the tone's abrupt start, and
            // ffmpeg's was the larger only because it mirrors the input to prime the filter
            // where a zero pad does not.
            //
            // Settled with a signal whose answer is known by construction instead: 11025 Hz at
            // 44100 is exactly four samples per cycle, and at a 45 degree phase offset every
            // sample lands at 0.7071 of the crest, so the true peak is exactly 3.0103 dB above
            // the sample peak. Both this resampler and the swresample translation reconstruct
            // it as 3.0103 dB. The gate's known-peak row is that measurement.
            truePeaks = new double[channels];
            if (sampleRate != TruePeakRate)
            {
                // The layout must be passed, not left to default. AudioResampler derives its
                // channel count from the LAYOUT - `(int)layout` - and AudioFormat's layout
                // defaults to Stereo, so a mono scanner built without it produced a resampler
                // that read two channels from one channel's worth of samples and sliced past the
                // end of the input. Stereo would have appeared to work, which is the worse half
                // of the bug: the default happens to be right for the commonest case.
                var layout = (AudioChannelLayout)channels;
                var source = new AudioFormat(sampleRate, channels, AudioSampleFormat.Float32, layout);
                var target = new AudioFormat(TruePeakRate, channels, AudioSampleFormat.Float32, layout);
                truePeakResampler = new AudioResampling.AudioResampler(source, target);
            }
            // At 192 kHz already there is nothing to oversample, and the true peak is the sample
            // peak by definition rather than by approximation.
        }
    }

    /// <summary>The rate true peak is measured at, following f_ebur128.c.</summary>
    private const int TruePeakRate = 192000;

    /// <summary>
    /// Integrated loudness in LUFS, or <see cref="AbsoluteThreshold"/> if nothing passed the gate,
    /// which <see cref="PassedGate"/> tells from a file that is really that quiet.
    /// </summary>
    /// <remarks>
    /// Worked out when it is read. The C does it every 100 ms because it draws a meter; for a
    /// measurement of a whole file, going through 8,001 bins ten times a second was most of the
    /// work.
    /// </remarks>
    public double IntegratedLoudness => Integrated(i400.Gate) ?? AbsoluteThreshold;

    /// <summary>Whether any 400 ms of the sound was loud enough to count.</summary>
    public bool PassedGate => i400.Gate.KeptPowers > 0;

    /// <summary>Loudness range in LU.</summary>
    public double LoudnessRange => RangeHigh - RangeLow;

    /// <summary>The 10th-percentile loudness used for the range, in LUFS.</summary>
    public double RangeLow => Range(i3000.Gate)?.Low ?? 0;

    /// <summary>The 95th-percentile loudness used for the range, in LUFS.</summary>
    public double RangeHigh => Range(i3000.Gate)?.High ?? 0;

    /// <summary>
    /// Whether a sample that is not a number went in. Everything after it is lost to the filters,
    /// which remember it, so the loudness figures mean nothing.
    /// </summary>
    internal bool IsPoisoned => Array.Exists(z, v => !double.IsFinite(v)) || Array.Exists(i400.Sum, v => !double.IsFinite(v));

    /// <summary>What the gates have collected so far, for pooling with other measurements.</summary>
    internal Ebur128Blocks Blocks() => new(new(i400.Gate), new(i3000.Gate));

    /// <summary>
    /// Integrated loudness and range of several measurements as though they were one long one.
    /// Either is null when nothing passed its gate.
    /// </summary>
    internal static (double? Integrated, double? Range) Pool(IEnumerable<Ebur128Blocks> parts)
    {
        var momentary = new Gating();
        var shortTerm = new Gating();
        foreach (Ebur128Blocks part in parts)
        {
            part.Momentary.AddTo(momentary);
            part.ShortTerm.AddTo(shortTerm);
        }

        return (Integrated(momentary), Range(shortTerm) is var (low, high) ? high - low : null);
    }

    /// <summary>Momentary loudness over the last 400 ms, in LUFS.</summary>
    public double MomentaryLoudness { get; private set; } = AbsoluteThreshold;

    /// <summary>Short-term loudness over the last 3 s, in LUFS.</summary>
    public double ShortTermLoudness { get; private set; } = AbsoluteThreshold;

    /// <summary>Largest absolute sample value seen, across all channels.</summary>
    public double SamplePeak { get; private set; }

    /// <summary>Largest absolute sample value seen, per channel.</summary>
    public ReadOnlySpan<double> SamplePeaks => samplePeaks;

    /// <summary>
    /// Largest absolute value of the signal oversampled to 192 kHz, across all channels, or 0
    /// when true peak was not asked for.
    /// </summary>
    /// <remarks>
    /// The point of it: a waveform's real maximum can sit between two samples, so a file whose
    /// sample peak is under 0 dBFS can still clip a downstream converter. True peak is what
    /// broadcast delivery specs limit, which is why BS.1770-4 defines it at all.
    /// </remarks>
    public double TruePeak { get; private set; }

    /// <summary>Largest oversampled value per channel, or an empty span when not measured.</summary>
    public ReadOnlySpan<double> TruePeaks => truePeaks ?? [];

    /// <summary>Whether true peak is being measured.</summary>
    public bool MeasuresTruePeak => truePeaks is not null;

    /// <summary>Frames per channel measured so far.</summary>
    public long FramesProcessed => samplesSeen;

    /// <summary>
    /// The gain in dB that would bring <see cref="IntegratedLoudness"/> to
    /// <paramref name="targetLufs"/>. ReplayGain 2.0 targets −18 LUFS.
    /// </summary>
    public double GainToReach(double targetLufs = -18.0) => targetLufs - IntegratedLoudness;

    /// <summary>
    /// Feeds interleaved samples. May be called repeatedly; the measurement is streaming.
    /// </summary>
    public void Add(ReadOnlySpan<float> interleaved)
    {
        int frames = interleaved.Length / channels;

        if (truePeaks is not null)
            AddTruePeak(interleaved, frames);

        for (int frame = 0; frame < frames; frame++)
        {
            int baseIndex = frame * channels;

            int bin400 = i400.Advance();
            int bin3000 = i3000.Advance();

            for (int ch = 0; ch < channels; ch++)
            {
                double x = interleaved[baseIndex + ch];

                double absolute = Math.Abs(x);
                if (absolute > samplePeaks[ch])
                {
                    samplePeaks[ch] = absolute;
                    if (absolute > SamplePeak)
                        SamplePeak = absolute;
                }

                // Y[i] = X[i]*b0 + X[i-1]*b1 + X[i-2]*b2 - Y[i-1]*a1 - Y[i-2]*a2, in the
                // transposed direct form 2 the C uses: the state array holds the partial sums
                // rather than the past inputs and outputs.
                int s = 3 * ch;

                double tmp = y[s] = pre.B0 * x + y[s + 1];
                y[s + 1] = pre.B1 * x + y[s + 2] - pre.A1 * tmp;
                y[s + 2] = pre.B2 * x - pre.A2 * tmp;

                double filtered = y[s];
                tmp = z[s] = rlb.B0 * filtered + z[s + 1];
                z[s + 1] = rlb.B1 * filtered + z[s + 2] - rlb.A1 * tmp;
                z[s + 2] = rlb.B2 * filtered - rlb.A2 * tmp;

                // The running sums hold the last 400 ms and 3 s: add the new squared value and
                // take out the one leaving the window, which is what the cache slot still holds.
                double squared = z[s] * z[s];
                i400.Sum[ch] += squared - i400.Cache[bin400 * channels + ch];
                i3000.Sum[ch] += squared - i3000.Cache[bin3000 * channels + ch];
                i400.Cache[bin400 * channels + ch] = squared;
                i3000.Cache[bin3000 * channels + ch] = squared;
            }

            samplesSeen++;

            // The C emits a measurement every 100 ms, which is also how often the gating
            // histograms are updated. Doing it per sample would change the answer, not just the
            // cost: each update adds one entry to the histogram.
            if (samplesSeen % (sampleRate / 10) == 0)
                Measure();
        }
    }

    /// <summary>
    /// Computes the loudness figures from the current state. Called every 100 ms of input, and
    /// safe to call again at the end of a stream.
    /// </summary>
    private void Measure()
    {
        double power400 = 1e-12, power3000 = 1e-12;

        if (i400.Filled)
        {
            for (int ch = 0; ch < channels; ch++)
                power400 += channelWeighting[ch] * i400.Sum[ch];
            power400 /= i400.CacheSize;
        }

        if (i3000.Filled)
        {
            for (int ch = 0; ch < channels; ch++)
                power3000 += channelWeighting[ch] * i3000.Sum[ch];
            power3000 /= i3000.CacheSize;
        }

        MomentaryLoudness = Loudness(power400);
        ShortTermLoudness = Loudness(power3000);

        if (MomentaryLoudness >= AbsoluteThreshold)
            i400.Gate.Update(power400, MomentaryLoudness);

        // The C notes that EBU 3342's example code uses ">=" where BS.1770's formula says ">";
        // this follows the C, which follows the example code.
        if (ShortTermLoudness >= AbsoluteThreshold)
            i3000.Gate.Update(power3000, ShortTermLoudness);
    }

    /// <summary>Integrated loudness in LUFS from what a gate kept, or null when it kept nothing.</summary>
    private static double? Integrated(Gating gate)
    {
        if (gate.KeptPowers == 0)
            return null;

        double sum = 0.0;
        long counted = 0;
        for (int i = gate.Threshold(IntegratedGateThreshold); i < HistogramSize; i++)
        {
            long n = gate.Histogram[i];
            counted += n;
            sum += n * HistogramEnergies[i];
        }

        return counted > 0 ? Loudness(sum / counted) : null;
    }

    /// <summary>The two percentiles of the loudness range, or null when the gate kept nothing.</summary>
    private static (double Low, double High)? Range(Gating gate)
    {
        if (gate.KeptPowers == 0)
            return null;

        int gatePosition = gate.Threshold(RangeGateThreshold);
        long[] histogram = gate.Histogram;

        long total = 0;
        for (int i = gatePosition; i < HistogramSize; i++)
            total += histogram[i];

        if (total == 0)
            return null;

        double low = 0, high = 0;
        long running = 0;
        long wanted = (long)(RangeLowerPercentile * total * 0.01 + 0.5);
        for (int i = gatePosition; i < HistogramSize; i++)
        {
            running += histogram[i];
            if (running >= wanted)
            {
                low = HistogramLoudness(i);
                break;
            }
        }

        running = total;
        wanted = (long)(RangeHigherPercentile * total * 0.01 + 0.5);
        for (int i = HistogramSize - 1; i >= 0; i--)
        {
            running -= Math.Min(running, histogram[i]);
            if (running < wanted)
            {
                high = HistogramLoudness(i);
                break;
            }
        }

        return (low, high);
    }

    /// <summary>
    /// Oversamples to 192 kHz and takes the peak of that.
    /// </summary>
    private void AddTruePeak(ReadOnlySpan<float> interleaved, int frames)
    {
        if (truePeakResampler is null)
        {
            // Already at the measurement rate: the oversampled signal IS the signal.
            RaiseTruePeaks(interleaved[..(frames * channels)]);
            return;
        }

        // The resampler's own estimate, not arithmetic on the rate ratio. Convert clamps its
        // internal buffer to whatever maxOutputFrames it is given and then writes what the
        // resampler actually produces, so a figure computed here that comes out below the
        // resampler's estimate throws rather than producing less — which is what
        // "frames * 192000 / 44100 + 64" did, since the filter's latency makes the true figure
        // depend on the kernel width and not only the ratio.
        int maxOutFrames = truePeakResampler.EstimateOutputFrames(frames);
        int needed = maxOutFrames * channels;
        if (truePeakScratch.Length < needed)
            truePeakScratch = new float[needed];

        int produced = truePeakResampler.Convert(interleaved, frames, truePeakScratch, maxOutFrames);

        RaiseTruePeaks(truePeakScratch.AsSpan(0, produced * channels));
    }

    private void RaiseTruePeaks(ReadOnlySpan<float> oversampled)
    {
        // The largest of the run settles most runs: nothing in them passes the peaks so far, and
        // which channel a sample belongs to only matters where something does.
        double least = truePeaks![0];
        for (int ch = 1; ch < channels; ch++)
            least = Math.Min(least, truePeaks[ch]);

        if (LargestMagnitude(oversampled) <= least)
            return;

        for (int i = 0; i < oversampled.Length; i += channels)
        {
            for (int ch = 0; ch < channels; ch++)
            {
                double absolute = Math.Abs(oversampled[i + ch]);
                if (absolute > truePeaks[ch])
                {
                    truePeaks[ch] = absolute;
                    if (absolute > TruePeak)
                        TruePeak = absolute;
                }
            }
        }
    }

    private static float LargestMagnitude(ReadOnlySpan<float> samples)
    {
        float largest = 0;
        int i = 0;
        if (System.Numerics.Vector.IsHardwareAccelerated)
        {
            var best = System.Numerics.Vector<float>.Zero;
            int width = System.Numerics.Vector<float>.Count;
            for (; i + width <= samples.Length; i += width)
                best = System.Numerics.Vector.Max(best, System.Numerics.Vector.Abs(new System.Numerics.Vector<float>(samples[i..])));
            for (int lane = 0; lane < width; lane++)
                largest = Math.Max(largest, best[lane]);
        }

        for (; i < samples.Length; i++)
            largest = Math.Max(largest, Math.Abs(samples[i]));

        // Not a number compares with nothing, so it must not hide what else is in the run.
        return float.IsNaN(largest) ? float.PositiveInfinity : largest;
    }

    /// <summary>
    /// Finishes the measurement. Call it once, after the last samples.
    /// </summary>
    /// <remarks>
    /// The oversampling runs a few samples behind, so the last of a file never comes out of it. A
    /// true peak is by definition no lower than the sample peak, which covers those. Loudness has
    /// nothing to finish: it is counted in steps of 100 ms, and a tail shorter than one is left
    /// out, as in the C. Counting the last 400 ms once more, as this did, moved short files.
    /// </remarks>
    public void Flush()
    {
        if (truePeaks is null)
            return;

        for (int ch = 0; ch < channels; ch++)
            truePeaks[ch] = Math.Max(truePeaks[ch], samplePeaks[ch]);
        TruePeak = Math.Max(TruePeak, SamplePeak);
    }

    /// <summary>
    /// Releases the resampler the true-peak measurement uses. Nothing to release otherwise.
    /// </summary>
    public void Dispose() => truePeakResampler?.Dispose();

    /// <summary>L = −0.691 + 10·log10(E).</summary>
    private static double Loudness(double energy) => -0.691 + 10 * Math.Log10(energy);

    /// <summary>The loudness a histogram bin stands for.</summary>
    private static double HistogramLoudness(int bin) => bin / (double)HistogramGrain + AbsoluteThreshold;

    /// <summary>E = 10^((L + 0.691)/10) for every bin.</summary>
    private static double[] BuildHistogramEnergies()
    {
        var energies = new double[HistogramSize];
        for (int bin = 0; bin < HistogramSize; bin++)
            energies[bin] = Math.Pow(10.0, (HistogramLoudness(bin) + 0.691) / 10.0);
        return energies;
    }

    /// <summary>
    /// The two biquads, derived from the sample rate rather than looked up.
    /// </summary>
    /// <remarks>
    /// Translated from <c>config_output</c> in f_ebur128.c. Exposed because a test that wants to
    /// check the coefficients for a rate should not have to run a whole measurement to see them.
    /// </remarks>
    public static (Ebur128Biquad Pre, Ebur128Biquad Rlb) DeriveFilters(int sampleRate)
    {
        // Shelving filter at 1681.974450955533 Hz, +3.999843853973347 dB.
        double f0 = 1681.974450955533;
        double g = 3.999843853973347;
        double q = 0.7071752369554196;

        double k = Math.Tan(Math.PI * f0 / sampleRate);
        double vh = Math.Pow(10.0, g / 20.0);
        double vb = Math.Pow(vh, 0.4996667741545416);
        double a0 = 1.0 + k / q + k * k;

        var preFilter = new Ebur128Biquad
        {
            B0 = (vh + vb * k / q + k * k) / a0,
            B1 = 2.0 * (k * k - vh) / a0,
            B2 = (vh - vb * k / q + k * k) / a0,
            A1 = 2.0 * (k * k - 1.0) / a0,
            A2 = (1.0 - k / q + k * k) / a0,
        };

        // High-pass ("RLB") at 38.13547087602444 Hz.
        f0 = 38.13547087602444;
        q = 0.5003270373238773;
        k = Math.Tan(Math.PI * f0 / sampleRate);

        var rlbFilter = new Ebur128Biquad
        {
            B0 = 1.0,
            B1 = -2.0,
            B2 = 1.0,
            A1 = 2.0 * (k * k - 1.0) / (1.0 + k / q + k * k),
            A2 = (1.0 - k / q + k * k) / (1.0 + k / q + k * k),
        };

        return (preFilter, rlbFilter);
    }

    /// <summary>
    /// One sliding window of squared, weighted samples, with the gating histogram that goes with
    /// it. <c>struct integrator</c> in the C.
    /// </summary>
    private sealed class Integrator
    {
        public Integrator(int cacheSize, int channels)
        {
            CacheSize = cacheSize;
            Cache = new double[cacheSize * channels];
            Sum = new double[channels];
        }

        public int CacheSize { get; }
        public double[] Cache { get; }
        public double[] Sum { get; }
        public Gating Gate { get; } = new();
        public bool Filled { get; private set; }

        private int cachePosition;

        /// <summary>Moves to the next cache slot, returning the one to write into.</summary>
        public int Advance()
        {
            int slot = cachePosition++;
            if (cachePosition == CacheSize)
            {
                Filled = true;
                cachePosition = 0;
            }
            return slot;
        }

    }

    /// <summary>
    /// The blocks that passed the absolute gate, as a histogram of how loud they were, and what is
    /// needed to work out the relative gate from them.
    /// </summary>
    internal sealed class Gating
    {
        public long[] Histogram { get; } = new long[HistogramSize];
        public double SumKeptPowers { get; set; }
        public long KeptPowers { get; set; }

        /// <summary>The first half of <c>gate_update</c>: records one block.</summary>
        public void Update(double power, double loudness)
        {
            Histogram[Math.Clamp(HistogramPosition(loudness), 0, HistogramSize - 1)]++;
            SumKeptPowers += power;
            KeptPowers++;
        }

        /// <summary>
        /// The second half of <c>gate_update</c>: the histogram position of the relative threshold.
        /// </summary>
        public int Threshold(double gateThreshold)
        {
            double relative = SumKeptPowers / KeptPowers;
            if (relative == 0)
                relative = 1e-12;

            double relativeThreshold = Loudness(relative) + gateThreshold;
            return Math.Clamp(HistogramPosition(relativeThreshold), 0, HistogramSize - 1);
        }

        private static int HistogramPosition(double power) =>
            (int)((power - AbsoluteThreshold) * HistogramGrain);
    }
}

/// <summary>
/// The gated blocks of one measurement, which is all that is needed of it to work out the loudness
/// of several files played as one.
/// </summary>
internal sealed record Ebur128Blocks(Ebur128Blocks.Kept Momentary, Ebur128Blocks.Kept ShortTerm)
{
    /// <summary>One gate's histogram without its empty bins.</summary>
    internal sealed class Kept
    {
        private readonly ushort[] bins;
        private readonly long[] counts;
        private readonly double sumKeptPowers;
        private readonly long keptPowers;

        public Kept(Ebur128.Gating gate)
        {
            int used = 0;
            foreach (long n in gate.Histogram)
                used += n > 0 ? 1 : 0;

            bins = new ushort[used];
            counts = new long[used];
            int at = 0;
            for (int i = 0; i < gate.Histogram.Length; i++)
            {
                if (gate.Histogram[i] == 0)
                    continue;
                bins[at] = (ushort)i;
                counts[at++] = gate.Histogram[i];
            }

            sumKeptPowers = gate.SumKeptPowers;
            keptPowers = gate.KeptPowers;
        }

        public void AddTo(Ebur128.Gating gate)
        {
            for (int i = 0; i < bins.Length; i++)
                gate.Histogram[bins[i]] += counts[i];
            gate.SumKeptPowers += sumKeptPowers;
            gate.KeptPowers += keptPowers;
        }
    }
}

/// <summary>
/// What a channel is, for BS.1770's weighting.
/// </summary>
public enum Ebur128ChannelRole
{
    /// <summary>Weighted 1.0: front and side channels.</summary>
    Normal = 0,

    /// <summary>Weighted 1.41: the back channels of a surround mix.</summary>
    Surround,

    /// <summary>Weighted 0: the LFE does not count towards loudness at all.</summary>
    LowFrequency
}
