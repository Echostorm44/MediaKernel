// A look-ahead limiter: ffmpeg's alimiter filter (libavfilter/af_alimiter.c), translated.

using System;

namespace MediaKernel.Core.Audio;

/// <summary>
/// Keeps sound under a ceiling, from the first sample on. It holds the sound back by a few
/// milliseconds, sees a peak coming and turns down smoothly so as to be low enough when the peak
/// arrives, all channels alike.
/// </summary>
/// <remarks>
/// <para>
/// While nothing is above the ceiling the samples come out exactly as they went in,
/// <see cref="LatencyFrames"/> later. The ceiling holds for the samples; the curve a converter
/// draws between them can pass it by some tenths of a decibel, for which the ceiling has to
/// leave room.
/// </para>
/// <para>
/// <see cref="Process"/> takes blocks of any size, allocates nothing, takes no lock and never
/// throws. It belongs to one thread; the two settings may be changed from another. A ceiling that
/// is lowered while sound is playing cuts what is already inside to size, without the smoothness.
/// </para>
/// <para>
/// Translated with <c>level=0</c>: ffmpeg's filter otherwise turns the result up again to where
/// the ceiling was. Its <c>asc</c> option, off by default, is left out.
/// </para>
/// </remarks>
public sealed class AudioLimiter
{
    private double attackSeconds = 0.005;
    private volatile float ceilingDb = -0.1f;
    private volatile float releaseMs = 50f;

    private int channels;
    private int rate;

    // The sound being held back, in frames that go round, and the peaks in it still to come: where
    // each is, and how fast to turn up again (or down further) once it has passed.
    private double[] buffer = [];
    private int[] nextPosition = [];
    private double[] nextDelta = [];
    private int bufferSize;
    private int position;
    private int nextIndex;
    private int nextCount;

    /// <summary>The gain now, and what it changes by at each frame.</summary>
    private double gain = 1;
    private double delta;

    /// <summary>The level no sample passes, in dB, from −20 to 0. −0.1 by default.</summary>
    public float CeilingDb
    {
        get => ceilingDb;
        set => ceilingDb = float.IsNaN(value) ? ceilingDb : Math.Clamp(value, -20f, 0f);
    }

    /// <summary>How long the gain takes to come back after a peak, from 1 to 8000 ms. 50 by default.</summary>
    public float ReleaseTimeMs
    {
        get => releaseMs;
        set => releaseMs = float.IsNaN(value) ? releaseMs : Math.Clamp(value, 1f, 8000f);
    }

    /// <summary>
    /// How far ahead it looks, from 0.1 to 80 ms, and so how long it holds the sound back. 5 by
    /// default. Takes effect at the next <see cref="Initialize"/>.
    /// </summary>
    public float LookAheadMs
    {
        get => (float)(attackSeconds * 1000);
        set => attackSeconds = float.IsNaN(value) ? attackSeconds : Math.Clamp(value, 0.1f, 80f) / 1000.0;
    }

    /// <summary>How many frames later the sound comes out, once initialised.</summary>
    public int LatencyFrames => channels == 0 ? 0 : bufferSize / channels - 1;

    /// <summary>The most the last block was turned down by, in dB: zero or below.</summary>
    public float GainReductionDb { get; private set; }

    /// <summary>Makes room for a format. To be called before <see cref="Process"/>, and again when the format changes.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A rate or a channel count of nothing.</exception>
    public void Initialize(int sampleRate, int channelCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channelCount);

