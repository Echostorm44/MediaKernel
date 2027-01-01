// Translated from Chromaprint's chroma.cpp, chroma_filter.cpp, chroma_normalizer.h and the
// helpers in utils.h.
//
// WHAT THIS STAGE DOES, AND WHY IT IS WHAT MAKES A FINGERPRINT A FINGERPRINT
//
// The transform gives 2049 energy values per frame. This folds them into TWELVE - one per pitch
// class, so every A is counted together whichever octave it was played in. That is the step that
// makes the result survive a different encoder, a different bitrate and a different volume,
// and it is also the step that throws away almost everything: twelve numbers every 124
// milliseconds is about 97 bits per second before quantisation.
//
// Three operations in order, each with a reason:
//
//   Chroma            fold the spectrum into twelve bands by pitch class
//   ChromaFilter      smooth over five frames, so one loud transient does not dominate
//   ChromaNormalizer  divide by the euclidean norm, so loudness drops out entirely
//
// The normaliser is the one with a cliff in it: below a norm of 0.01 it does not scale the
// vector, it ZEROES it. That is how silence becomes a run of identical subfingerprints rather
// than amplified noise, and it is why a fingerprint of a silent track is not garbage.

using System;

namespace MediaKernel.Core.Fingerprinting;

/// <summary>
/// The spectrum-to-chroma stage: twelve pitch classes, smoothed and normalised.
/// </summary>
internal static class ChromaprintChroma
{
    /// <summary>`NUM_BANDS`.</summary>
    internal const int Bands = 12;

    /// <summary>
    /// `MIN_FREQ` and `MAX_FREQ` from fingerprinter.cpp - not from the configuration, which is
    /// where they look like they ought to live.
    /// </summary>
    internal const int MinFrequency = 28;

    /// <summary>See <see cref="MinFrequency"/>.</summary>
    internal const int MaxFrequency = 3520;

    /// <summary>`IndexToFreq`.</summary>
    internal static double IndexToFreq(int i, int frameSize, int sampleRate)
        => (double)i * sampleRate / frameSize;

    /// <summary>
    /// `FreqToIndex`: ROUNDS, and the C has its own round() for platforms without one.
    /// </summary>
    /// <remarks>
    /// Rounding rather than truncating moves the band edges by up to one bin, and a bin at
    /// 11025Hz over 4096 points is 2.7Hz. It matters at the bottom edge, where the first bin
    /// included decides how much of the lowest note's energy is counted at all.
    /// </remarks>
    internal static int FreqToIndex(double freq, int frameSize, int sampleRate)
        => (int)Math.Round(frameSize * freq / sampleRate, MidpointRounding.AwayFromZero);

    /// <summary>
    /// `FreqToOctave`, with the C's default base of 440/16 = 27.5Hz - the A three octaves below
    /// concert pitch.
    /// </summary>
    private static double FreqToOctave(double freq) => Math.Log(freq / (440.0 / 16.0)) / Math.Log(2.0);

    /// <summary>
    /// `Chroma::PrepareNotes`: which of the twelve bands each FFT bin belongs to.
    /// </summary>
    /// <remarks>
    /// The note index is <c>12 * (octave - floor(octave))</c> stored into a <c>char</c>, so it is
    /// TRUNCATED rather than rounded - a bin 0.99 of the way to the next note still counts
    /// wholly as the lower one. The fractional part is kept because the interpolating branch of
    /// `Chroma::Consume` uses it; no shipped configuration enables that branch.
    /// </remarks>
    internal static void PrepareNotes(int frameSize, int sampleRate,
                                      out int[] notes, out double[] notesFraction,
                                      out int minIndex, out int maxIndex)
    {
        notes = new int[frameSize];
        notesFraction = new double[frameSize];

        minIndex = Math.Max(1, FreqToIndex(MinFrequency, frameSize, sampleRate));
        maxIndex = Math.Min(frameSize / 2, FreqToIndex(MaxFrequency, frameSize, sampleRate));

        for (int i = minIndex; i < maxIndex; i++)
        {
            double freq = IndexToFreq(i, frameSize, sampleRate);
            double octave = FreqToOctave(freq);
            double note = Bands * (octave - Math.Floor(octave));

            notes[i] = (int)note;
            notesFraction[i] = note - notes[i];
        }
    }

