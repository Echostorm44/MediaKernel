// Chromaprint, the acoustic fingerprint AcoustID matches on. Translated from Chromaprint's own
// source - fingerprinter.cpp, audio_processor.cpp, audio/audio_slicer.h, fft.cpp and
// fft_lib_avtx.cpp - with the chroma stage in ChromaprintChroma.cs and the classifiers and their
// tables in ChromaprintClassifiers.cs.
//
// THERE IS AN EXACT ORACLE FOR THIS, WHICH THE PLAN SAID THERE WAS NOT
//
// The project plan recorded Stage 9 as blocked: `fpcalc` is not installed, so there is no
// reference, so do not start. `fpcalc` is still not installed. But the ffmpeg in this tree is
// built `--enable-chromaprint` and carries the `chromaprint` muxer, which IS the Chromaprint
// library, in process - and `-fp_format raw` writes the raw 32-bit subfingerprint array rather
// than a base64 string. So the comparison is a byte comparison against the reference
// implementation itself, which is a better oracle than `fpcalc` would have been.
//
// WHY A BIT-EXACT MATCH IS PLAUSIBLE AT ALL, AND WHERE IT COULD STILL FAIL
//
// Chromaprint can be built against six different FFT backends - avtx, avfft, fftw3, fftw3f,
// vdsp, kissfft - and which one a given build used is NOT observable from outside. They agree
// mathematically and differ in the last bits of float rounding. That matters here because the
// quantiser thresholds in ChromaprintClassifiers.cs are fixed numbers: a value that lands within
// rounding distance of one can be quantised differently, flipping two bits of one subfingerprint.
//
// This uses `TxRdft`, which is this project's translation of ffmpeg's `av_tx` `AV_TX_FLOAT_RDFT`
// - the same code Chromaprint's `avtx` backend calls. So if the build used that backend the
// transform is not merely equivalent but identical, and everything downstream is double
// arithmetic that follows deterministically. If it used another backend, the gate will say how
// often the difference reaches the output instead of this comment guessing.
//
// Input at any rate but 11025Hz goes through ChromaprintResampler.cs, which is the library's own
// resampler: a better one would give other fingerprints than those in AcoustID's database.

using System;
using System.Collections.Generic;
using MediaKernel.Core.Dsp.Tx;

namespace MediaKernel.Core.Fingerprinting;

/// <summary>Which classifier table to use, which is Chromaprint's algorithm number.</summary>
public enum ChromaprintAlgorithm
{
    /// <summary>`CHROMAPRINT_ALGORITHM_TEST1`.</summary>
    Test1 = 0,

    /// <summary>
    /// `CHROMAPRINT_ALGORITHM_TEST2`, which the header also defines as
    /// `CHROMAPRINT_ALGORITHM_DEFAULT` and which is what ffmpeg's muxer uses.
    /// </summary>
    Test2 = 1,
}

/// <summary>
/// Computes a Chromaprint acoustic fingerprint, as AcoustID matches on.
/// </summary>
public static partial class ChromaprintFingerprinter
{
    /// <summary>`DEFAULT_SAMPLE_RATE`: the only rate the algorithm runs at.</summary>
    public const int SampleRate = 11025;

    /// <summary>`kDefaultFrameSize`.</summary>
    private const int FrameSize = 4096;

    /// <summary>
    /// `kDefaultFrameOverlap` is <c>FrameSize - FrameSize / 3</c>, so the window advances by
    /// <c>FrameSize / 3</c> - 1365 samples, about 124 milliseconds.
    /// </summary>
    private const int FrameIncrement = FrameSize / 3;

    /// <summary>`kChromaFilterCoefficients`, unnormalised as the C leaves them.</summary>
    private static readonly double[] FilterCoefficients = [0.25, 0.75, 1.0, 0.75, 0.25];

