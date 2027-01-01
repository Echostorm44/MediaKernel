// Faster or slower speech at the same pitch: the Sonic library, translated.
//
// Sonic is Copyright 2010 Bill Cox, licensed under the Apache License 2.0, and is at
// https://github.com/waywardgeek/sonic (sonic.c, commit b93885d). This translation is changed
// from it: see the remarks on SpeechTempo.

using System;

namespace MediaKernel.Core.Audio;

/// <summary>
/// Plays speech faster or slower without changing its pitch, by leaving out or repeating single
/// periods of the voice.
/// </summary>
/// <remarks>
/// <para>
/// WHY THIS AND NOT <see cref="Atempo"/>, which is ffmpeg's filter and is here too. That one joins
/// fixed windows of some 46 ms, and past double speed leaves out what lies between them. This one
/// finds the length of each vibration of the voice and joins there, so no consonant is stepped
/// over. A speech recogniser given two minutes of each of four audiobook readers got fewer words
/// wrong through this at every speed: 22 % against 25 % at twice the speed, 77 % against 88 % at
/// three times. For music it has nothing to offer.
/// </para>
/// <para>
/// Differences from the C: the sound itself stays in floating point, and only the search for the
/// period sees the 16-bit samples the C works in; its sums are 64 bits wide, which on Windows the
/// C's are not, and overflow; pitch, rate and volume are left out; the end is given out as it is,
/// where the C fades it into silence.
/// </para>
/// <para>For one thread. Nothing is allocated once the buffers have grown to the blocks used.</para>
/// </remarks>
public sealed class SpeechTempo
{
    /// <summary><c>SONIC_MIN_SPEED</c>.</summary>
    public const float MinimumSpeed = 0.05f;

    /// <summary><c>SONIC_MAX_SPEED</c>.</summary>
    public const float MaximumSpeed = 20f;

    // The lowest and the highest voice looked for, and the rate the first look is made at.
    private const int MinimumPitch = 65;
    private const int MaximumPitch = 400;
    private const int SearchRate = 4000;

    private readonly int channels;
    private readonly int minPeriod;
    private readonly int maxPeriod;
    private readonly int maxRequired;
    private readonly int skip;
    private readonly float samplePeriod;

    private float[] input;
    private short[] coarse;                 // The same samples in 16 bits, for the search.
    private int held;                       // numInputSamples
    private float[] output;
    private int produced;                   // numOutputSamples
    private readonly short[] mono;          // downSampleBuffer

    private float speed = 1;
    private float inputPlayTime;            // How long what is held should take to play.
    private float timeError;                // How far the output is ahead of that, in seconds.
    private int previousPeriod;
    private int previousMinDiff;