    /// <summary>
    /// `Chroma::Consume`: sum each bin's energy into its band.
    /// </summary>
    /// <remarks>
    /// The interpolating branch is translated but unreachable from any configuration this
    /// project uses: TEST1 through TEST5 all call <c>set_interpolate(false)</c> and the line that
    /// would turn it on in Chromaprint's own constructor is commented out in the C. It is here so
    /// that the file is a translation of the function rather than of the half of it that runs.
    /// </remarks>
    internal static void Consume(ReadOnlySpan<double> spectrum, int[] notes,
                                 double[] notesFraction, int minIndex, int maxIndex,
                                 bool interpolate, Span<double> features)
    {
        features.Clear();

        for (int i = minIndex; i < maxIndex; i++)
        {
            int note = notes[i];
            double energy = spectrum[i];

            if (interpolate)
            {
                int note2 = note;
                double a = 1.0;

                if (notesFraction[i] < 0.5)
                {
                    note2 = (note + Bands - 1) % Bands;
                    a = 0.5 + notesFraction[i];
                }

                if (notesFraction[i] > 0.5)
                {
                    note2 = (note + 1) % Bands;
                    a = 1.5 - notesFraction[i];
                }

                features[note] += energy * a;
                features[note2] += energy * (1.0 - a);
            }
            else
            {
                features[note] += energy;
            }
        }
    }

    /// <summary>`EuclideanNorm`: zero when the sum of squares is not positive.</summary>
    internal static double EuclideanNorm(ReadOnlySpan<double> values)
    {
        double squares = 0;

        foreach (double value in values)
            squares += value * value;

        return squares > 0 ? Math.Sqrt(squares) : 0;
    }

    /// <summary>
    /// `NormalizeVector` with the euclidean norm and the C's threshold of 0.01.
    /// </summary>
    /// <remarks>
    /// THE THRESHOLD IS A CLIFF, NOT A FLOOR. Below it the vector is filled with zeroes rather
    /// than scaled, so quiet passages produce a constant fingerprint instead of amplified noise.
    /// Treating it as "divide by at least 0.01" would make silence the loudest thing in the
    /// track and every fingerprint over it meaningless.
    /// </remarks>
    internal static void Normalize(Span<double> features)
    {
        const double threshold = 0.01;

        double norm = EuclideanNorm(features);

        if (norm < threshold)
        {
            features.Clear();
            return;
        }

        for (int i = 0; i < features.Length; i++)
            features[i] /= norm;
    }
}

/// <summary>
/// `ChromaFilter`: a moving average over five frames of chroma.
/// </summary>
/// <remarks>
/// <para>
/// The coefficients are <c>{ 0.25, 0.75, 1.0, 0.75, 0.25 }</c> - unnormalised, so the output is
/// three times the scale of the input, which does not matter because the normaliser runs next.
/// </para>
/// <para>
/// THE FIRST FOUR FRAMES PRODUCE NOTHING, and that is where a fingerprint's alignment comes
/// from. A reader that emitted a smoothed frame straight away would produce a fingerprint of the
/// right length, offset by four frames - half a second - against every reference in the world.
/// </para>
/// <para>
/// The ring buffer is eight deep for a five-tap filter, which is the C's own choice; the modulo
/// arithmetic is translated rather than tidied because the buffer's depth and the offset
/// arithmetic have to agree and eight is what they agree on.
/// </para>
/// </remarks>
internal sealed class ChromaprintChromaFilter
{
    private const int BufferDepth = 8;

    private readonly double[] coefficients;
    private readonly double[,] buffer = new double[BufferDepth, ChromaprintChroma.Bands];
    private readonly double[] result = new double[ChromaprintChroma.Bands];

    private int offset;
    private int size = 1;

    internal ChromaprintChromaFilter(double[] coefficients) => this.coefficients = coefficients;

    /// <summary>`Reset`.</summary>
    internal void Reset()
    {
        size = 1;
        offset = 0;
    }

    /// <summary>
    /// `ChromaFilter::Consume`. Returns false while the filter is still filling, which is the
    /// first four frames for a five-tap filter.
    /// </summary>
    internal bool TryConsume(ReadOnlySpan<double> features, out double[] filtered)
    {
        for (int i = 0; i < ChromaprintChroma.Bands; i++)
            buffer[offset, i] = features[i];

        offset = (offset + 1) % BufferDepth;

        if (size < coefficients.Length)
        {
            size++;
            filtered = result;
            return false;
        }

        int start = (offset + BufferDepth - coefficients.Length) % BufferDepth;

        Array.Clear(result);

        for (int i = 0; i < ChromaprintChroma.Bands; i++)
        {
            for (int j = 0; j < coefficients.Length; j++)
                result[i] += buffer[(start + j) % BufferDepth, i] * coefficients[j];
        }

        filtered = result;
        return true;
    }
}
