namespace MediaKernel.Core.AudioResampling.Swr;

/// <summary>
/// <c>enum AVMatrixEncoding</c>, for the matrixed-surround downmixes.
/// </summary>
public enum SwrMatrixEncoding
{
    None,
    Dolby,
    DolbyProLogicII
}

/// <summary>
/// A translation of <c>build_matrix</c> from <c>libswresample/rematrix.c</c>: the coefficients a
/// listener actually hears when a layout is folded into a smaller one.
/// </summary>
/// <remarks>
/// <para>
/// The function's whole structure is one idea — <c>unaccounted</c>, the channels the input has
/// that the output does not — with a case per channel saying where it goes. Translated with that
/// shape intact, case for case and in the same order, because the cases accumulate into the same
/// matrix cells with <c>+=</c> and reordering them changes the sums.
/// </para>
/// <para>
/// <b>Three of its inputs are misleading and all three come from <c>options.c</c> rather than from
/// anything guessable.</b>
/// </para>
/// <list type="bullet">
/// <item><description>
/// <c>C_30DB</c> is <b><c>M_SQRT1_2</c></b> — 0.7071, which is −3.01 dB and not −30
/// (<c>options.c:32</c>). Both <see cref="DefaultCenterMixLevel"/> and
/// <see cref="DefaultSurroundMixLevel"/> default to it, so taking the name at face value would
/// put the centre channel 27 dB too quiet in every downmix.
/// </description></item>
/// <item><description>
/// <c>lfe_mix_level</c> defaults to <b>0</b> (<c>options.c:61</c>), so a default downmix
/// <b>discards the LFE</b> rather than folding it in. That is consistent with <c>Ebur128</c>
/// weighting the LFE at 0, and it is worth knowing before someone reports that the bass
/// disappeared.
/// </description></item>
/// <item><description>
/// <c>maxval</c> is <b>INT_MAX for float output</b> and 1.0 only for integer formats
/// (<c>auto_matrix</c>, <c>rematrix.c:442</c>). So on the float path the row-sum normalisation
/// below effectively never fires, and a 5.1→stereo downmix really can sum past 1.0. That is
/// FFmpeg's behaviour, not an oversight to be improved on here.
/// </description></item>
/// </list>
/// </remarks>
public static class SwrRematrix
{
    /// <summary>
    /// <c>C_30DB</c>, which is <c>M_SQRT1_2</c>. The name says −30 dB; the value is −3.01 dB.
    /// </summary>
    public const double DefaultCenterMixLevel = 0.70710678118654752440;

    /// <summary>Also <c>C_30DB</c>. See <see cref="DefaultCenterMixLevel"/>.</summary>
    public const double DefaultSurroundMixLevel = 0.70710678118654752440;

    /// <summary>Zero: a default downmix drops the LFE.</summary>
    public const double DefaultLfeMixLevel = 0.0;

    /// <summary>Default <c>rematrix_volume</c>.</summary>
    public const double DefaultRematrixVolume = 1.0;

    private const double Sqrt1_2 = 0.70710678118654752440;   // M_SQRT1_2
    private const double Sqrt3_2 = 1.22474487139158904909;   // SQRT3_2, sqrt(3/2)

    /// <summary>The C's <c>NUM_NAMED_CHANNELS</c> — the square matrix it works in.</summary>
    private const int NumNamedChannels = 64;

    /// <summary>
    /// <c>even</c>: true unless a mask holds EXACTLY ONE channel.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The name reads backwards, and I wrote it backwards first.</b> The C is three lines:
    /// zero returns 1, more than one bit returns 1, exactly one bit returns 0. So it is true
    /// for an empty mask or for two-or-more channels, and false only for a lone one - which is
    /// what <c>sane_layout</c> wants, because it applies this to a PAIR of bits. A front left
    /// with no front right is the asymmetry being refused; both, or neither, is fine.
    /// </para>
    /// <para>
    /// Implemented as "zero or one bit" at first, which inverted the two cases that matter. A
    /// probe showed 5.1 being refused and a front-left-plus-back-right layout being accepted -
    /// both exactly backwards, and neither visible without running it.
    /// </para>
    /// </remarks>
    public static bool Even(ulong mask)
    {
        if (mask == 0)
            return true;

        return (mask & (mask - 1)) != 0;
    }