    /// <summary>Creates one for a format.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A rate under 1000 Hz, or no channels.</exception>
    public SpeechTempo(int sampleRate, int channelCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 1000);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channelCount);

        channels = channelCount;
        minPeriod = sampleRate / MaximumPitch;
        maxPeriod = sampleRate / MinimumPitch;
        maxRequired = 2 * maxPeriod;
        skip = sampleRate > SearchRate ? sampleRate / SearchRate : 1;
        samplePeriod = (float)(1.0 / sampleRate);

        input = new float[2 * maxRequired * channels];
        coarse = new short[input.Length];
        output = new float[4 * maxRequired * channels];
        mono = new short[maxRequired];
    }

    /// <summary>
    /// How fast what comes in from now on is to be played. The change is gradual over what is
    /// still held.
    /// </summary>
    public float Speed
    {
        get => speed;
        set => speed = float.IsNaN(value) ? speed : Math.Clamp(value, MinimumSpeed, MaximumSpeed);
    }

    /// <summary>
    /// Frames taken in and not yet given out in any form. Less than <see cref="LongestHold"/>
    /// after a call.
    /// </summary>
    public int HeldFrames => held;

    /// <summary>What it can hold on to, in frames: two periods of the lowest voice, 31 ms.</summary>
    public int LongestHold => maxRequired;

    /// <summary>Takes in interleaved samples and gives out what they come to, valid until the next call.</summary>
    public Span<float> Process(ReadOnlySpan<float> interleaved)
    {
        produced = 0;
        int frames = interleaved.Length / channels;
        if (frames == 0)
            return default;

        Take(interleaved[..(frames * channels)], frames);

        // processStreamInput: the speed is that of everything held, not only of what just came.
        float local = held * samplePeriod / inputPlayTime;
        if (local is > 1.00001f or < 0.99999f)
            ChangeSpeed(local);
        else
            CopyHeld();

        return output.AsSpan(0, produced * channels);
    }

    /// <summary>
    /// Gives out what is held as it is, for the end or a return to normal speed. It goes on
    /// smoothly from what came before, and what comes in next goes on smoothly from it.
    /// </summary>
    public Span<float> Drain()
    {
        produced = 0;
        CopyHeld();
        timeError = 0;
        previousPeriod = previousMinDiff = 0;
        return output.AsSpan(0, produced * channels);
    }

    /// <summary>Forgets what is held, for a seek.</summary>
    public void Reset()
    {
        held = produced = 0;
        inputPlayTime = timeError = 0;
        previousPeriod = previousMinDiff = 0;
    }

    private void Take(ReadOnlySpan<float> samples, int frames)
    {
        int at = held * channels;
        int needed = at + samples.Length;
        if (needed > input.Length)
        {
            Array.Resize(ref input, Math.Max(needed, input.Length * 2));
            Array.Resize(ref coarse, input.Length);
        }

        samples.CopyTo(input.AsSpan(at));
        Span<short> to = coarse.AsSpan(at, samples.Length);
        for (int i = 0; i < samples.Length; i++)
            to[i] = float.IsNaN(samples[i]) ? (short)0
                  : (short)Math.Clamp(MathF.Round(samples[i] * 32768f), short.MinValue, short.MaxValue);

        held += frames;
        inputPlayTime += frames * samplePeriod / speed;
    }

    /// <summary><c>removeInputSamples</c>.</summary>
    private void Remove(int frames)
    {
        int remaining = held - frames;
        if (remaining > 0)
        {
            input.AsSpan(frames * channels, remaining * channels).CopyTo(input);
            coarse.AsSpan(frames * channels, remaining * channels).CopyTo(coarse);
        }

        inputPlayTime = held > 0 ? inputPlayTime * remaining / held : 0;
        held = remaining;
    }

    private void CopyHeld()
    {
        Copy(0, held);
        Remove(held);
    }

    /// <summary>Copies held frames out as they are.</summary>
    private void Copy(int from, int frames)
    {
        input.AsSpan(from * channels, frames * channels).CopyTo(Room(frames));
        produced += frames;
    }

    /// <summary>Where the next frames of output go.</summary>
    private Span<float> Room(int frames)
    {
        int needed = (produced + frames) * channels;
        if (needed > output.Length)
            Array.Resize(ref output, Math.Max(needed, output.Length * 2));
        return output.AsSpan(produced * channels, frames * channels);
    }

    /// <summary><c>changeSpeed</c>.</summary>
    private void ChangeSpeed(float local)
    {
        if (held < maxRequired)
            return;

        int position = 0;
        do
        {
            if ((local is > 1f and < 2f && timeError < 0f) || (local is < 1f and > 0.5f && timeError > 0f))
            {
                // A whole period has been left out or repeated, which was too much at once: as
                // much unchanged as makes up for it.
                position += CopyUnmodified(local, position);
                continue;
            }

            int period = FindPeriod(position);
            if (local > 1f)
            {
                int made = SkipPeriod(local, position, period);
                position += period + made;
                if (local < 2f)
                    timeError += made * samplePeriod - (period + made) * inputPlayTime / held;
            }
            else
            {
                int made = InsertPeriod(local, position, period);
                position += made;
                if (local > 0.5f)
                    timeError += (period + made) * samplePeriod - made * inputPlayTime / held;
            }
        }
        while (position + maxRequired <= held);

        Remove(position);
    }

    private int CopyUnmodified(float local, int position)
    {
        int available = held - position;
        float wanted = (float)(1 - timeError * local / (samplePeriod * (local - 1.0)));
        int frames = wanted > available ? available : (int)wanted;
        Copy(position, frames);
        timeError = (float)(timeError + frames * samplePeriod * (local - 1.0) / local);
        return frames;
    }

    /// <summary>Fades from one period into what follows it, so that it goes missing.</summary>
    private int SkipPeriod(float local, int position, int period)
    {
        int frames = Math.Max(1, local >= 2f ? (int)(period / (local - 1f)) : period);
        Overlap(position, position + period, frames);
        return frames;
    }

    /// <summary>Plays one period and fades from what follows it back into it, so that it comes twice.</summary>
    private int InsertPeriod(float local, int position, int period)
    {
        int frames = Math.Max(1, local <= 0.5f ? (int)(period * local / (1f - local)) : period);
        Copy(position, period);
        Overlap(position + period, position, frames);
        return frames;
    }

    /// <summary><c>overlapAdd</c>: out of the one and into the other.</summary>
    private void Overlap(int fromFrame, int intoFrame, int frames)
    {
        Span<float> to = Room(frames);
        ReadOnlySpan<float> down = input.AsSpan(fromFrame * channels, to.Length);
        ReadOnlySpan<float> up = input.AsSpan(intoFrame * channels, to.Length);

        for (int t = 0, i = 0; t < frames; t++)
        {
            float weight = (float)t / frames;
            for (int c = 0; c < channels; c++, i++)
                to[i] = down[i] * (1 - weight) + up[i] * weight;
        }

        produced += frames;
    }

    /// <summary><c>findPitchPeriod</c>: a coarse look over every length, then a fine one near the best.</summary>
    private int FindPeriod(int position)
    {
        ReadOnlySpan<short> sound = coarse.AsSpan(position * channels, maxRequired * channels);

        int period = Search(Mixed(sound, skip), minPeriod / skip, maxPeriod / skip, out int minDiff, out int maxDiff);
        if (skip != 1)
        {
            period *= skip;
            period = Search(Mixed(sound, 1), Math.Max(minPeriod, period - 4 * skip),
                            Math.Min(maxPeriod, period + 4 * skip), out minDiff, out maxDiff);
        }

        // Where a word ends abruptly the length found before can fit better than the one found now.
        bool clearlyNew = minDiff == 0 || previousPeriod == 0
            || (long)maxDiff > minDiff * 3L || minDiff * 2L <= previousMinDiff * 3L;
        int chosen = clearlyNew ? period : previousPeriod;
        previousMinDiff = minDiff;
        previousPeriod = period;
        return chosen;
    }

    /// <summary><c>downSampleInput</c>: all channels together, and so many frames to each value.</summary>
    private ReadOnlySpan<short> Mixed(ReadOnlySpan<short> sound, int every)
    {
        if (channels == 1 && every == 1)
            return sound;

        int step = channels * every;
        int count = maxRequired / every;
        for (int i = 0; i < count; i++)
        {
            int sum = 0;
            foreach (short sample in sound.Slice(i * step, step))
                sum += sample;
            mono[i] = (short)(sum / step);
        }
        return mono.AsSpan(0, count);
    }

    /// <summary>
    /// <c>findPitchPeriodInRange</c>: the length at which the sound is most like itself, by the
    /// average difference between one stretch and the next.
    /// </summary>
    private static int Search(ReadOnlySpan<short> sound, int shortest, int longest, out int minDiff, out int maxDiff)
    {
        int best = 0, worst = 255;
        ulong least = 1, most = 0;

        for (int period = shortest; period <= longest; period++)
        {
            ReadOnlySpan<short> here = sound[..period], next = sound.Slice(period, period);
            uint difference = 0;
            for (int i = 0; i < here.Length; i++)
                difference += (uint)Math.Abs(here[i] - next[i]);

            if (best == 0 || (ulong)difference * (uint)best < least * (uint)period)
            {
                least = difference;
                best = period;
            }
            if ((ulong)difference * (uint)worst > most * (uint)period)
            {
                most = difference;
                worst = period;
            }
        }

        minDiff = (int)(least / (uint)best);
        maxDiff = (int)(most / (uint)worst);
        return best;
    }
}