    /// <summary>
    /// The fingerprint of interleaved 16-bit samples.
    /// </summary>
    /// <param name="samples">
    /// Interleaved signed 16-bit samples. Mixed down to mono here, exactly as
    /// `AudioProcessor::Load` does it.
    /// </param>
    /// <param name="channels">1, 2 or more.</param>
    /// <param name="sampleRate">
    /// Any above 1000. Sound at another rate than <see cref="SampleRate"/> is resampled as
    /// Chromaprint does it.
    /// </param>
    /// <param name="algorithm">Which classifier table. The default matches ffmpeg's.</param>
    /// <returns>
    /// The raw subfingerprints, in order - the same array `chromaprint_get_raw_fingerprint`
    /// returns and the same bytes `-f chromaprint -fp_format raw` writes, little-endian.
    /// </returns>
    public static uint[] Compute(ReadOnlySpan<short> samples, int channels, int sampleRate,
                                 ChromaprintAlgorithm algorithm = ChromaprintAlgorithm.Test2)
    {
        // `kMinSampleRate` in audio_processor.cpp, and the C refuses at or below it rather than
        // below it.
        if (sampleRate <= 1000)
        {
            throw new ArgumentOutOfRangeException(
                nameof(sampleRate), sampleRate,
                "Chromaprint refuses a sample rate of 1000Hz or less, and so does this.");
        }

        if (channels < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(channels), channels,
                                                  "Audio has at least one channel.");
        }

        ChromaprintClassifier[] classifiers = ClassifiersOf(algorithm);
        var chain = new Chain(sampleRate, classifiers);

        if (channels == 1)
        {
            chain.Feed(samples);
            return chain.Finish();
        }

        // Mixed a piece at a time, so that this needs no second copy of the sound.
        var mono = new short[FrameSize];
        for (int frames = samples.Length / channels; frames > 0;)
        {
            int now = Math.Min(frames, mono.Length);
            ToMono(samples[..(now * channels)], channels, mono);
            chain.Feed(mono.AsSpan(0, now));
            samples = samples[(now * channels)..];
            frames -= now;
        }

