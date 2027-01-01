using System;

namespace MediaKernel.Core.Audio;

/// <summary>
/// Takes the middle out of long pauses in speech, for <see cref="TrackQueue.LongestPause"/>.
/// </summary>
/// <remarks>
/// <para>
/// WHAT A PAUSE IS DEPENDS ON THE RECORDING. Of four audiobooks measured, the pauses of two lay at
/// -70 dB, those of another at -48, and the last had something playing at -33 all through. So there
/// is no level for silence here: it is what stays within 15 dB of the quietest moment of the last
/// seconds, and at least 22 dB under the voice. Where the background is too loud to tell them
/// apart nothing is taken out, since a lost word is worse than a long pause.
/// </para>
/// <para>
/// THE ENDS STAY. Half of the time that is left comes from before the cut and half from after it,
/// because words fade out and begin more softly than that. The two are blended over ten
/// milliseconds. Everything else comes out as it went in.
/// </para>
/// </remarks>
internal sealed class PauseShortener
{
    private const double OverBackground = 15, UnderVoice = 22, AlwaysSilent = -60;
    private const double VoiceFallPerSecond = 2;

    private readonly int channels;
    private readonly int block;                     // Ten milliseconds, in frames.
    private readonly float[] partial;               // A block not yet complete.
    private int partialFrames;

    private readonly int lead;                      // Frames left after the sound, and before it.
    private readonly int tail;
    private readonly float[] ring;                    // The last of a pause that has gone on too long.
    private int ringStart;
    private int ringFrames;
    private readonly float[] cut;                   // What followed the lead, to blend out of.
    private long quiet;                             // Frames of silence so far.
    private long dropped;

    private float[] output;
    private int produced;

    // The quietest tenth of a second in each of the last eight seconds, and the level of the voice.
    private readonly double[] floors = new double[8];
    private int floorAt;
    private int floorBlocks;
    private double tenth;
    private int tenthBlocks;
    private double voice = -100;

    public PauseShortener(int sampleRate, int channelCount, TimeSpan longest)
    {
        channels = channelCount;
        block = Math.Max(1, sampleRate / 100);
        partial = new float[block * channels];
        cut = new float[block * channels];

        // Whole blocks, and the tail at least the one that is blended.
        Longest = longest;
        lead = Math.Max(1, (int)(longest.TotalSeconds * 50)) * block;
        tail = lead;
        ring = new float[tail * channels];
        output = new float[(tail + 8 * block) * channels];
    }

    /// <summary>The setting this was made for.</summary>
    public TimeSpan Longest { get; }

    /// <summary>Frames taken in that have been neither given out nor yet reported as left out.</summary>
    public long HeldFrames => partialFrames + ringFrames + dropped;

    /// <summary>
    /// Takes in as much as it can before a cut is reached and gives out what that comes to, valid
    /// until the next call. Call it until everything has been taken.
    /// </summary>
    /// <param name="interleaved">What comes next. Moved on past what was taken.</param>
    /// <param name="leftOut">How many frames were left out just before what is given out.</param>
    public Span<float> Process(ref ReadOnlySpan<float> interleaved, out long leftOut)
    {
        produced = 0;
        leftOut = 0;

        while (!interleaved.IsEmpty)
        {
            int take = Math.Min(interleaved.Length, (block - partialFrames) * channels);

            bool completes = partialFrames * channels + take == partial.Length;
            interleaved[..take].CopyTo(partial.AsSpan(partialFrames * channels));

            if (completes)
            {
                bool silent = IsSilent(partial);
                if (!silent && dropped > 0 && produced > 0)
                {
                    // What follows a cut is a piece of its own, so that who counts can tell where
                    // the cut was. This block is taken next time, and has been judged.
                    pendingLoud = true;
                    return Given();
                }

                partialFrames = 0;
                interleaved = interleaved[take..];
                if (silent)
                    Silence();
                else
                    leftOut += Sound();
                continue;
            }

            partialFrames += take / channels;
            interleaved = interleaved[take..];
        }

        return Given();
    }

    private bool pendingLoud;

    private Span<float> Given() => output.AsSpan(0, produced * channels);

    private void Silence()
    {
        quiet += block;
        if (quiet <= lead)
        {
            Give(partial);
            return;
        }

        if (quiet == lead + block)
            partial.CopyTo(cut, 0);

        // Into the ring, and the oldest out of it.
        if (ringFrames == tail)
        {
            ringStart = (ringStart + block) % tail;
            ringFrames -= block;
            dropped += block;
        }
        partial.CopyTo(ring, (ringStart + ringFrames) % tail * channels);
        ringFrames += block;
    }

    /// <summary>A block with sound in it: the end of any pause, and then the block.</summary>
    private long Sound()
    {
        long left = GiveRing();
        Give(partial);
        quiet = 0;
        return left;
    }

    private long GiveRing()
    {
        if (dropped > 0)
        {
            Span<float> first = ring.AsSpan(ringStart * channels, block * channels);
            for (int i = 0; i < first.Length; i++)
            {
                double into = (i / channels + 1.0) / (block + 1) * Math.PI / 2;
                first[i] = (float)(cut[i] * Math.Cos(into) + first[i] * Math.Sin(into));
            }
        }

        int run = Math.Min(ringFrames, tail - ringStart);
        Give(ring.AsSpan(ringStart * channels, run * channels));
        Give(ring.AsSpan(0, (ringFrames - run) * channels));

        long left = dropped;
        dropped = 0;
        ringStart = ringFrames = 0;
        return left;
    }

    /// <summary>Gives out the rest, for the end or when this is switched off.</summary>
    public Span<float> Drain(out long leftOut)
    {
        produced = 0;
        leftOut = GiveRing();
        Give(partial.AsSpan(0, partialFrames * channels));
        partialFrames = 0;
        quiet = 0;
        return Given();
    }

    /// <summary>Forgets the sound inside, for a seek. What it knows of the recording stays.</summary>
    public void Reset()
    {
        partialFrames = ringStart = ringFrames = 0;
        quiet = dropped = 0;
        pendingLoud = false;
    }

    private void Give(ReadOnlySpan<float> samples)
    {
        int at = produced * channels;
        if (at + samples.Length > output.Length)
            Array.Resize(ref output, Math.Max(at + samples.Length, output.Length * 2));
        samples.CopyTo(output.AsSpan(at));
        produced += samples.Length / channels;
    }

    private bool IsSilent(ReadOnlySpan<float> samples)
    {
        if (pendingLoud)
        {
            pendingLoud = false;
            return false;
        }

        double power = 0;
        foreach (float sample in samples)
            power += (double)sample * sample;
        power /= samples.Length;
        if (!double.IsFinite(power))
            return false;

        double level = Decibels(power);

        // The background and the voice, from tenths of a second: a click is neither.
        tenth += power;
        if (++tenthBlocks == 10)
        {
            double loudness = Decibels(tenth / 10);
            voice = Math.Max(loudness, voice - VoiceFallPerSecond / 10);
            floors[floorAt] = floorBlocks == 0 ? loudness : Math.Min(floors[floorAt], loudness);
            if (++floorBlocks == 10)
            {
                floorBlocks = 0;
                floorAt = (floorAt + 1) % floors.Length;
            }
            tenth = 0;
            tenthBlocks = 0;
        }

        double background = double.MaxValue;
        foreach (double floor in floors)
            background = Math.Min(background, floor);

        return level < Math.Max(AlwaysSilent, Math.Min(background + OverBackground, voice - UnderVoice));
    }

    private static double Decibels(double power) => 10 * Math.Log10(power + 1e-12);
}
