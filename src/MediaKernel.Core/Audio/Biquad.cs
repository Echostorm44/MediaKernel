namespace MediaKernel.Core.Audio;

/// <summary>
/// How a biquad's <c>width</c> parameter is interpreted — <c>WidthType</c> in
/// <c>af_biquads.c</c>.
/// </summary>
/// <summary>
/// Which of <c>af_biquads.c</c>'s filters to build.
/// </summary>
/// <remarks>
/// <para>
/// Only the types this tree has translated and gated. The C has more — the passes, the band
/// filters, <c>allpass</c>, <c>tiltshelf</c> and the raw <c>biquad</c> — and they are absent here
/// rather than stubbed, so asking for one is a compile error instead of a filter that silently
/// does something else.
/// </para>
/// <para>
/// <b><see cref="Bass"/> and <see cref="LowShelf"/> differ only in <c>beta</c></b>, as do
/// <see cref="Treble"/> and <see cref="HighShelf"/>: in the C that is expressed as a fall-through,
/// where <c>case bass:</c> assigns <c>beta</c> and drops into <c>case lowshelf:</c>. They are
/// separate members here because a caller asking for "bass" means the tone control, and the
/// defaults a player would use for it differ (100 Hz against 3 kHz, width 0.5 against 1).
/// </para>
/// </remarks>
public enum BiquadFilterType
{
    /// <summary>A peaking band. <c>ffmpeg -af equalizer</c>.</summary>
    Equalizer,

    /// <summary>The bass tone control: a low shelf with its own <c>beta</c>.</summary>
    Bass,

    /// <summary>The treble tone control: a high shelf with its own <c>beta</c>.</summary>
    Treble,

    /// <summary>A plain low shelf, <c>beta = 2*sqrt(A)</c>.</summary>
    LowShelf,

    /// <summary>A plain high shelf, <c>beta = 2*sqrt(A)</c>.</summary>
    HighShelf,

    /// <summary>
    /// A tilt: the low shelf's coefficients with <b>twice</b> the gain. <c>ffmpeg -af tiltshelf</c>.
    /// </summary>
    /// <remarks>
    /// Shares the low shelf's body and the default <c>beta</c>, so on the page it looks identical
    /// to <see cref="LowShelf"/> — and the whole difference is one line at the top of
    /// <c>config_filter</c>:
    /// <c>double gain = s->gain * ((s->filter_type == tiltshelf) + 1.)</c>, a boolean promoted to
    /// a double and used as a multiplier. That doubling is why the state-variable form of the
    /// same filter spells its exponent <c>/20</c> where the others use <c>/40</c>.
    /// </remarks>
    TiltShelf,

    /// <summary>Low pass. <c>ffmpeg -af lowpass</c>; default 500 Hz, width 0.707.</summary>
    LowPass,

    /// <summary>High pass. <c>ffmpeg -af highpass</c>; default 3 kHz, width 0.707.</summary>
    HighPass,

    /// <summary>Band pass. <c>ffmpeg -af bandpass</c>; see the constant-skirt-gain option.</summary>
    BandPass,

    /// <summary>Band reject, a notch. <c>ffmpeg -af bandreject</c>.</summary>
    BandReject,

    /// <summary>
    /// All pass: flat magnitude, shifted phase. <c>ffmpeg -af allpass</c>.
    /// </summary>
    /// <remarks>
    /// The C selects its first- or second-order form with an option it calls <c>order</c> rather
    /// than <c>poles</c> — same range, same meaning — so this type reads the <c>poles</c>
    /// argument for it. Worth saying because the two option names coexist in one filter file.
    /// </remarks>
    AllPass
}

public enum BiquadWidthType
{
    None,
    Hertz,
    Kilohertz,
    Octave,
    QFactor,
    Slope
}

/// <summary>
/// A peaking equalisation filter, translated from <c>libavfilter/af_biquads.c</c>.
/// </summary>
/// <remarks>
/// <para>
/// This replaced <c>Audio/AudioEqualizer.cs</c>, which has since been deleted: it was ported
/// from VLC's <c>equalizer.c</c> rather than from FFmpeg, was in no gate row, and was referenced
/// by nothing in the source tree. The plan's instruction was to retire it in favour of the C, and
/// the C is short enough that there was never a reason not to.
/// </para>
/// <para>
/// Only the <c>equalizer</c> filter type and only direct form I are here, because that is the
/// configuration <c>ffmpeg -af equalizer=...</c> actually runs: <c>equalizer_options</c> ends with
/// <c>TRANSFORM_OPTION(DI)</c>. The other filter types (bass, treble, lowpass, the shelves) and
/// the other topologies (DII, TDI, TDII, LATT, SVF, ZDF) are deliberately absent rather than
/// approximated by this one — a wrong topology is a different filter with the same frequency
/// response on paper and different output in practice.
/// </para>
/// <para>
/// Three details decide whether this matches ffmpeg, and all three are easy to lose:
/// </para>
/// <list type="number">
/// <item><description>
/// <b><c>A</c> is <c>10^(gain/40)</c>, not <c>/20</c></b>. The peaking EQ's gain is in dB of
/// amplitude-squared, so the exponent is halved. Using 20 doubles every boost and cut in dB.
/// </description></item>
/// <item><description>
/// <b>The feedback coefficients are negated once, up front</b>, and the accumulation order is
/// fixed: <c>i2*b2 + i1*b1 + x*b0 + o2*a2 + o1*a1</c>. Float addition is not associative, so a
/// different order is a different result.
/// </description></item>
/// <item><description>
/// <b>The loop is unrolled by two so the history pair swaps roles</b> rather than being shifted,
/// and the second half reads <c>i1*b2 + i2*b1 + x*b0 + o1*a2 + o2*a1</c> — the <i>same</i>
/// coefficients against the <i>other</i> slots. A straightforward shift-the-history loop is
/// algebraically identical and numerically is not.
/// </description></item>
/// </list>
/// </remarks>
/// <summary>
/// Which recurrence the biquad runs, as <c>af_biquads.c</c>'s <c>transform_type</c>.
/// </summary>
/// <remarks>
/// <para>
/// All seven compute the same transfer function in exact arithmetic and <b>none of them agree in
/// floating point</b>. That is the whole reason the option exists: a resonant biquad feeds its own
/// output back, so where the rounding happens decides how much error compounds, and the forms
/// differ in how much state they hold and in what order they accumulate.
/// </para>
/// <para>
/// <see cref="Lattice"/> and <see cref="StateVariable"/> <b>reinterpret</b> the coefficients
/// rather than using them as a transfer function — a reflection pair and three taps for the
/// lattice, a different triple for the state-variable form — so each has its own conversion.
/// <see cref="ZeroDelay"/> goes further and <b>ignores the computed coefficients entirely</b>,
/// recomputing from the frequency, width and gain per filter type. A port that tried to convert
/// direct-form coefficients into the zero-delay form would be wrong for every filter type.
/// </para>
/// </remarks>
public enum BiquadTransform
{
    /// <summary>Direct form I: four state values, the default and what this type had first.</summary>
    DirectFormI,