        return chain.Finish();
    }

    private static ChromaprintClassifier[] ClassifiersOf(ChromaprintAlgorithm algorithm) => algorithm switch
    {
        ChromaprintAlgorithm.Test1 => ChromaprintClassifiers.Test1,
        ChromaprintAlgorithm.Test2 => ChromaprintClassifiers.Test2,

        _ => throw new ArgumentOutOfRangeException(
            nameof(algorithm), algorithm,
            "Only the two classifier tables this project carries can be used. Chromaprint " +
            "defines five; the other three are not transcribed, and guessing them would " +
            "produce fingerprints that match nothing."),
    };

    /// <summary>
    /// `AudioProcessor::LoadMono` / `LoadStereo` / `LoadMultiChannel`.
    /// </summary>
    /// <remarks>
    /// Stereo is <c>(l + r) / 2</c> and more channels are the sum over the count, both in
    /// INTEGER arithmetic truncating toward zero. C# and C++ truncate integer division the same
    /// way, so the expression is the translation; doing it in floating point and rounding would
    /// differ by one on half the samples and move the spectrum.
    /// </remarks>
    private static void ToMono(ReadOnlySpan<short> samples, int channels, Span<short> mono)
    {
        int frames = samples.Length / channels;
        if (channels == 1)
        {
            samples[..frames].CopyTo(mono);
            return;
        }

        if (channels == 2)
        {
            for (int i = 0; i < frames; i++)
                mono[i] = (short)((samples[2 * i] + samples[2 * i + 1]) / 2);

            return;
        }

        for (int i = 0; i < frames; i++)
        {
            int sum = 0;

            for (int c = 0; c < channels; c++)
                sum += samples[i * channels + c];

            mono[i] = (short)(sum / channels);
        }
    }

    /// <summary>
    /// `PrepareHammingWindow(m_window, m_window + frame_size, 1.0 / INT16_MAX)`.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The denominator is <c>size - 1</c>, which is the symmetric form of the window rather than
    /// the periodic one. The two differ by a fraction of a bin and both are called "Hamming";
    /// using the periodic form here would change every spectrum slightly.
    /// </para>
    /// <para>
    /// FLOAT, AND SCALED BY 1/32767. The scale is what turns 16-bit integers into roughly
    /// [-1, 1] before the transform, and the `avtx` and `kissfft` backends both hold the window
    /// in single precision - so the rounding of each coefficient is part of the reference's
    /// arithmetic and not an implementation detail to improve on.
    /// </para>
    /// </remarks>
    private static float[] PrepareHammingWindow(int size)
    {
        const double scale = 1.0 / short.MaxValue;
        var window = new float[size];

        for (int i = 0; i < size; i++)
            window[i] = (float)(scale * (0.54 - 0.46 * Math.Cos(i * 2.0 * Math.PI / (size - 1))));

        return window;
    }

    /// <summary>
    /// The chain, in the order `Fingerprinter`'s constructor builds it. Takes one channel in pieces
    /// of any size and keeps none of it beyond what the next frame needs.
    /// </summary>
    private sealed class Chain
    {
        private readonly ChromaprintClassifier[] classifiers;
        private readonly ChromaprintResampler? resampler;
        private readonly ChromaprintResampler.Consumer slice;
        private readonly float[] window = PrepareHammingWindow(FrameSize);
        private readonly TxRdft rdft = TxRdft.Create(FrameSize, inverse: false, scale: 1.0f);
        private readonly int[] notes;
        private readonly double[] notesFraction;
        private readonly int minIndex, maxIndex, maxFilterWidth;

        private readonly short[] frame = new short[FrameSize];
        private readonly float[] input = new float[FrameSize];
        private readonly float[] complex = new float[2 * (FrameSize / 2 + 1)];
        private readonly double[] spectrum = new double[FrameSize / 2 + 1];
        private readonly double[] features = new double[ChromaprintChroma.Bands];
        private readonly ChromaprintChromaFilter filter = new(FilterCoefficients);
        private readonly RollingIntegralImage image = new(256);
        private readonly List<uint> fingerprint = [];
        private int gathered;

        internal Chain(int sampleRate, ChromaprintClassifier[] classifiers)
        {
            this.classifiers = classifiers;
            slice = Slice;

            // `AudioProcessor::Resample`: at the target rate the C's resample context is null and the
            // samples pass straight through, so this is not an optimisation but the same branch.
            if (sampleRate != SampleRate)
                resampler = new ChromaprintResampler(SampleRate, sampleRate);

            ChromaprintChroma.PrepareNotes(FrameSize, SampleRate, out notes, out notesFraction,
                                           out minIndex, out maxIndex);
            maxFilterWidth = ChromaprintClassifiers.MaxFilterWidth(classifiers);
        }

        internal void Feed(ReadOnlySpan<short> mono)
        {
            if (resampler is null)
                Slice(mono);
            else
                resampler.Feed(mono, slice);
        }

        /// <summary>The fingerprint, once all the sound has been fed.</summary>
        internal uint[] Finish()
        {
            resampler?.Finish(slice);
            return fingerprint.ToArray();
        }

        /// <summary>
        /// `AudioSlicer::Process`: frames at offsets 0, 1365, 2730, and no partial frame at the end.
        /// </summary>
        private void Slice(ReadOnlySpan<short> samples)
        {
            while (samples.Length > 0)
            {
                int take = Math.Min(FrameSize - gathered, samples.Length);
                samples[..take].CopyTo(frame.AsSpan(gathered));
                samples = samples[take..];
                gathered += take;

                if (gathered < FrameSize)
                    return;

                ConsumeFrame();
                gathered = FrameSize - FrameIncrement;
                frame.AsSpan(FrameIncrement).CopyTo(frame);
            }
        }

        private void ConsumeFrame()
        {
            // FFTLib::Load - ApplyWindow, int16 against the float window.
            for (int i = 0; i < FrameSize; i++)
                input[i] = frame[i] * window[i];

            rdft.Transform(complex, input);

            // FFTLib::Compute - re*re + im*im.
            //
            // COMPUTED IN FLOAT AND STORED AS DOUBLE, which is what the C does and is not a
            // detail to tidy. `FFTFrame` is a vector<double> while `AVComplexFloat`'s members
            // are floats, so each product is rounded to single precision and so is their sum,
            // and only then is the result widened. Computing the whole expression in double
            // would produce a slightly different spectrum - correct arithmetic, wrong answer.
            for (int i = 0; i <= FrameSize / 2; i++)
            {
                float re = complex[2 * i];
                float im = complex[2 * i + 1];
                float a = re * re;
                float b = im * im;
                float power = a + b;
                spectrum[i] = power;
            }

            ChromaprintChroma.Consume(spectrum, notes, notesFraction, minIndex, maxIndex,
                                      interpolate: false, features);

            if (!filter.TryConsume(features, out double[] filtered))
                return;

            ChromaprintChroma.Normalize(filtered);

            image.AddRow(filtered);

            if (image.Rows >= maxFilterWidth)
            {
                fingerprint.Add(ChromaprintClassifiers.CalculateSubfingerprint(
                    classifiers, image, image.Rows - maxFilterWidth));
            }
        }
    }
}
