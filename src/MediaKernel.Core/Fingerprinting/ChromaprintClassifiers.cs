// Translated from Chromaprint's fingerprinter_configuration.cpp, filter_utils.h, filter.h,
// quantizer.h, classifier.h, utils/rolling_integral_image.h and fingerprint_calculator.cpp.
//
// THIS FILE IS THE REASON THE PORT NEEDED THE SOURCE AT ALL
//
// Everything else in Chromaprint can be derived from the published description of the algorithm:
// resample to 11025Hz mono, window, transform, fold the spectrum into twelve pitch classes,
// smooth, normalise. None of that is secret. The sixteen filter geometries and forty-eight
// quantiser thresholds below are, in the only sense that matters - they are arbitrary constants
// chosen by training, they appear in no document, and a fingerprint computed with different ones
// is a different fingerprint that AcoustID cannot match. They are transcribed from
// `fingerprinter_configuration.cpp`.
//
// Chromaprint is MIT licensed, so there is no licence question for this tree. A reference copy of
// the files this was translated from is kept OUTSIDE this repository; committing somebody else's
// source into a private tree is not a decision a session makes.
//
// WHICH TABLE THE ORACLE EXERCISES. ffmpeg's chromaprint muxer defaults `-algorithm` to 1, which
// is `CHROMAPRINT_ALGORITHM_DEFAULT`, which the header defines as `CHROMAPRINT_ALGORITHM_TEST2`.
// So TEST2 is the table every comparison runs through. TEST1 is carried because it is what
// `chromaprint_new(0)` selects and because a table nobody can see is a table nobody can check.
//
// THE INTEGER DIVISIONS IN THE FILTERS ARE LOAD-BEARING. `w / 2` on an odd width does not split
// the area evenly - the remainder goes to the second half - and a filter that split it the other
// way, or in floating point, would produce plausible fingerprints that match nothing.

using System;
using System.Collections.Generic;

namespace MediaKernel.Core.Fingerprinting;

/// <summary>
/// One of Chromaprint's sixteen classifiers: an area comparison over the chroma image, quantised
/// to two bits.
/// </summary>
/// <param name="FilterType">Which of the six area comparisons, 0 to 5.</param>
/// <param name="Y">The first chroma band the filter covers.</param>
/// <param name="Height">How many bands it covers.</param>
/// <param name="Width">How many frames it covers.</param>
/// <param name="T0">The lowest quantiser threshold.</param>
/// <param name="T1">The middle quantiser threshold.</param>
/// <param name="T2">The highest quantiser threshold.</param>
internal readonly record struct ChromaprintClassifier(int FilterType, int Y, int Height, int Width,
                                                      double T0, double T1, double T2);

/// <summary>
/// The classifier tables, the area filters over the chroma image, and the packing of their
/// results into one 32-bit subfingerprint.
/// </summary>
internal static class ChromaprintClassifiers
{
    /// <summary>The number of chroma bands, which is the image's width in the C's terms.</summary>
    internal const int Bands = 12;

    /// <summary>
    /// `kClassifiersTest1`, which is what `chromaprint_new(CHROMAPRINT_ALGORITHM_TEST1)` selects.
    /// </summary>
    internal static readonly ChromaprintClassifier[] Test1 =
    [
        new(0, 0, 3, 15, 2.10543, 2.45354, 2.69414),
        new(1, 0, 4, 14, -0.345922, 0.0463746, 0.446251),
        new(1, 4, 4, 11, -0.392132, 0.0291077, 0.443391),
        new(3, 0, 4, 14, -0.192851, 0.00583535, 0.204053),
        new(2, 8, 2, 4, -0.0771619, -0.00991999, 0.0575406),
        new(5, 6, 2, 15, -0.710437, -0.518954, -0.330402),
        new(1, 9, 2, 16, -0.353724, -0.0189719, 0.289768),
        new(3, 4, 2, 10, -0.128418, -0.0285697, 0.0591791),
        new(3, 9, 2, 16, -0.139052, -0.0228468, 0.0879723),
        new(2, 1, 3, 6, -0.133562, 0.00669205, 0.155012),
        new(3, 3, 6, 2, -0.0267, 0.00804829, 0.0459773),
        new(2, 8, 1, 10, -0.0972417, 0.0152227, 0.129003),
        new(3, 4, 4, 14, -0.141434, 0.00374515, 0.149935),
        new(5, 4, 2, 15, -0.64035, -0.466999, -0.285493),
        new(5, 9, 2, 3, -0.322792, -0.254258, -0.174278),
        new(2, 1, 8, 4, -0.0741375, -0.00590933, 0.0600357),
    ];