        rate = sampleRate;
        channels = channelCount;
        bufferSize = (int)(sampleRate * attackSeconds * channelCount);
        bufferSize = Math.Max(bufferSize - bufferSize % channelCount, 2 * channelCount);
        buffer = new double[bufferSize];
        nextPosition = new int[bufferSize];
        nextDelta = new double[bufferSize];
        Reset();
    }

    /// <summary>Forgets the sound inside, for a seek or a new start. Silence comes out first again.</summary>
    public void Reset()
    {
        Array.Clear(buffer);
        Array.Clear(nextDelta);
        Array.Fill(nextPosition, -1);
        position = nextIndex = nextCount = 0;
        gain = 1;
        delta = 0;
        GainReductionDb = 0;
    }

    /// <summary>
    /// Limits interleaved samples in place. Before <see cref="Initialize"/> it leaves them alone.
    /// A sample that is not a number, or infinite, is taken as silence.
    /// </summary>
    public void Process(Span<float> interleaved)
    {
        if (channels == 0)
            return;

        // The largest float at or under the ceiling, so that rounding cannot pass it either.
        double exact = Math.Pow(10, ceilingDb / 20.0);
        float ceiling = (float)exact;
        if (ceiling > exact)
            ceiling = MathF.BitDecrement(ceiling);
        Run(interleaved, ceiling);
    }

    /// <summary><c>filter_frame</c>, with the names of the C beside those that were changed.</summary>
    internal void Run(Span<float> interleaved, double limit)
    {
        double release = rate * (releaseMs / 1000.0);
        double lowest = 1;

        for (; interleaved.Length >= channels; interleaved = interleaved[channels..])
        {
            Span<float> frame = interleaved[..channels];
            double peak = 0;

            for (int c = 0; c < frame.Length; c++)
            {
                double sample = float.IsFinite(frame[c]) ? frame[c] : 0;
                buffer[position + c] = sample;
                peak = Math.Max(peak, Math.Abs(sample));
            }

            if (peak > limit)
                Foresee(peak, limit, release);

            int oldest = position + channels;
            if (oldest >= bufferSize)
                oldest = 0;

            gain += delta;                                            // s->att += s->delta
            lowest = Math.Min(lowest, gain);
            for (int c = 0; c < frame.Length; c++)
                frame[c] = (float)Math.Clamp(buffer[oldest + c] * gain, -limit, limit);

            // The peak it was turning down for is the one just played: on to the next.
            if (oldest == nextPosition[nextIndex])
            {
                delta = nextDelta[nextIndex];
                gain = limit / PeakAt(oldest);

                nextCount--;
                nextPosition[nextIndex] = -1;
                nextIndex = (nextIndex + 1) % bufferSize;
            }

            if (gain > 1)
            {
                gain = 1;
                delta = 0;
                nextIndex = 0;
                nextCount = 0;
                nextPosition[0] = -1;
            }

            if (gain <= 0)
            {
                gain = 0.0000000000001;
                delta = (1 - gain) / release;
            }

            if (gain != 1 && 1 - gain < 0.0000000000001)
                gain = 1;

            if (delta != 0 && Math.Abs(delta) < 0.00000000000001)
                delta = 0;

            position = oldest;
        }

        GainReductionDb = lowest >= 1 ? 0 : (float)(20 * Math.Log10(Math.Max(lowest, 1e-13)));
    }

    /// <summary>Works a peak that has just come in into the plan.</summary>
    private void Foresee(double peak, double limit, double release)
    {
        double needed = limit / peak;
        double back = (1 - needed) / release;                         // get_rdelta, without asc
        double down = (needed - gain) / bufferSize * channels;

        // Steeper than what is under way, so nothing planned so far matters.
        if (down < delta)
        {
            delta = down;
            nextPosition[0] = position;
            nextPosition[1] = -1;
            nextDelta[0] = back;
            nextCount = 1;
            nextIndex = 0;
            return;
        }

        // Otherwise it follows the first planned peak from which the way to it is steeper than
        // the way that peak would have gone.
        for (int i = nextIndex; i < nextIndex + nextCount; i++)
        {
            int at = i % bufferSize;
            double earlier = nextPosition[at] >= 0 ? PeakAt(nextPosition[at]) : 0;
            int apart = (bufferSize - nextPosition[at] + position) % bufferSize / channels;
            double between = (needed - limit / earlier) / apart;

            if (between < nextDelta[at])
            {
                nextDelta[at] = between;
                nextCount = i - nextIndex + 1;
                nextPosition[(nextIndex + nextCount) % bufferSize] = position;
                nextDelta[(nextIndex + nextCount) % bufferSize] = back;
                nextPosition[(nextIndex + nextCount + 1) % bufferSize] = -1;
                nextCount++;
                return;
            }
        }
    }

    private double PeakAt(int start)
    {
        double peak = 0;
        foreach (double sample in buffer.AsSpan(start, channels))
            peak = Math.Max(peak, Math.Abs(sample));
        return peak;
    }
}