    /// <summary>Direct form II: two state values, one accumulator reused.</summary>
    DirectFormII,

    /// <summary>Transposed direct form I: four state values, no accumulator reuse.</summary>
    TransposedDirectFormI,

    /// <summary>Transposed direct form II: two state values, the usual low-noise choice.</summary>
    TransposedDirectFormII,

    /// <summary>Lattice (Gray-Markel): a reflection pair and three taps.</summary>
    Lattice,

    /// <summary>State-variable (Chamberlin): two integrators.</summary>
    StateVariable,

    /// <summary>Zero-delay feedback: recomputed from the filter parameters, not converted.</summary>
    ZeroDelay
}

public sealed class Biquad
{
    // Normalised coefficients: a[0] is 1 after config_filter divides through.
    private double a1, a2;
    private double b0, b1, b2;

    /// <summary>
    /// <c>a_double[0]</c>, which every form but the zero-delay one leaves at 1.
    /// </summary>
    /// <remarks>
    /// Kept as a field because <see cref="BiquadTransform.ZeroDelay"/> is the one form whose
    /// <c>a[0]</c> is load-bearing: it recomputes the triple as
    /// <c>a0 = 1/(1 + g*(g + k))</c>, <c>a1 = g*a0</c>, <c>a2 = g*a1</c>, and the recurrence
    /// reads all three. Dropping it on the assumption that normalisation always makes it 1 would
    /// break that form alone, and silently.
    /// </remarks>
    private double a0Transformed = 1.0;

    /// <summary>Which recurrence <see cref="Process"/> runs.</summary>
    private readonly BiquadTransform transform;

    // The history, as the C's four-element cache: fcache[0..3] = i1, i2, o1, o2.
    private double i1, i2, o1, o2;

    private readonly int channels;
    private readonly double[] cache;

    /// <summary>Whether the filter passes audio through untouched.</summary>
    /// <remarks>
    /// The C's <c>bypass</c>: set when the centre frequency is outside <c>(0, nyquist]</c> or the
    /// width is not positive. It warns and passes through rather than producing nonsense, and so
    /// does this — but the flag is public, because a silently bypassed equaliser is a control the
    /// listener moves with no effect.
    /// </remarks>
    public bool IsBypassed { get; }

    /// <summary>The normalised coefficients, for a gate to compare against the C's.</summary>
    public (double A1, double A2, double B0, double B1, double B2) Coefficients => (a1, a2, b0, b1, b2);

    /// <summary>Dry/wet mix, <c>mix</c> in the C. 1 is fully filtered, which is the default.</summary>
    public double Mix { get; init; } = 1.0;

    /// <summary>
    /// Configures a peaking equaliser, as <c>config_filter</c> does for
    /// <c>filter_type == equalizer</c>.
    /// </summary>
    /// <param name="sampleRate">Samples per second.</param>
    /// <param name="channels">Interleaved channel count; each gets its own history.</param>
    /// <param name="frequency">Centre frequency in Hz.</param>
    /// <param name="width">Width, interpreted per <paramref name="widthType"/>.</param>
    /// <param name="gainDb">Gain at the centre frequency, in dB.</param>
    /// <param name="widthType">Default <see cref="BiquadWidthType.QFactor"/>, as the C's is.</param>
    /// <param name="filterType">
    /// Which filter. Default <see cref="BiquadFilterType.Equalizer"/>, which is what this type
    /// was originally and the only one with no shelf.
    /// </param>
    /// <param name="poles">
    /// One or two, as the C's <c>poles</c> option. Two is the default and is ignored by the
    /// equalizer, which has no one-pole form.
    /// </param>
    public Biquad(int sampleRate, int channels, double frequency, double width, double gainDb,
                  BiquadWidthType widthType = BiquadWidthType.QFactor,
                  BiquadFilterType filterType = BiquadFilterType.Equalizer,
                  int poles = 2,
                  bool constantSkirtGain = false,
                  BiquadTransform transform = BiquadTransform.DirectFormI)
    {
        this.transform = transform;
        if (poles is not (1 or 2))
        {
            // Unknown input fails loudly: the C's option range is 1 to 2, and a third value would
            // otherwise silently take the two-pole branch.
            throw new ArgumentOutOfRangeException(nameof(poles), poles,
                "A biquad has one or two poles, as the filter's own option range says.");
        }

        // The passes, the band filters and the all-pass have NO gain option in ffmpeg at all, so
        // a gain handed to one here would be silently discarded and the caller would believe its
        // filter was also boosting. Refused rather than ignored.
        bool gainless = filterType is BiquadFilterType.LowPass or BiquadFilterType.HighPass
                                   or BiquadFilterType.BandPass or BiquadFilterType.BandReject
                                   or BiquadFilterType.AllPass;
        if (gainless && gainDb != 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(gainDb), gainDb,
                $"{filterType} has no gain — ffmpeg's filter does not expose one — so a non-zero "
              + "gain would be discarded. Use an equalizer or a shelf to change level.");
        }

        if (constantSkirtGain && filterType != BiquadFilterType.BandPass)
        {
            throw new ArgumentOutOfRangeException(nameof(constantSkirtGain),
                $"constant skirt gain is the band pass's `csg` option; {filterType} has no such "
              + "setting, and accepting it here would suggest it did something.");
        }