    /// <summary>
    /// <c>sane_layout</c>: whether a layout is one the mixing matrix can be built for.
    /// </summary>
    /// <remarks>
    /// Four rules, and the first is the one that surprises: a layout with no front speaker at
    /// all is refused, so a bare LFE or a lone back centre cannot be an input or an output
    /// however sensible the request looks. The rest demand symmetry in each pair of side
    /// channels. The C's order and channel-count check come first; with a mask-only layout model
    /// the custom and ambisonic order checks have nothing to test, which is recorded against
    /// <c>clean_layout</c>.
    /// </remarks>
    public static bool SaneLayout(SwrChannelLayout layout)
    {
        if (layout.ChannelCount >= NumNamedChannels)
            return false;

        // At least one front speaker.
        if (layout.Subset(SwrChannelLayout.LayoutSurround) == 0)
            return false;

        if (!Even(layout.Subset(SwrChannelLayout.FrontLeftBit | SwrChannelLayout.FrontRightBit)))
            return false;
        if (!Even(layout.Subset(SwrChannelLayout.SideLeftBit | SwrChannelLayout.SideRightBit)))
            return false;
        if (!Even(layout.Subset(SwrChannelLayout.BackLeftBit | SwrChannelLayout.BackRightBit)))
            return false;
        if (!Even(layout.Subset(SwrChannelLayout.FrontLeftOfCenterBit
                                | SwrChannelLayout.FrontRightOfCenterBit)))
        {
            return false;
        }

        if (!Even(layout.Subset(SwrChannelLayout.TopFrontLeftBit
                                | SwrChannelLayout.TopFrontRightBit)))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// <c>swr_build_matrix2</c>: the layout substitutions and the sanity checks around
    /// <see cref="BuildMatrix"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Three substitutions happen before any coefficient is computed, and each one changes
    /// the audio.</b> A single channel that is not front centre is treated as MONO, which is
    /// <c>clean_layout</c>'s rule and the only part of it this layout model cannot express
    /// structurally. A Dolby stereo-downmix output (Lt/Rt) whose input carries no Lt/Rt becomes
    /// plain stereo, and the mirror case for the input - without that, the matrix would be built
    /// between a matrixed-surround pair and ordinary speakers, which is not what either side
    /// means. And 22.2 input to anything else is processed as 7.1-wide-back plus back centre,
    /// which the C warns about in as many words: "Full-on remixing from 22.2 has not yet been
    /// implemented!".
    /// </para>
    /// <para>
    /// <b>A refused layout throws.</b> The C returns AVERROR(EINVAL) and logs which layout it
    /// refused; silently building a matrix anyway would produce a downmix with a missing or
    /// doubled speaker, which is the kind of fault nobody traces back to a layout.
    /// </para>
    /// <para>
    /// <b><c>rematrix_volume</c> is applied TWICE and that is not a mistake in the
    /// translation.</b> <see cref="BuildMatrix"/> takes it and uses it to decide how to
    /// normalise; this then multiplies every coefficient by it when it is positive. Both are in
    /// the C, in that order.
    /// </para>
    /// </remarks>
    /// <param name="usedInLayout">
    /// The input layout the coefficients are actually FOR, which is not always the one passed
    /// in - see the substitutions above. <b>The returned matrix is sized for these, not for the
    /// arguments</b>, so a caller indexing it by the original channel count reads off the end:
    /// 22.2 in gives a matrix nine channels wide, not twenty-four. The C sidesteps the question
    /// by writing into a fixed 64 by 64 array with a constant stride, which hides the
    /// substitution rather than reporting it.
    /// </param>
    /// <param name="usedOutLayout">The output layout the coefficients are for.</param>
    public static double[] BuildMatrix2(SwrChannelLayout inLayout, SwrChannelLayout outLayout,
                                        double centerMixLevel, double surroundMixLevel,
                                        double lfeMixLevel, double maxval,
                                        double rematrixVolume,
                                        out SwrChannelLayout usedInLayout,
                                        out SwrChannelLayout usedOutLayout,
                                        SwrMatrixEncoding matrixEncoding =
                                            SwrMatrixEncoding.None)
    {
        SwrChannelLayout inClean = CleanLayout(inLayout);
        SwrChannelLayout outClean = CleanLayout(outLayout);

        const ulong stereoDownmix = SwrChannelLayout.StereoLeftBit
                                    | SwrChannelLayout.StereoRightBit;

        if (outClean.Mask == stereoDownmix && inClean.Subset(stereoDownmix) == 0)
            outClean = new SwrChannelLayout(SwrChannelLayout.LayoutStereo);

        if (inClean.Mask == stereoDownmix && outClean.Subset(stereoDownmix) == 0)
            inClean = new SwrChannelLayout(SwrChannelLayout.LayoutStereo);

        if (inClean.Mask == SwrChannelLayout.Layout22Point2
            && outClean.Mask != SwrChannelLayout.Layout22Point2)
        {
            // The C warns and carries on with a smaller layout rather than refusing. Warning
            // from a library is not this tree's habit, so the substitution is documented here
            // and in the gate instead.
            inClean = new SwrChannelLayout(SwrChannelLayout.Layout7Point1WideBack
                                           | SwrChannelLayout.BackCenterBit);
        }

        usedInLayout = inClean;
        usedOutLayout = outClean;

        if (!SaneLayout(inClean))
        {
            throw new NotSupportedException(
                $"swresample: the input channel layout 0x{inClean.Mask:x} is not one a mixing "
                + "matrix can be built for. A layout needs at least one front speaker and both "
                + "halves of every side pair; ffmpeg refuses the same layouts with "
                + "\"Input channel layout is not supported\".");
        }

        if (!SaneLayout(outClean))
        {
            throw new NotSupportedException(
                $"swresample: the output channel layout 0x{outClean.Mask:x} is not one a mixing "
                + "matrix can be built for. A layout needs at least one front speaker and both "
                + "halves of every side pair; ffmpeg refuses the same layouts with "
                + "\"Output channel layout is not supported\".");
        }

        double[] matrix = BuildMatrix(inClean, outClean, centerMixLevel, surroundMixLevel,
                                      lfeMixLevel, maxval, rematrixVolume, matrixEncoding);

        if (rematrixVolume > 0)
        {
            for (int i = 0; i < matrix.Length; i++)
                matrix[i] *= rematrixVolume;
        }

        return matrix;
    }

    /// <summary>
    /// <c>clean_layout</c>'s one rule that a mask cannot express: a lone channel that is not
    /// front centre is mono.
    /// </summary>
    /// <remarks>
    /// The rest of <c>clean_layout</c> normalises FFmpeg's three layout orders into the native
    /// mask this type already is, which is why it is recorded as diverged rather than ported.
    /// This rule is not about order: a single back-centre channel, say, would otherwise be
    /// matrixed as a back centre, where ffmpeg logs "Treating ... as mono" and mixes it as the
    /// front centre.
    /// </remarks>
    private static SwrChannelLayout CleanLayout(SwrChannelLayout layout)
    {
        if (layout.ChannelCount == 1 && !layout.Contains(SwrChannel.FrontCenter))
            return new SwrChannelLayout(SwrChannelLayout.LayoutMono);

        return layout;
    }

    /// <summary>
    /// <c>auto_matrix</c>: the matrix a conversion gets when the caller supplies none.
    /// </summary>
    /// <remarks>
    /// <b>Its whole job is choosing <c>maxval</c>, and the choice is not what it looks like.</b>
    /// An explicit <paramref name="rematrixMaxval"/> wins; otherwise it is 1.0 when EITHER the
    /// output format or the internal format is an integer one, and <c>INT_MAX</c> when both are
    /// float. Since the normalisation inside <see cref="BuildMatrix"/> only fires when a row
    /// sums past <c>maxval</c>, the float path effectively never normalises - a 5.1 to stereo
    /// downmix really can sum past 1.0 and clip downstream. That is FFmpeg's behaviour and the
    /// reason the integer paths sound different from the float ones.
    /// </remarks>
    public static double[] AutoMatrix(SwrChannelLayout inLayout, SwrChannelLayout outLayout,
                                      double centerMixLevel, double surroundMixLevel,
                                      double lfeMixLevel, double rematrixMaxval,
                                      double rematrixVolume, bool outputIsInteger,
                                      bool internalIsInteger,
                                      out SwrChannelLayout usedInLayout,
                                      out SwrChannelLayout usedOutLayout,
                                      SwrMatrixEncoding matrixEncoding = SwrMatrixEncoding.None)
    {
        double maxval = rematrixMaxval > 0 ? rematrixMaxval
                      : outputIsInteger || internalIsInteger ? 1.0
                      : int.MaxValue;

        return BuildMatrix2(inLayout, outLayout, centerMixLevel, surroundMixLevel, lfeMixLevel,
                            maxval, rematrixVolume, out usedInLayout, out usedOutLayout,
                            matrixEncoding);
    }

    /// <summary>
    /// <c>swr_set_matrix</c>: a caller's own coefficients, in place of a built matrix.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The C copies <c>nb_in</c> coefficients per output channel out of a row-strided array and
    /// sets <c>rematrix_custom</c>, which makes <c>swri_rematrix_init</c> skip
    /// <see cref="AutoMatrix"/> entirely - so a custom matrix is never normalised, never
    /// volume-scaled and never checked against <see cref="SaneLayout"/>. The caller owns all of
    /// that.
    /// </para>
    /// <para>
    /// <b>The stride is in coefficients, not bytes</b>, and it is the distance between output
    /// ROWS - so a caller with a tightly packed matrix passes its input channel count. The C's
    /// own stride parameter is a <c>ptrdiff_t</c> in doubles for the same reason.
    /// </para>
    /// </remarks>
    public static double[] SetMatrix(ReadOnlySpan<double> matrix, int stride, int inChannels,
                                     int outChannels)
    {
        if (inChannels <= 0 || outChannels <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(inChannels),
                $"a {outChannels} by {inChannels} matrix has no coefficients to copy.");
        }

        if (stride < inChannels)
        {
            throw new ArgumentOutOfRangeException(
                nameof(stride),
                $"a stride of {stride} is narrower than the {inChannels} coefficients each "
                + "output row holds, so the rows would overlap.");
        }

        if (matrix.Length < ((outChannels - 1) * stride) + inChannels)
        {
            throw new ArgumentException(
                $"{matrix.Length} coefficient(s) is not enough for {outChannels} row(s) of "
                + $"{inChannels} at a stride of {stride}.", nameof(matrix));
        }

        var copied = new double[outChannels * inChannels];

        for (int outIndex = 0; outIndex < outChannels; outIndex++)
        {
            for (int inIndex = 0; inIndex < inChannels; inIndex++)
                copied[(outIndex * inChannels) + inIndex] = matrix[(outIndex * stride) + inIndex];
        }

        return copied;
    }