    /// <summary>
    /// `kClassifiersTest2`, which is <c>CHROMAPRINT_ALGORITHM_DEFAULT</c> and therefore what
    /// ffmpeg's muxer uses unless told otherwise.
    /// </summary>
    internal static readonly ChromaprintClassifier[] Test2 =
    [
        new(0, 4, 3, 15, 1.98215, 2.35817, 2.63523),
        new(4, 4, 6, 15, -1.03809, -0.651211, -0.282167),
        new(1, 0, 4, 16, -0.298702, 0.119262, 0.558497),
        new(3, 8, 2, 12, -0.105439, 0.0153946, 0.135898),
        new(3, 4, 4, 8, -0.142891, 0.0258736, 0.200632),
        new(4, 0, 3, 5, -0.826319, -0.590612, -0.368214),
        new(1, 2, 2, 9, -0.557409, -0.233035, 0.0534525),
        new(2, 7, 3, 4, -0.0646826, 0.00620476, 0.0784847),
        new(2, 6, 2, 16, -0.192387, -0.029699, 0.215855),
        new(2, 1, 3, 2, -0.0397818, -0.00568076, 0.0292026),
        new(5, 10, 1, 15, -0.53823, -0.369934, -0.190235),
        new(3, 6, 2, 10, -0.124877, 0.0296483, 0.139239),
        new(2, 1, 1, 14, -0.101475, 0.0225617, 0.231971),
        new(3, 5, 6, 4, -0.0799915, -0.00729616, 0.063262),
        new(1, 9, 2, 12, -0.272556, 0.019424, 0.302559),
        new(3, 4, 2, 14, -0.164292, -0.0321188, 0.0846339),
    ];

    /// <summary>
    /// `GrayCode`: the table { 0, 1, 3, 2 }, so two adjacent quantiser levels differ in one bit.
    /// </summary>
    /// <remarks>
    /// This is what makes a fingerprint comparable by popcount of the XOR: a band whose energy
    /// moved just across a threshold costs one bit of distance rather than two.
    /// </remarks>
    private static readonly int[] GrayCodes = [0, 1, 3, 2];

    /// <summary>`GrayCode`.</summary>
    internal static int GrayCode(int level) => GrayCodes[level];

    /// <summary>
    /// `SubtractLog`: the comparator every filter uses.
    /// </summary>
    /// <remarks>
    /// The <c>1.0 +</c> on both sides is what keeps this finite when an area is empty, which
    /// happens on silence and at the very start of a track. A plain ratio would be a division by
    /// zero and a plain difference would not be scale-invariant.
    /// </remarks>
    private static double SubtractLog(double a, double b) => Math.Log((1.0 + a) / (1.0 + b));