        // Only four of ffmpeg's filters expose `poles`, and the all-pass exposes the same choice
        // under the name `order`. The equalizer, the band pass and the band reject have neither,
        // and each has exactly one form — so a caller asking for one pole there was being given a
        // two-pole filter in silence. Refused for the same reason the gain is: the alternative is
        // a parameter that reads as honoured and is not. Found by the gate, which could not build
        // an ffmpeg command line for `bandreject=...:p=2` because no such option exists.
        bool hasPolesChoice = filterType is BiquadFilterType.Bass or BiquadFilterType.LowShelf
                                         or BiquadFilterType.Treble or BiquadFilterType.HighShelf
                                         or BiquadFilterType.TiltShelf
                                         or BiquadFilterType.LowPass or BiquadFilterType.HighPass
                                         or BiquadFilterType.AllPass;
        if (!hasPolesChoice && poles != 2)
        {
            throw new ArgumentOutOfRangeException(nameof(poles), poles,
                $"{filterType} has only one form — ffmpeg exposes neither `poles` nor `order` for "
              + "it — so asking for a different pole count would be ignored rather than honoured.");
        }

        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));

        this.channels = channels;
        cache = new double[channels * 4];

        // 10^(gain/40) through ff_exp10, NOT Math.Pow(10, x). The 40 is not a typo for 20 — see
        // the remarks on the type — and the function matters as much as the exponent.
        // The C's first line of config_filter, and it is easy to read straight past:
        //     double gain = s->gain * ((s->filter_type == tiltshelf) + 1.);
        //     double A = ff_exp10(gain / 40);
        // A boolean promoted to a double and used as an arithmetic multiplier, so the TILT gets
        // twice the gain before the exponent is applied — which is why the state-variable form of
        // the same filter spells its exponent /20 where every other type uses /40.
        //
        // This was found by probing rather than by reading. Having read the switch as a
        // fall-through from tiltshelf into lowshelf with the default beta, the obvious conclusion
        // was that the two filters are identical at poles = 2 and that this was an ffmpeg quirk
        // worth recording. ffmpeg's own output says otherwise: the two differ from the ninth byte.
        double effectiveGainDb = gainDb * (filterType == BiquadFilterType.TiltShelf ? 2.0 : 1.0);
        double amplitude = FfExp10(effectiveGainDb / 40.0);
        double w0 = 2 * Math.PI * frequency / sampleRate;

        // The C's bypass condition, with its own `reset` argument true — which it is on the first
        // configuration, the only one this type does.
        IsBypassed = (w0 > Math.PI || w0 <= 0.0) || width <= 0.0;
        if (IsBypassed)
        {
            b0 = 1;
            return;
        }

        double alpha = ConvertWidthToAlpha(widthType, width, frequency, sampleRate, w0, amplitude);
        double a0;

        if (filterType == BiquadFilterType.Equalizer)
        {
            a0 = 1 + alpha / amplitude;
            a1 = -2 * Math.Cos(w0);
            a2 = 1 - alpha / amplitude;
            b0 = 1 + alpha * amplitude;
            b1 = -2 * Math.Cos(w0);
            b2 = 1 - alpha * amplitude;
        }
        else if (filterType is BiquadFilterType.LowPass or BiquadFilterType.HighPass
                            or BiquadFilterType.BandPass or BiquadFilterType.BandReject
                            or BiquadFilterType.AllPass)
        {
            // None of these has a gain, so `amplitude` is 1 throughout and appears nowhere below.
            // The constructor refuses a non-zero gain for them rather than ignoring it, because a
            // caller that passed one would otherwise believe its low pass was also boosting.
            double cosW0 = Math.Cos(w0);

            switch (filterType)
            {
                case BiquadFilterType.LowPass when poles == 1:
                    // A genuine one-pole IIR, built from exp(-w0) rather than from alpha — this
                    // is not the two-pole form with a term dropped.
                    a0 = 1;
                    a1 = -Math.Exp(-w0);
                    a2 = 0;
                    b0 = 1 + a1;
                    b1 = 0;
                    b2 = 0;
                    break;

                case BiquadFilterType.LowPass:
                    a0 = 1 + alpha;
                    a1 = -2 * cosW0;
                    a2 = 1 - alpha;
                    b0 = (1 - cosW0) / 2;
                    b1 = 1 - cosW0;
                    b2 = (1 - cosW0) / 2;
                    break;

                case BiquadFilterType.HighPass when poles == 1:
                    a0 = 1;
                    a1 = -Math.Exp(-w0);
                    a2 = 0;
                    // b0 reads the a1 just written, and b1 the b0 — the C assigns through the
                    // array, so the order of these four lines is load-bearing.
                    b0 = (1 - a1) / 2;
                    b1 = -b0;
                    b2 = 0;
                    break;

                case BiquadFilterType.HighPass:
                    a0 = 1 + alpha;
                    a1 = -2 * cosW0;
                    a2 = 1 - alpha;
                    b0 = (1 + cosW0) / 2;
                    b1 = -(1 + cosW0);
                    b2 = (1 + cosW0) / 2;
                    break;

                case BiquadFilterType.BandPass:
                    a0 = 1 + alpha;
                    a1 = -2 * cosW0;
                    a2 = 1 - alpha;

                    // Constant skirt gain against constant peak gain: the C's `csg` option. The
                    // denominators are identical and only the numerator changes, so the two are
                    // the same filter at different normalisations — and the default is 0, peak.
                    if (constantSkirtGain)
                    {
                        b0 = Math.Sin(w0) / 2;
                        b1 = 0;
                        b2 = -Math.Sin(w0) / 2;
                    }
                    else
                    {
                        b0 = alpha;
                        b1 = 0;
                        b2 = -alpha;
                    }
                    break;

                case BiquadFilterType.BandReject:
                    a0 = 1 + alpha;
                    a1 = -2 * cosW0;
                    a2 = 1 - alpha;
                    b0 = 1;
                    b1 = -2 * cosW0;
                    b2 = 1;
                    break;

                case BiquadFilterType.AllPass when poles == 1:
                    // K is tan(w0 / 2), computed with the rest of the shared setup in the C.
                    double k = Math.Tan(w0 / 2.0);
                    a0 = 1.0;
                    a1 = -(1.0 - k) / (1.0 + k);
                    a2 = 0.0;
                    // Again assigned through the array: b0 takes the a1 above and b1 takes a0.
                    b0 = a1;
                    b1 = a0;
                    b2 = 0.0;
                    break;

                default:    // AllPass, second order
                    a0 = 1 + alpha;
                    a1 = -2 * cosW0;
                    a2 = 1 - alpha;
                    b0 = 1 - alpha;
                    b1 = -2 * cosW0;
                    b2 = 1 + alpha;
                    break;
            }
        }
        else if (poles == 1)
        {
            // The one-pole shelf, which is a different filter and not an approximation of the
            // two-pole one: a[2] and b[2] are zero, so it is first order. Note the C recomputes
            // A here as ff_exp10(gain / 20) — a LOCAL `double A` shadowing the outer one, so the
            // /40 above does not apply on this path. Reading past that shadow would make every
            // one-pole shelf wrong by half its gain in dB, and it is the kind of thing a gate
            // over only the default poles=2 would never see.
            // The C's local A here is ff_exp10(gain / 20) where `gain` is the DOUBLED local
            // above, not s->gain — so a one-pole tilt raises 10^(gain/10). Both the shadowing and
            // the doubling have to be carried, and missing either is a gain error of exactly a
            // factor of two in the exponent.
            double shelfAmplitude = FfExp10(effectiveGainDb / 20.0);
            bool low = filterType is BiquadFilterType.Bass or BiquadFilterType.LowShelf
                                   or BiquadFilterType.TiltShelf;

            double ro = low
                ? -Math.Sin(w0 / 2.0 - Math.PI / 4.0) / Math.Sin(w0 / 2.0 + Math.PI / 4.0)
                : Math.Sin(w0 / 2.0 - Math.PI / 4.0) / Math.Sin(w0 / 2.0 + Math.PI / 4.0);

            double n = (shelfAmplitude + 1) / (shelfAmplitude - 1);

            // A == 1 exactly means a gain of 0 dB, where n is infinite; the C tests for it rather
            // than letting the square root below meet an infinity.
            double alpha1 = shelfAmplitude == 1.0
                ? 0.0
                : n - Math.Sign(n) * Math.Sqrt(n * n - 1);

            double beta0 = ((1 + shelfAmplitude) + (1 - shelfAmplitude) * alpha1) * 0.5;
            double beta1 = ((1 - shelfAmplitude) + (1 + shelfAmplitude) * alpha1) * 0.5;

            a0 = 1 + ro * alpha1;
            a1 = low ? -ro - alpha1 : ro + alpha1;
            a2 = 0;
            b0 = beta0 + ro * beta1;
            b1 = low ? -beta1 - ro * beta0 : beta1 + ro * beta0;
            b2 = 0;
        }
        else
        {
            // The two-pole shelf. `beta` is 2*sqrt(A) for the plain shelves and something else
            // for bass and treble — and in the C that difference is expressed as a deliberate
            // FALL-THROUGH: `case bass:` assigns beta and drops into `case lowshelf:`. C# has no
            // fall-through, so the distinction is computed here and the shared body below is
            // genuinely shared rather than duplicated per type.
            double beta = filterType is BiquadFilterType.Bass or BiquadFilterType.Treble
                ? Math.Sqrt((amplitude * amplitude + 1) - (amplitude - 1) * (amplitude - 1))
                : 2 * Math.Sqrt(amplitude);

            double cosW0 = Math.Cos(w0);

            if (filterType is BiquadFilterType.Bass or BiquadFilterType.LowShelf
                            or BiquadFilterType.TiltShelf)
            {
                a0 = (amplitude + 1) + (amplitude - 1) * cosW0 + beta * alpha;
                a1 = -2 * ((amplitude - 1) + (amplitude + 1) * cosW0);
                a2 = (amplitude + 1) + (amplitude - 1) * cosW0 - beta * alpha;
                b0 = amplitude * ((amplitude + 1) - (amplitude - 1) * cosW0 + beta * alpha);
                b1 = 2 * amplitude * ((amplitude - 1) - (amplitude + 1) * cosW0);
                b2 = amplitude * ((amplitude + 1) - (amplitude - 1) * cosW0 - beta * alpha);
            }
            else
            {
                a0 = (amplitude + 1) - (amplitude - 1) * cosW0 + beta * alpha;
                a1 = 2 * ((amplitude - 1) - (amplitude + 1) * cosW0);
                a2 = (amplitude + 1) - (amplitude - 1) * cosW0 - beta * alpha;
                b0 = amplitude * ((amplitude + 1) + (amplitude - 1) * cosW0 + beta * alpha);
                b1 = -2 * amplitude * ((amplitude - 1) + (amplitude + 1) * cosW0);
                b2 = amplitude * ((amplitude + 1) + (amplitude - 1) * cosW0 - beta * alpha);
            }
        }

        // config_filter divides every coefficient by a[0], including a[0] itself.
        a1 /= a0;
        a2 /= a0;
        b0 /= a0;
        b1 /= a0;
        b2 /= a0;

        // And then a SECOND switch, after that division and after the normalize block, with one
        // case in it: the tilt divides its numerator by A. That is what makes it a tilt rather
        // than a shelf - the doubled gain lifts one end and this division drops the other, so the
        // two ends move in opposite directions about the centre frequency.
        //
        // Found because the gate would not pass and the impulse response said why. Reading the
        // coefficient switch alone gives a b0 of 1.282670769 here; ffmpeg's first impulse sample
        // is 0.642858207, and the ratio between them is exactly A. Three readings of this filter
        // were wrong before that measurement - that it was identical to lowshelf, then that the
        // gain doubling was the whole difference, then that it might use the high-shelf body -
        // and an impulse response settled it in one run where more reading had not.
        if (filterType == BiquadFilterType.TiltShelf)
        {
            b0 /= amplitude;
            b1 /= amplitude;
            b2 /= amplitude;
        }

        // The C's `normalize` block is NOT applied: MIX_CHANNELS_NORMALIZE_OPTION(1, "all", 0)
        // sets it to 0 for the equalizer, so ffmpeg skips it, and a port that always applied it
        // would differ on every call.

        // And LAST, after the a[0] division, the normalize block and the tilt division, the
        // coefficients are converted for whichever recurrence will run them. The order is the
        // C's and it matters: converting before the tilt division would feed the lattice a
        // numerator that is A times too large.
        switch (transform)
        {
            case BiquadTransform.Lattice:
                ConvertDirectToLattice();
                break;

            case BiquadTransform.StateVariable:
                ConvertDirectToStateVariable();
                break;

            case BiquadTransform.ZeroDelay:
                ConvertDirectToZeroDelay(sampleRate, frequency, width, gainDb, widthType,
                                        filterType, constantSkirtGain);
                break;

            case BiquadTransform.DirectFormI:
            case BiquadTransform.DirectFormII:
            case BiquadTransform.TransposedDirectFormI:
            case BiquadTransform.TransposedDirectFormII:
                // These four run the coefficients as computed; there is nothing to convert.
                break;

            default:
                // Unknown input fails loudly, as every format switch in this tree must.
                throw new ArgumentOutOfRangeException(
                    nameof(transform), transform,
                    "no conversion is defined for this transform, so it would silently run the "
                    + "direct-form coefficients through the wrong recurrence");
        }
    }

    /// <summary>
    /// <c>convert_dir2latt</c>: the transfer function as a reflection pair and three taps.
    /// </summary>
    /// <remarks>
    /// <b>Read the assignment order.</b> <c>k0</c> is computed from <c>a[1]</c> and <c>v1</c> from
    /// <c>a[1]</c> as well, and both are needed before <c>a[1]</c> is overwritten with <c>k0</c> —
    /// so every value is computed first and only then stored. Doing it in place, assignment by
    /// assignment, feeds the new <c>k0</c> into <c>v1</c> and produces a filter that is stable and
    /// wrong.
    /// </remarks>
    private void ConvertDirectToLattice()
    {
        double k1 = a2;
        double k0 = a1 / (1.0 + k1);
        double v2 = b2;
        double v1 = b1 - v2 * a1;
        double v0 = b0 - v1 * k0 - v2 * k1;

        a1 = k0;
        a2 = k1;
        b0 = v0;
        b1 = v1;
        b2 = v2;
    }

    /// <summary>
    /// <c>convert_dir2svf</c>: the transfer function for the two-integrator form.
    /// </summary>
    /// <remarks>
    /// The same in-place hazard as the lattice: <c>b[0]</c> appears on the right of both new
    /// numerator terms and is itself overwritten, so the whole set is computed before any of it
    /// is stored. Note also that the denominator pair is <b>negated</b> here, which the
    /// recurrence then uses directly rather than negating again.
    /// </remarks>
    private void ConvertDirectToStateVariable()
    {
        double na1 = -a1;
        double na2 = -a2;
        double nb0 = b1 - a1 * b0;
        double nb1 = b2 - a2 * b0;
        double nb2 = b0;

        a1 = na1;
        a2 = na2;
        b0 = nb0;
        b1 = nb1;
        b2 = nb2;
    }


    /// <summary>
    /// <c>convert_dir2zdf</c>: the zero-delay form, recomputed and not converted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This discards every coefficient computed above and starts again</b> from the frequency,
    /// width and gain. It is the one transform that does, and it is not an optimisation — the
    /// zero-delay topology is parameterised by a warped frequency <c>g = tan(pi f / fs)</c> and a
    /// damping <c>k</c>, which no amount of algebra recovers from a normalised transfer function
    /// without losing exactly the numerical behaviour the form exists to provide. A port that
    /// tried to convert would be wrong for every filter type.
    /// </para>
    /// <para>
    /// <b>The width is reinterpreted as a Q factor</b>, not as the alpha the direct forms use, so
    /// it needs its own conversion — <see cref="ConvertWidthToQFactor"/> — and the two are not
    /// interchangeable.
    /// </para>
    /// <para>
    /// Two filter types are special. The tilt uses <c>gain / 20</c> rather than <c>/ 40</c> and
    /// divides all three numerator taps by <c>A</c> — the doubling and the division that the
    /// direct form applies in two separate places are both built in here from the start. And the
    /// band-pass honours constant-skirt gain by substituting 1 for <c>k</c> in the middle tap,
    /// which is the only place that option reaches this form.
    /// </para>
    /// </remarks>
    private void ConvertDirectToZeroDelay(int sampleRate, double frequency, double width,
                                          double gainDb, BiquadWidthType widthType,
                                          BiquadFilterType filterType, bool constantSkirtGain)
    {
        double q = ConvertWidthToQFactor(width, frequency, gainDb, sampleRate, widthType);
        double g, k, amplitude;
        double na0, na1, na2;
        double m0, m1, m2;

        switch (filterType)
        {
            case BiquadFilterType.Equalizer:
                amplitude = FfExp10(gainDb / 40.0);
                g = Math.Tan(Math.PI * frequency / sampleRate);
                // The equaliser folds the gain into the DAMPING rather than the taps, which is
                // why its middle tap carries A*A - 1 and the others are 1 and 0.
                k = 1.0 / (q * amplitude);
                na0 = 1.0 / (1.0 + g * (g + k));
                na1 = g * na0;
                na2 = g * na1;
                m0 = 1.0;
                m1 = k * (amplitude * amplitude - 1.0);
                m2 = 0.0;
                break;

            case BiquadFilterType.Bass:
            case BiquadFilterType.LowShelf:
                amplitude = FfExp10(gainDb / 40.0);
                g = Math.Tan(Math.PI * frequency / sampleRate) / Math.Sqrt(amplitude);
                k = 1.0 / q;
                na0 = 1.0 / (1.0 + g * (g + k));
                na1 = g * na0;
                na2 = g * na1;
                m0 = 1.0;
                m1 = k * (amplitude - 1.0);
                m2 = amplitude * amplitude - 1.0;
                break;

            case BiquadFilterType.TiltShelf:
                // gain / 20, not / 40 - the doubling the direct form applies separately is here
                // from the start - and every tap divided by A, which is the other half of a tilt.
                amplitude = FfExp10(gainDb / 20.0);
                g = Math.Tan(Math.PI * frequency / sampleRate) / Math.Sqrt(amplitude);
                k = 1.0 / q;
                na0 = 1.0 / (1.0 + g * (g + k));
                na1 = g * na0;
                na2 = g * na1;
                m0 = 1.0 / amplitude;
                m1 = k * (amplitude - 1.0) / amplitude;
                m2 = (amplitude * amplitude - 1.0) / amplitude;
                break;

            case BiquadFilterType.Treble:
            case BiquadFilterType.HighShelf:
                amplitude = FfExp10(gainDb / 40.0);
                // MULTIPLIED by sqrt(A) where the low shelf divides: that is the whole of what
                // makes it the high shelf in this form.
                g = Math.Tan(Math.PI * frequency / sampleRate) * Math.Sqrt(amplitude);
                k = 1.0 / q;
                na0 = 1.0 / (1.0 + g * (g + k));
                na1 = g * na0;
                na2 = g * na1;
                m0 = amplitude * amplitude;
                m1 = k * (1.0 - amplitude) * amplitude;
                m2 = 1.0 - amplitude * amplitude;
                break;

            case BiquadFilterType.BandPass:
                g = Math.Tan(Math.PI * frequency / sampleRate);
                k = 1.0 / q;
                na0 = 1.0 / (1.0 + g * (g + k));
                na1 = g * na0;
                na2 = g * na1;
                m0 = 0.0;
                // The only place constant-skirt gain reaches the zero-delay form.
                m1 = constantSkirtGain ? 1.0 : k;
                m2 = 0.0;
                break;

            case BiquadFilterType.BandReject:
                g = Math.Tan(Math.PI * frequency / sampleRate);
                k = 1.0 / q;
                na0 = 1.0 / (1.0 + g * (g + k));
                na1 = g * na0;
                na2 = g * na1;
                m0 = 1.0;
                m1 = -k;
                m2 = 0.0;
                break;

            case BiquadFilterType.LowPass:
                g = Math.Tan(Math.PI * frequency / sampleRate);
                k = 1.0 / q;
                na0 = 1.0 / (1.0 + g * (g + k));
                na1 = g * na0;
                na2 = g * na1;
                m0 = 0.0;
                m1 = 0.0;
                m2 = 1.0;
                break;

            case BiquadFilterType.HighPass:
                g = Math.Tan(Math.PI * frequency / sampleRate);
                k = 1.0 / q;
                na0 = 1.0 / (1.0 + g * (g + k));
                na1 = g * na0;
                na2 = g * na1;
                m0 = 1.0;
                m1 = -k;
                m2 = -1.0;
                break;

            case BiquadFilterType.AllPass:
                g = Math.Tan(Math.PI * frequency / sampleRate);
                k = 1.0 / q;
                na0 = 1.0 / (1.0 + g * (g + k));
                na1 = g * na0;
                na2 = g * na1;
                m0 = 1.0;
                m1 = -2.0 * k;
                m2 = 0.0;
                break;

            default:
                // The C asserts here. This throws, because the zero-delay form has no fallback
                // that could be right: it never reads the computed coefficients, so an unhandled
                // filter type would run with whatever these locals happened to hold.
                throw new ArgumentOutOfRangeException(
                    nameof(filterType), filterType,
                    "the zero-delay transform recomputes its coefficients per filter type and "
                    + "has no case for this one, so it cannot be run");
        }

        a0Transformed = na0;
        a1 = na1;
        a2 = na2;
        b0 = m0;
        b1 = m1;
        b2 = m2;
    }

    /// <summary>
    /// <c>convert_width2qfactor</c>: the width as a Q factor.
    /// </summary>
    /// <remarks>
    /// <b>Not the same conversion the direct forms use.</b> They turn the width into
    /// <c>alpha</c>, which already carries <c>sin(w0)</c> and a factor of two; this returns a bare
    /// Q. Using one where the other is wanted gives a filter whose resonance is wrong by a factor
    /// that varies with frequency, which looks like a mis-tuned filter rather than a bug.
    /// The slope case is also the only one that depends on the gain.
    /// </remarks>
    private static double ConvertWidthToQFactor(double width, double frequency, double gainDb,
                                                double sampleRate, BiquadWidthType widthType)
    {
        double w0 = 2.0 * Math.PI * frequency / sampleRate;
        double amplitude = FfExp10(gainDb / 40.0);

        return widthType switch
        {
            BiquadWidthType.None or BiquadWidthType.QFactor => width,
            BiquadWidthType.Hertz => frequency / width,
            BiquadWidthType.Kilohertz => frequency / (width * 1000.0),
            BiquadWidthType.Octave =>
                1.0 / (2.0 * Math.Sinh(Math.Log(2.0) / 2.0 * width * w0 / Math.Sin(w0))),
            BiquadWidthType.Slope =>
                1.0 / Math.Sqrt((amplitude + 1.0 / amplitude) * (1.0 / width - 1.0) + 2.0),
            _ => throw new ArgumentOutOfRangeException(
                nameof(widthType), widthType,
                "no Q-factor conversion is defined for this width type")
        };
    }

    /// <summary><c>log_2 10</c>, as <c>M_LOG2_10</c> in <c>libavutil/mathematics.h</c>.</summary>
    private const double Log2Of10 = 3.32192809488736234787;

    /// <summary>
    /// <c>ff_exp10</c> from <c>libavutil/ffmath.h</c>: <c>exp2(M_LOG2_10 * x)</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Not <c>Math.Pow(10, x)</c>.</b> FFmpeg's own comment says this is "by no means
    /// correctly rounded" and is "meant as a fast, reasonably accurate approximation", with a
    /// relative error around 1e-13 — so it deliberately differs from a correctly-rounded power in
    /// the last bits, and a port that used the accurate function would differ from ffmpeg by
    /// exactly that much.
    /// </para>
    /// <para>
    /// <b>This did not fix anything measurable, and saying so is the point.</b> It was first
    /// written as <c>Math.Pow(10, x)</c>, and when the gate failed at the two most resonant
    /// settings this looked like the obvious cause — a last-bit coefficient difference compounding
    /// through a feedback loop. Switching to <c>ff_exp10</c> changed the figures by nothing at
    /// all: 3.654e-5 before and 3.654e-5 after, identical to four significant figures. The actual
    /// cause was the accumulator's precision, in <see cref="ProcessChannel"/>.
    /// </para>
    /// <para>
    /// It stays because it is what the C calls and the two can differ on other inputs, not
    /// because it repaired a failure. A fix credited to the wrong change is worse than no comment,
    /// since the next person reads it as evidence.
    /// </para>
    /// <para>
    /// This is the second FFmpeg maths helper in this project that is not the obvious function:
    /// <c>av_bessel_i0</c> is a minimax rational approximation where the tree's own
    /// <c>BesselI0</c> were series. Reach for the C's helper, not the one with the same name in
    /// the standard library.
    /// </para>
    /// </remarks>
    private static double FfExp10(double x) => double.Exp2(Log2Of10 * x);

    /// <summary>
    /// <c>convert_width2qfactor</c>, folded into the <c>alpha</c> each width type produces.
    /// </summary>
    /// <remarks>
    /// The C computes <c>alpha</c> directly per width type in <c>config_filter</c> rather than
    /// going through a Q factor for all of them, so that is what is reproduced. <c>Slope</c> is
    /// the one that genuinely needs the Q-factor route, and it is the only one expressed that way
    /// here for the same reason.
    /// </remarks>
    private static double ConvertWidthToAlpha(BiquadWidthType widthType, double width,
                                              double frequency, int sampleRate, double w0,
                                              double amplitude)
    {
        switch (widthType)
        {
            case BiquadWidthType.None:
                return 0.0;

            case BiquadWidthType.Hertz:
                return Math.Sin(w0) / (2 * frequency / width);

            case BiquadWidthType.Kilohertz:
                return Math.Sin(w0) / (2 * frequency / (width * 1000));

            case BiquadWidthType.Octave:
                return Math.Sin(w0) * Math.Sinh(Math.Log(2.0) / 2 * width * w0 / Math.Sin(w0));

            case BiquadWidthType.QFactor:
                return Math.Sin(w0) / (2 * width);

            case BiquadWidthType.Slope:
                // The C's own expression: config_filter writes
                // `alpha = sin(w0) / 2 * sqrt((A + 1/A) * (1/width - 1) + 2)` directly, rather
                // than going through convert_width2qfactor's reciprocal.
                //
                // It was written the reciprocal way first, and MEASURING SAID IT MADE NO
                // DIFFERENCE: both forms give bit-identical output on every width type the gate
                // covers. The argument for this form is faithfulness to the text, not a defect it
                // repaired — the extra reciprocal and division could differ in principle and do
                // not here. Said plainly because the same thing happened with ff_exp10 in this
                // file, and a change credited with a fix it did not make reads as evidence.
                return Math.Sin(w0) / 2 * Math.Sqrt(
                    (amplitude + 1.0 / amplitude) * (1.0 / width - 1.0) + 2.0);

            default:
                // The C asserts here. An unhandled width type must not fall through to a
                // plausible default, which would be a different filter reported as the one asked
                // for.
                throw new ArgumentOutOfRangeException(nameof(widthType), widthType,
                    "Unhandled biquad width type.");
        }
    }

    /// <summary>
    /// Filters interleaved samples in place, one independent history per channel.
    /// </summary>
    /// <remarks>
    /// The per-channel loop is outside the sample loop, as the C's is: each channel is a separate
    /// filter instance over a strided view, so interleaving does not mix their histories.
    /// </remarks>
    public void Process(Span<float> interleaved)
    {
        if (IsBypassed || interleaved.IsEmpty)
            return;

        int frames = interleaved.Length / channels;
        if (frames == 0)
            return;

        for (int channel = 0; channel < channels; channel++)
        {
            switch (transform)
            {
                case BiquadTransform.DirectFormI:
                    ProcessChannel(interleaved, channel, frames);
                    break;
                case BiquadTransform.DirectFormII:
                    ProcessChannelDirectII(interleaved, channel, frames);
                    break;
                case BiquadTransform.TransposedDirectFormI:
                    ProcessChannelTransposedI(interleaved, channel, frames);
                    break;
                case BiquadTransform.TransposedDirectFormII:
                    ProcessChannelTransposedII(interleaved, channel, frames);
                    break;
                case BiquadTransform.Lattice:
                    ProcessChannelLattice(interleaved, channel, frames);
                    break;
                case BiquadTransform.StateVariable:
                    ProcessChannelStateVariable(interleaved, channel, frames);
                    break;
                case BiquadTransform.ZeroDelay:
                    ProcessChannelZeroDelay(interleaved, channel, frames);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(transform), transform,
                        "this transform has no recurrence, so it would pass audio through "
                        + "unfiltered - which is worse than refusing, because it sounds like a "
                        + "control that does nothing");
            }
        }
    }

    /// <summary>
    /// <c>BIQUAD_FILTER</c>'s direct-form-I body, for one channel.
    /// </summary>
    private void ProcessChannel(Span<float> interleaved, int channel, int frames)
    {
        int slot = channel * 4;

        // FLOAT throughout, not double. BIQUAD_FILTER(flt, float, float, ...) at
        // af_biquads.c:279 makes ftype float for float samples, so the coefficients, the history
        // and the accumulation are all single precision — and af_biquads.c:1183 narrows the
        // coefficients from the double computation rather than keeping them.
        //
        // Filtering in double was the first version and is "more accurate" in the way that
        // always means wrong here: five of the seven gate settings still agreed to 1e-7, and the
        // two most resonant ones — 100 Hz at Q=1 and 1 kHz at Q=5 — came out 3.7e-5 and 7.2e-6
        // adrift. A resonant biquad feeds its own output back, so the precision of the recursion
        // compounds, and those are exactly the settings a graphic equaliser exists to provide.
        float ci1 = (float)cache[slot], ci2 = (float)cache[slot + 1];
        float co1 = (float)cache[slot + 2], co2 = (float)cache[slot + 3];

        float fb0 = (float)b0, fb1 = (float)b1, fb2 = (float)b2;

        // Negated ONCE, as the macro does, so the inner loop only adds.
        float na1 = (float)-a1;
        float na2 = (float)-a2;

        float wet = (float)Mix;
        float dry = 1f - wet;

        int i = 0;

        // Unrolled by two so the history pair swaps roles rather than being shifted. The second
        // half uses the same coefficients against the other slots, which is why nothing moves.
        for (; i + 1 < frames; i++)
        {
            int at = i * channels + channel;
            float x = interleaved[at];

            co2 = ci2 * fb2 + ci1 * fb1 + x * fb0 + co2 * na2 + co1 * na1;
            ci2 = x;
            interleaved[at] = co2 * wet + ci2 * dry;

            i++;
            at = i * channels + channel;
            x = interleaved[at];

            co1 = ci1 * fb2 + ci2 * fb1 + x * fb0 + co1 * na2 + co2 * na1;
            ci1 = x;
            interleaved[at] = co1 * wet + ci1 * dry;
        }

        // The odd final sample, which the C handles with the same shuffle it uses to store the
        // cache: i2 takes i1's value, o2 takes o1's, and the new results become i1 and o1.
        if (i < frames)
        {
            int at = i * channels + channel;
            float x = interleaved[at];

            float o0 = ci2 * fb2 + ci1 * fb1 + x * fb0 + co2 * na2 + co1 * na1;
            ci2 = ci1;
            ci1 = x;
            co2 = co1;
            co1 = o0;
            interleaved[at] = o0 * wet + x * dry;
        }

        cache[slot] = ci1;
        cache[slot + 1] = ci2;
        cache[slot + 2] = co1;
        cache[slot + 3] = co2;
    }

    /// <summary>Clears the filter's history, as reconfiguring with reset does.</summary>
    /// <summary>
    /// <c>BIQUAD_DII_FILTER</c>: direct form II, for one channel.
    /// </summary>
    /// <remarks>
    /// Two state values instead of four, because the accumulator <c>w0</c> is reused as the next
    /// step's <c>w1</c>. The denominator pair is negated once up front, as the C does, so the
    /// recurrence adds where the transfer function subtracts.
    /// </remarks>
    private void ProcessChannelDirectII(Span<float> interleaved, int channel, int frames)
    {
        int slot = channel * 4;

        float a1f = (float)-a1, a2f = (float)-a2;
        float b0f = (float)b0, b1f = (float)b1, b2f = (float)b2;
        float wet = (float)Mix, dry = 1f - wet;

        float w1 = (float)cache[slot], w2 = (float)cache[slot + 1];

        for (int i = 0; i < frames; i++)
        {
            int index = i * channels + channel;
            float input = interleaved[index];

            float w0 = input + a1f * w1 + a2f * w2;
            float output = b0f * w0 + b1f * w1 + b2f * w2;
            w2 = w1;
            w1 = w0;

            interleaved[index] = output * wet + input * dry;
        }

        cache[slot] = w1;
        cache[slot + 1] = w2;
    }

    /// <summary>
    /// <c>BIQUAD_TDI_FILTER</c>: transposed direct form I, for one channel.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Four state values and the input itself is filtered.</b> The first thing the loop does is
    /// <c>in = ibuf[i] + s1</c> — the stored state is added to the <i>input</i>, not to the
    /// output — and the dry/wet mix then blends against that modified <c>in</c> rather than
    /// against the original sample. That is not a detail: for any mix below 1 the dry path carries
    /// state, which is the opposite of what "dry" suggests, and it is what the C does.
    /// </para>
    /// <para>
    /// All four next-state values are computed before any is stored, because <c>s2</c> and
    /// <c>s4</c> are read while <c>s1</c> and <c>s3</c> are being replaced.
    /// </para>
    /// </remarks>
    private void ProcessChannelTransposedI(Span<float> interleaved, int channel, int frames)
    {
        int slot = channel * 4;

        float a1f = (float)-a1, a2f = (float)-a2;
        float b0f = (float)b0, b1f = (float)b1, b2f = (float)b2;
        float wet = (float)Mix, dry = 1f - wet;

        float s1 = (float)cache[slot], s2 = (float)cache[slot + 1];
        float s3 = (float)cache[slot + 2], s4 = (float)cache[slot + 3];

        for (int i = 0; i < frames; i++)
        {
            int index = i * channels + channel;

            // The state joins the INPUT here, which is what makes this the transposed form.
            float input = interleaved[index] + s1;

            float t1 = input * a1f + s2;
            float t2 = input * a2f;
            float t3 = input * b1f + s4;
            float t4 = input * b2f;
            float output = b0f * input + s3;

            // Blended against the state-carrying `input`, not the original sample.
            interleaved[index] = output * wet + input * dry;

            s1 = t1;
            s2 = t2;
            s3 = t3;
            s4 = t4;
        }

        cache[slot] = s1;
        cache[slot + 1] = s2;
        cache[slot + 2] = s3;
        cache[slot + 3] = s4;
    }

    /// <summary>
    /// <c>BIQUAD_TDII_FILTER</c>: transposed direct form II, for one channel.
    /// </summary>
    /// <remarks>
    /// The low-noise form, and the one place the output feeds the state: <c>w1</c> and <c>w2</c>
    /// are both computed from <c>out</c>, so the output must be formed before either is updated.
    /// The mix is applied <b>after</b> the state update, so the state carries the unmixed output —
    /// reordering those two lines changes the filter rather than just its level.
    /// </remarks>
    private void ProcessChannelTransposedII(Span<float> interleaved, int channel, int frames)
    {
        int slot = channel * 4;

        float a1f = (float)-a1, a2f = (float)-a2;
        float b0f = (float)b0, b1f = (float)b1, b2f = (float)b2;
        float wet = (float)Mix, dry = 1f - wet;

        float w1 = (float)cache[slot], w2 = (float)cache[slot + 1];

        for (int i = 0; i < frames; i++)
        {
            int index = i * channels + channel;
            float input = interleaved[index];

            float output = b0f * input + w1;
            w1 = b1f * input + w2 + a1f * output;
            w2 = b2f * input + a2f * output;

            interleaved[index] = output * wet + input * dry;
        }

        cache[slot] = w1;
        cache[slot + 1] = w2;
    }

    /// <summary>
    /// <c>BIQUAD_LATT_FILTER</c>: the lattice form, for one channel.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two all-pass sections in cascade, tapped at three points. <c>t0</c> and <c>t1</c> are
    /// reused for both sections, so the second section's <c>t0</c> is computed from the first's —
    /// the reassignment is the cascade, not a shortcut.
    /// </para>
    /// <para>
    /// The output accumulates in a specific order — <c>v2</c> then <c>v1</c> then <c>v0</c> — and
    /// in float that order is part of the result. Summing the three taps in any other order gives
    /// a different last bit, which is exactly what a bit-exact gate measures.
    /// </para>
    /// </remarks>
    private void ProcessChannelLattice(Span<float> interleaved, int channel, int frames)
    {
        int slot = channel * 4;

        // The conversion stored k0/k1 in a1/a2 and v0..v2 in b0..b2.
        float k0 = (float)a1, k1 = (float)a2;
        float v0 = (float)b0, v1 = (float)b1, v2 = (float)b2;
        float wet = (float)Mix, dry = 1f - wet;

        float s0 = (float)cache[slot], s1 = (float)cache[slot + 1];

        for (int i = 0; i < frames; i++)
        {
            int index = i * channels + channel;
            float input = interleaved[index];

            float output = 0f;

            float t0 = input - k1 * s0;
            float t1 = t0 * k1 + s0;
            output += t1 * v2;

            t0 = t0 - k0 * s1;
            t1 = t0 * k0 + s1;
            output += t1 * v1;

            output += t0 * v0;

            s0 = t1;
            s1 = t0;

            interleaved[index] = output * wet + input * dry;
        }

        cache[slot] = s0;
        cache[slot + 1] = s1;
    }

    /// <summary>
    /// <c>BIQUAD_SVF_FILTER</c>: the state-variable form, for one channel.
    /// </summary>
    /// <remarks>
    /// Note which coefficient reaches the output directly: it is <c>b2</c>, which the conversion
    /// set to the <i>original</i> <c>b0</c>. The taps are rotated by the conversion, so reading
    /// this loop against the direct-form coefficients makes it look like the wrong filter.
    /// The denominator pair is used as stored, already negated by the conversion.
    /// </remarks>
    private void ProcessChannelStateVariable(Span<float> interleaved, int channel, int frames)
    {
        int slot = channel * 4;

        float a1f = (float)a1, a2f = (float)a2;
        float b0f = (float)b0, b1f = (float)b1, b2f = (float)b2;
        float wet = (float)Mix, dry = 1f - wet;

        float s0 = (float)cache[slot], s1 = (float)cache[slot + 1];

        for (int i = 0; i < frames; i++)
        {
            int index = i * channels + channel;
            float input = interleaved[index];

            float output = b2f * input + s0;
            float t0 = b0f * input + a1f * s0 + s1;
            float t1 = b1f * input + a2f * s0;
            s0 = t0;
            s1 = t1;

            interleaved[index] = output * wet + input * dry;
        }

        cache[slot] = s0;
        cache[slot + 1] = s1;
    }

    /// <summary>
    /// <c>BIQUAD_ZDF_FILTER</c>: the zero-delay feedback form, for one channel.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The one form that reads <c>a[0]</c>, which <see cref="ConvertDirectToZeroDelay"/> set to
    /// <c>1/(1 + g*(g + k))</c> — the implicit solution of the feedback loop, which is what
    /// "zero delay" means here: the loop is solved algebraically rather than broken with a unit
    /// delay.
    /// </para>
    /// <para>
    /// The state update is <c>b0 = 2*v1 - b0</c> and <c>b1 = 2*v2 - b1</c>: the integrator state
    /// is <i>reflected</i> rather than replaced, and the factor of two is not a gain. Both must be
    /// updated from the old values, so the output is formed first.
    /// </para>
    /// </remarks>
    private void ProcessChannelZeroDelay(Span<float> interleaved, int channel, int frames)
    {
        int slot = channel * 4;

        float a0f = (float)a0Transformed, a1f = (float)a1, a2f = (float)a2;
        float m0 = (float)b0, m1 = (float)b1, m2 = (float)b2;
        float wet = (float)Mix, dry = 1f - wet;

        float state0 = (float)cache[slot], state1 = (float)cache[slot + 1];

        for (int i = 0; i < frames; i++)
        {
            int index = i * channels + channel;
            float input = interleaved[index];

            float v0 = input;
            float v3 = v0 - state1;
            float v1 = a0f * state0 + a1f * v3;
            float v2 = state1 + a1f * state0 + a2f * v3;

            float output = m0 * v0 + m1 * v1 + m2 * v2;

            // Reflected, not replaced. The 2 is part of the integrator, not a level.
            state0 = 2f * v1 - state0;
            state1 = 2f * v2 - state1;

            interleaved[index] = output * wet + input * dry;
        }

        cache[slot] = state0;
        cache[slot + 1] = state1;
    }

    public void Reset() => Array.Clear(cache);
}