    /// <summary>
    /// Builds the mixing matrix for <paramref name="inLayout"/> into <paramref name="outLayout"/>.
    /// </summary>
    /// <returns>
    /// A matrix addressed as <c>[outIndex * inLayout.ChannelCount + inIndex]</c>: the output
    /// channel's index within its layout, times the input's channel count. Addressed by
    /// <i>index</i> rather than by channel, which is what the layout's <c>IndexOf</c> exists for.
    /// </returns>
    public static double[] BuildMatrix(SwrChannelLayout inLayout, SwrChannelLayout outLayout,
                                       double centerMixLevel = DefaultCenterMixLevel,
                                       double surroundMixLevel = DefaultSurroundMixLevel,
                                       double lfeMixLevel = DefaultLfeMixLevel,
                                       double maxval = int.MaxValue,
                                       double rematrixVolume = DefaultRematrixVolume,
                                       SwrMatrixEncoding matrixEncoding = SwrMatrixEncoding.None)
    {
        // The C works in a fixed 64x64 of NAMED channels and only then projects into the
        // caller's index space. Keeping that shape matters: the cases below address cells by
        // channel, and several of them write a cell whose channel is in neither layout.
        var matrix = new double[NumNamedChannels, NumNamedChannels];

        ulong unaccounted = inLayout.Subset(ulong.MaxValue) & ~outLayout.Subset(ulong.MaxValue);

        // Channels present in both pass straight through.
        for (int i = 0; i < NumNamedChannels; i++)
        {
            if (inLayout.IndexOf((SwrChannel)i) >= 0 && outLayout.IndexOf((SwrChannel)i) >= 0)
                matrix[i, i] = 1.0;
        }

        bool OutHas(SwrChannel c) => outLayout.IndexOf(c) >= 0;
        bool InHas(SwrChannel c) => inLayout.IndexOf(c) >= 0;

        int FL = (int)SwrChannel.FrontLeft, FR = (int)SwrChannel.FrontRight;
        int FC = (int)SwrChannel.FrontCenter, LFE = (int)SwrChannel.LowFrequency;
        int BL = (int)SwrChannel.BackLeft, BR = (int)SwrChannel.BackRight;
        int FLOC = (int)SwrChannel.FrontLeftOfCenter, FROC = (int)SwrChannel.FrontRightOfCenter;
        int BC = (int)SwrChannel.BackCenter;
        int SL = (int)SwrChannel.SideLeft, SR = (int)SwrChannel.SideRight;
        int TFL = (int)SwrChannel.TopFrontLeft, TFC = (int)SwrChannel.TopFrontCenter;
        int TFR = (int)SwrChannel.TopFrontRight;

        if ((unaccounted & SwrChannelLayout.FrontCenterBit) != 0)
        {
            if (outLayout.Subset(SwrChannelLayout.LayoutStereo) == SwrChannelLayout.LayoutStereo)
            {
                if (inLayout.Subset(SwrChannelLayout.LayoutStereo) != 0)
                {
                    matrix[FL, FC] += centerMixLevel;
                    matrix[FR, FC] += centerMixLevel;
                }
                else
                {
                    matrix[FL, FC] += Sqrt1_2;
                    matrix[FR, FC] += Sqrt1_2;
                }
            }
            else
            {
                throw Unhandled("FRONT_CENTER", inLayout, outLayout);
            }
        }

        if ((unaccounted & SwrChannelLayout.LayoutStereo) != 0)
        {
            if (OutHas(SwrChannel.FrontCenter))
            {
                matrix[FC, FL] += Sqrt1_2;
                matrix[FC, FR] += Sqrt1_2;
                if (InHas(SwrChannel.FrontCenter))
                    matrix[FC, FC] = centerMixLevel * Math.Sqrt(2);
            }
            else
            {
                throw Unhandled("STEREO", inLayout, outLayout);
            }
        }

        if ((unaccounted & SwrChannelLayout.BackCenterBit) != 0)
        {
            if (OutHas(SwrChannel.BackLeft))
            {
                matrix[BL, BC] += Sqrt1_2;
                matrix[BR, BC] += Sqrt1_2;
            }
            else if (OutHas(SwrChannel.SideLeft))
            {
                matrix[SL, BC] += Sqrt1_2;
                matrix[SR, BC] += Sqrt1_2;
            }
            else if (OutHas(SwrChannel.FrontLeft))
            {
                if (matrixEncoding is SwrMatrixEncoding.Dolby or SwrMatrixEncoding.DolbyProLogicII)
                {
                    // The nested condition is the C's: when back or side channels are ALSO being
                    // folded away, the back centre comes in at surround_mix_level * M_SQRT1_2
                    // because it is sharing the front pair with them; when it is the only
                    // surround channel, it comes in at the bare level. Written without this at
                    // first, from the shape of the neighbouring cases.
                    if ((unaccounted & (SwrChannelLayout.BackLeftBit | SwrChannelLayout.SideLeftBit)) != 0)
                    {
                        matrix[FL, BC] -= surroundMixLevel * Sqrt1_2;
                        matrix[FR, BC] += surroundMixLevel * Sqrt1_2;
                    }
                    else
                    {
                        matrix[FL, BC] -= surroundMixLevel;
                        matrix[FR, BC] += surroundMixLevel;
                    }
                }
                else
                {
                    matrix[FL, BC] += surroundMixLevel * Sqrt1_2;
                    matrix[FR, BC] += surroundMixLevel * Sqrt1_2;
                }
            }
            else if (OutHas(SwrChannel.FrontCenter))
            {
                matrix[FC, BC] += surroundMixLevel * Sqrt1_2;
            }
            else
            {
                throw Unhandled("BACK_CENTER", inLayout, outLayout);
            }
        }

        if ((unaccounted & SwrChannelLayout.BackLeftBit) != 0)
        {
            if (OutHas(SwrChannel.BackCenter))
            {
                matrix[BC, BL] += Sqrt1_2;
                matrix[BC, BR] += Sqrt1_2;
            }
            else if (OutHas(SwrChannel.SideLeft))
            {
                // If the input also has side channels the two are mixed; otherwise the back
                // channels simply become the side ones.
                if (InHas(SwrChannel.SideLeft))
                {
                    matrix[SL, BL] += Sqrt1_2;
                    matrix[SR, BR] += Sqrt1_2;
                }
                else
                {
                    matrix[SL, BL] += 1.0;
                    matrix[SR, BR] += 1.0;
                }
            }
            else if (OutHas(SwrChannel.FrontLeft))
            {
                if (matrixEncoding == SwrMatrixEncoding.Dolby)
                {
                    matrix[FL, BL] -= surroundMixLevel * Sqrt1_2;
                    matrix[FL, BR] -= surroundMixLevel * Sqrt1_2;
                    matrix[FR, BL] += surroundMixLevel * Sqrt1_2;
                    matrix[FR, BR] += surroundMixLevel * Sqrt1_2;
                }
                else if (matrixEncoding == SwrMatrixEncoding.DolbyProLogicII)
                {
                    matrix[FL, BL] -= surroundMixLevel * Sqrt3_2;
                    matrix[FL, BR] -= surroundMixLevel * Sqrt1_2;
                    matrix[FR, BL] += surroundMixLevel * Sqrt1_2;
                    matrix[FR, BR] += surroundMixLevel * Sqrt3_2;
                }
                else
                {
                    matrix[FL, BL] += surroundMixLevel;
                    matrix[FR, BR] += surroundMixLevel;
                }
            }
            else if (OutHas(SwrChannel.FrontCenter))
            {
                matrix[FC, BL] += surroundMixLevel * Sqrt1_2;
                matrix[FC, BR] += surroundMixLevel * Sqrt1_2;
            }
            else
            {
                throw Unhandled("BACK_LEFT", inLayout, outLayout);
            }
        }

        if ((unaccounted & SwrChannelLayout.SideLeftBit) != 0)
        {
            if (OutHas(SwrChannel.BackLeft))
            {
                if (InHas(SwrChannel.BackLeft))
                {
                    matrix[BL, SL] += Sqrt1_2;
                    matrix[BR, SR] += Sqrt1_2;
                }
                else
                {
                    matrix[BL, SL] += 1.0;
                    matrix[BR, SR] += 1.0;
                }
            }
            else if (OutHas(SwrChannel.BackCenter))
            {
                matrix[BC, SL] += Sqrt1_2;
                matrix[BC, SR] += Sqrt1_2;
            }
            else if (OutHas(SwrChannel.FrontLeft))
            {
                if (matrixEncoding == SwrMatrixEncoding.Dolby)
                {
                    matrix[FL, SL] -= surroundMixLevel * Sqrt1_2;
                    matrix[FL, SR] -= surroundMixLevel * Sqrt1_2;
                    matrix[FR, SL] += surroundMixLevel * Sqrt1_2;
                    matrix[FR, SR] += surroundMixLevel * Sqrt1_2;
                }
                else if (matrixEncoding == SwrMatrixEncoding.DolbyProLogicII)
                {
                    matrix[FL, SL] -= surroundMixLevel * Sqrt3_2;
                    matrix[FL, SR] -= surroundMixLevel * Sqrt1_2;
                    matrix[FR, SL] += surroundMixLevel * Sqrt1_2;
                    matrix[FR, SR] += surroundMixLevel * Sqrt3_2;
                }
                else
                {
                    matrix[FL, SL] += surroundMixLevel;
                    matrix[FR, SR] += surroundMixLevel;
                }
            }
            else if (OutHas(SwrChannel.FrontCenter))
            {
                matrix[FC, SL] += surroundMixLevel * Sqrt1_2;
                matrix[FC, SR] += surroundMixLevel * Sqrt1_2;
            }
            else
            {
                throw Unhandled("SIDE_LEFT", inLayout, outLayout);
            }
        }

        if ((unaccounted & SwrChannelLayout.FrontLeftOfCenterBit) != 0)
        {
            if (OutHas(SwrChannel.FrontLeft))
            {
                matrix[FL, FLOC] += 1.0;
                matrix[FR, FROC] += 1.0;
            }
            else if (OutHas(SwrChannel.FrontCenter))
            {
                matrix[FC, FLOC] += Sqrt1_2;
                matrix[FC, FROC] += Sqrt1_2;
            }
            else
            {
                throw Unhandled("FRONT_LEFT_OF_CENTER", inLayout, outLayout);
            }
        }

        if ((unaccounted & (1UL << (int)SwrChannel.TopFrontLeft)) != 0)
        {
            if (OutHas(SwrChannel.TopFrontCenter))
            {
                matrix[TFC, TFL] += Sqrt1_2;
                matrix[TFC, TFR] += Sqrt1_2;
                if (InHas(SwrChannel.TopFrontCenter))
                    matrix[TFC, TFC] = centerMixLevel * Math.Sqrt(2);
            }
            else if (OutHas(SwrChannel.FrontLeft))
            {
                if (InHas(SwrChannel.FrontLeft))
                {
                    matrix[FL, TFL] += Sqrt1_2;
                    matrix[FR, TFR] += Sqrt1_2;
                }
                else
                {
                    matrix[FL, TFL] += 1.0;
                    matrix[FR, TFR] += 1.0;
                }
            }
            else if (OutHas(SwrChannel.FrontCenter))
            {
                matrix[FC, TFL] += Sqrt1_2;
                matrix[FC, TFR] += Sqrt1_2;
            }
            else
            {
                throw Unhandled("TOP_FRONT_LEFT", inLayout, outLayout);
            }
        }

        // The LFE goes into front left/right or centre — at lfe_mix_level, which is 0 by
        // default, so by default it goes nowhere.
        if ((unaccounted & SwrChannelLayout.LowFrequencyBit) != 0)
        {
            if (OutHas(SwrChannel.FrontCenter))
            {
                matrix[FC, LFE] += lfeMixLevel;
            }
            else if (OutHas(SwrChannel.FrontLeft))
            {
                matrix[FL, LFE] += lfeMixLevel * Sqrt1_2;
                matrix[FR, LFE] += lfeMixLevel * Sqrt1_2;
            }
            else
            {
                throw Unhandled("LOW_FREQUENCY", inLayout, outLayout);
            }
        }

        // Project the named-channel matrix into the caller's index space, and take the largest
        // row sum of absolute coefficients while doing it.
        int inCount = inLayout.ChannelCount;
        int outCount = outLayout.ChannelCount;
        var result = new double[outCount * inCount];
        double maxcoef = 0;

        for (int i = 0; i < NumNamedChannels; i++)
        {
            int outIndex = outLayout.IndexOf((SwrChannel)i);
            if (outIndex < 0)
                continue;

            double sum = 0;
            for (int j = 0; j < NumNamedChannels; j++)
            {
                int inIndex = inLayout.IndexOf((SwrChannel)j);
                if (inIndex < 0)
                    continue;

                result[outIndex * inCount + inIndex] = matrix[i, j];
                sum += Math.Abs(result[outIndex * inCount + inIndex]);
            }

            maxcoef = Math.Max(maxcoef, sum);
        }

        // Normalisation. For float output maxval is INT_MAX, so this does not fire unless
        // rematrix_volume is negative — which is why a 5.1 -> stereo downmix can sum past 1.0 on
        // the float path. That is FFmpeg's behaviour.
        if (rematrixVolume < 0)
            maxcoef = -rematrixVolume;

        if (maxcoef > maxval || rematrixVolume < 0)
        {
            maxcoef /= maxval;
            for (int i = 0; i < result.Length; i++)
                result[i] /= maxcoef;
        }

        return result;
    }

    /// <summary>
    /// The C reaches <c>av_assert0(0)</c> for a layout pair it has no rule for. Here that throws
    /// with both layouts named, because a silent zero matrix is silence and a silent passthrough
    /// is the wrong speakers.
    /// </summary>
    private static InvalidOperationException Unhandled(string channel,
                                                       SwrChannelLayout inLayout,
                                                       SwrChannelLayout outLayout) =>
        new($"No rematrix rule exists for {channel} when converting {inLayout} to {outLayout}. " +
            "The C asserts here rather than guessing, and so does this: a matrix with no rule " +
            "for a channel would silently drop it or leave it in the wrong speaker.");
}