    /// <summary>
    /// `Filter::Apply`: one of six area comparisons over the integral image.
    /// </summary>
    /// <remarks>
    /// The shapes, in the C's own comments: 0 is the whole rectangle against nothing; 1 is its
    /// bottom half against its top half; 2 is its right half against its left; 3 is its two
    /// diagonal quarter-pairs against each other; 4 is its middle horizontal third against the
    /// outer two; 5 is its middle vertical third against the outer two.
    ///
    /// EVERY SPLIT IS AN INTEGER DIVISION and the C's `w / 2`, `h / 2`, `h / 3` and `w / 3` are
    /// reproduced as such. On an odd extent the remainder falls to the far side, which is not
    /// symmetrical and is not meant to be.
    ///
    /// A type outside 0 to 5 returns 0.0 in the C. Here it throws: the only source of a type is
    /// one of the two tables above, so an unknown value means the table was corrupted rather
    /// than that a strange file arrived.
    /// </remarks>
    internal static double Apply(in ChromaprintClassifier classifier,
                                 RollingIntegralImage image, int x)
    {
        int y = classifier.Y;
        int w = classifier.Width;
        int h = classifier.Height;

        switch (classifier.FilterType)
        {
            case 0:
                return SubtractLog(image.Area(x, y, x + w, y + h), 0);

            case 1:
            {
                int h2 = h / 2;
                double a = image.Area(x, y + h2, x + w, y + h);
                double b = image.Area(x, y, x + w, y + h2);
                return SubtractLog(a, b);
            }

            case 2:
            {
                int w2 = w / 2;
                double a = image.Area(x + w2, y, x + w, y + h);
                double b = image.Area(x, y, x + w2, y + h);
                return SubtractLog(a, b);
            }

            case 3:
            {
                int w2 = w / 2;
                int h2 = h / 2;
                double a = image.Area(x, y + h2, x + w2, y + h)
                         + image.Area(x + w2, y, x + w, y + h2);
                double b = image.Area(x, y, x + w2, y + h2)
                         + image.Area(x + w2, y + h2, x + w, y + h);
                return SubtractLog(a, b);
            }

            case 4:
            {
                int h3 = h / 3;
                double a = image.Area(x, y + h3, x + w, y + 2 * h3);
                double b = image.Area(x, y, x + w, y + h3)
                         + image.Area(x, y + 2 * h3, x + w, y + h);
                return SubtractLog(a, b);
            }

            case 5:
            {
                int w3 = w / 3;
                double a = image.Area(x + w3, y, x + 2 * w3, y + h);
                double b = image.Area(x, y, x + w3, y + h)
                         + image.Area(x + 2 * w3, y, x + w, y + h);
                return SubtractLog(a, b);
            }

            default:
                throw new InvalidOperationException(
                    $"Chromaprint filter type {classifier.FilterType} does not exist. The only " +
                    "source of a type is this file's own tables, so this means one of them has " +
                    "been edited into something the algorithm cannot compute.");
        }
    }

    /// <summary>
    /// `Quantizer::Quantize`: three thresholds into four levels.
    /// </summary>
    /// <remarks>
    /// The comparisons are the C's, which are all strictly-less-than, so a value sitting exactly
    /// on a threshold falls into the HIGHER level. Flipping one to `&lt;=` would change a small
    /// number of subfingerprints on a small number of tracks, which is the hardest kind of
    /// difference to notice and the easiest to introduce.
    /// </remarks>
    internal static int Quantize(in ChromaprintClassifier classifier, double value)
    {
        if (value < classifier.T1)
            return value < classifier.T0 ? 0 : 1;

        return value < classifier.T2 ? 2 : 3;
    }

    /// <summary>`Classifier::Classify`: apply the filter, quantise the result.</summary>
    internal static int Classify(in ChromaprintClassifier classifier,
                                 RollingIntegralImage image, int offset)
        => Quantize(classifier, Apply(classifier, image, offset));

    /// <summary>
    /// `FingerprintCalculator::CalculateSubfingerprint`: sixteen classifiers into one word.
    /// </summary>
    /// <remarks>
    /// THE FIRST CLASSIFIER ENDS UP IN THE HIGH BITS, because the C shifts left before it ors in
    /// each new pair. Getting the order backwards produces a fingerprint of exactly the right
    /// length whose every word is a bit-reversed version of the right answer - which no
    /// comparison against a reference would mistake for correct, but which a round-trip through
    /// our own code would.
    /// </remarks>
    internal static uint CalculateSubfingerprint(ChromaprintClassifier[] classifiers,
                                                 RollingIntegralImage image, int offset)
    {
        uint bits = 0;

        foreach (ChromaprintClassifier classifier in classifiers)
            bits = (bits << 2) | (uint)GrayCode(Classify(classifier, image, offset));

        return bits;
    }

    /// <summary>The widest filter in a table, which is how many rows the image needs.</summary>
    internal static int MaxFilterWidth(ChromaprintClassifier[] classifiers)
    {
        int max = 0;

        foreach (ChromaprintClassifier classifier in classifiers)
            max = Math.Max(max, classifier.Width);

        if (max <= 0 || max >= 256)
        {
            throw new InvalidOperationException(
                $"The widest classifier is {max} frames, and the rolling image holds 256 rows. " +
                "The C asserts the same bounds.");
        }

        return max;
    }
}

/// <summary>
/// `RollingIntegralImage`: a 2D integral image built one row at a time, keeping only the last
/// few hundred rows.
/// </summary>
/// <remarks>
/// <para>
/// An integral image makes the area of any rectangle a four-corner subtraction, which is what
/// lets sixteen filters of up to sixteen frames each cost a constant number of operations per
/// subfingerprint rather than growing with their size.
/// </para>
/// <para>
/// ROLLING, because a fingerprint is computed over a whole track and only the most recent rows
/// are ever read - the widest filter reaches back sixteen frames. The C keeps
/// <c>max_rows + 1</c> and indexes modulo that, so row N and row N + 257 share storage; nothing
/// reads far enough back for that to matter. It is reproduced rather than replaced with a plain
/// growing array, because the modulo indexing is what the C's <c>Area</c> bounds assume.
/// </para>
/// </remarks>
internal sealed class RollingIntegralImage
{
    private readonly int maxRows;
    private double[] data = [];
    private int columns;
    private int rows;

    /// <summary>`RollingIntegralImage(size_t max_rows)`: the C adds one.</summary>
    internal RollingIntegralImage(int maxRows) => this.maxRows = maxRows + 1;

    internal int Rows => rows;

    /// <summary>`Reset`.</summary>
    internal void Reset()
    {
        data = [];
        rows = 0;
        columns = 0;
    }

    /// <summary>
    /// `AddRow`: the row's running sum, plus the row above it.
    /// </summary>
    internal void AddRow(ReadOnlySpan<double> row)
    {
        if (columns == 0)
        {
            columns = row.Length;
            data = new double[maxRows * columns];
        }
        else if (columns != row.Length)
        {
            throw new InvalidOperationException(
                $"This image holds {columns} columns and a row of {row.Length} arrived. The C " +
                "asserts the same thing.");
        }

        Span<double> current = Row(rows);

        // std::partial_sum along the row.
        double sum = 0;
        for (int i = 0; i < columns; i++)
        {
            sum += row[i];
            current[i] = sum;
        }

        // Then the previous row added on, which is the second dimension of the integral.
        if (rows > 0)
        {
            Span<double> previous = Row(rows - 1);

            for (int i = 0; i < columns; i++)
                current[i] += previous[i];
        }

        rows++;
    }

    /// <summary>
    /// `Area`: the rectangle [r1, r2) x [c1, c2), as a four-corner difference.
    /// </summary>
    /// <remarks>
    /// The <c>r1 == 0</c> and <c>c1 == 0</c> cases are separate because there is no row or column
    /// before them to subtract, not because subtracting zero would be slower. An empty rectangle
    /// is 0.0 and is checked first, which is what makes a zero-width filter harmless rather than
    /// an out-of-range read.
    /// </remarks>
    internal double Area(int r1, int c1, int r2, int c2)
    {
        if (r1 == r2 || c1 == c2)
            return 0.0;

        if (r1 == 0)
        {
            Span<double> row = Row(r2 - 1);
            return c1 == 0 ? row[c2 - 1] : row[c2 - 1] - row[c1 - 1];
        }

        Span<double> row1 = Row(r1 - 1);
        Span<double> row2 = Row(r2 - 1);

        return c1 == 0
            ? row2[c2 - 1] - row1[c2 - 1]
            : row2[c2 - 1] - row1[c2 - 1] - row2[c1 - 1] + row1[c1 - 1];
    }

    private Span<double> Row(int i) => data.AsSpan((i % maxRows) * columns, columns);
}
