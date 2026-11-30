namespace MediaKernel.Core.Audio;

/// <summary>
/// Fade shapes, translated from <c>enum CurveType</c> in <c>libavfilter/af_afade.c</c>.
/// </summary>
/// <remarks>
/// The names and the numeric values are FFmpeg's, so a caller that knows the
/// <c>afade</c>/<c>acrossfade</c> option names already knows these, and a gate can pass the same
/// string to both sides.
/// </remarks>
public enum FadeCurve
{
    /// <summary>No fade; the gain stays at unity. FFmpeg's <c>nofade</c>.</summary>
    None = -1,

    /// <summary>Linear. FFmpeg's <c>tri</c>, and the default for both sides of a crossfade.</summary>
    Triangular = 0,

    /// <summary>Quarter of a sine wave.</summary>
    QuarterSine,

    /// <summary>Exponential sine wave.</summary>
    ExponentialSine,

    /// <summary>Half of a sine wave.</summary>
    HalfSine,

    /// <summary>Logarithmic.</summary>
    Logarithmic,

    /// <summary>Inverted parabola.</summary>
    InvertedParabola,

    /// <summary>Quadratic.</summary>
    Quadratic,

    /// <summary>Cubic.</summary>
    Cubic,

    /// <summary>Square root.</summary>
    SquareRoot,

    /// <summary>Cube root.</summary>
    CubeRoot,

    /// <summary>Parabola.</summary>
    Parabola,

    /// <summary>Exponential.</summary>
    Exponential,

    /// <summary>Inverted quarter of a sine wave.</summary>
    InvertedQuarterSine,

    /// <summary>Inverted half of a sine wave.</summary>
    InvertedHalfSine,

    /// <summary>Double-exponential seat.</summary>
    DoubleExponentialSeat,

    /// <summary>Double-exponential sigmoid.</summary>
    DoubleExponentialSigmoid,

    /// <summary>Logistic sigmoid.</summary>
    LogisticSigmoid,

    /// <summary>Sine cardinal function.</summary>
    SineCardinal,

    /// <summary>Inverted sine cardinal function.</summary>
    InvertedSineCardinal,

    /// <summary>Quartic.</summary>
    Quartic,

    /// <summary>Quartic root.</summary>
    QuarticRoot,

    /// <summary>Squared quarter of a sine wave.</summary>
    QuarterSineSquared,

    /// <summary>Squared half of a sine wave.</summary>
    HalfSineSquared
}

/// <summary>
/// The gain curve a fade or a crossfade follows.
/// </summary>
public static class AudioFade
{
    /// <summary>
    /// Translation of <c>fade_gain</c> (af_afade.c): the gain at <paramref name="index"/> of
    /// <paramref name="range"/> along the given curve.
    /// </summary>
    /// <param name="curve">Shape of the fade.</param>
    /// <param name="index">Position within the fade, 0 at the start.</param>
    /// <param name="range">Length of the fade in samples per channel.</param>
    /// <param name="silence">Gain at the quiet end. FFmpeg's <c>silence</c>, normally 0.</param>
    /// <param name="unity">Gain at the loud end. FFmpeg's <c>unity</c>, normally 1.</param>
    /// <remarks>
    /// <para>
    /// A fade is a gain curve and nothing else, which is why this is a pure function of the
    /// position rather than anything stateful: a crossfade is two of these summed, a fade-in is
    /// one of them, and a fade-out is one of them read backwards. That last point is easy to get
    /// wrong — FFmpeg's crossfade asks for the fade-out gain at <c>range - 1 - index</c>, not
    /// <c>1 - gain(index)</c>, and for every curve that is not symmetric those two differ.
    /// </para>
    /// <para>
    /// The constants are FFmpeg's and are copied rather than derived: <c>0.6366197723675814</c> is
    /// 2/pi, <c>0.3183098861837907</c> is 1/pi, and <c>-11.512925464970227</c> is 5*ln(0.1). The C
    /// carries the same three with the same comments, and recomputing them here would be a
    /// different number in the last place for no benefit.
    /// </para>
    /// </remarks>
    public static double Gain(FadeCurve curve, long index, long range,
                              double silence = 0.0, double unity = 1.0)
    {
        if (range <= 0)
            return unity;

        double gain = Math.Clamp(1.0 * index / range, 0, 1.0);

        gain = curve switch
        {
            FadeCurve.QuarterSine => Math.Sin(gain * Math.PI / 2.0),

            // 0.6... = 2 / M_PI
            FadeCurve.InvertedQuarterSine => 0.6366197723675814 * Math.Asin(gain),

            FadeCurve.ExponentialSine => 1.0 - Math.Cos(Math.PI / 4.0 * (Cube(2.0 * gain - 1) + 1)),

            FadeCurve.HalfSine => (1.0 - Math.Cos(gain * Math.PI)) / 2.0,

            // 0.3... = 1 / M_PI
            FadeCurve.InvertedHalfSine => 0.3183098861837907 * Math.Acos(1 - 2 * gain),

            // -11.5... = 5*ln(0.1)
            FadeCurve.Exponential => Math.Exp(-11.512925464970227 * (1 - gain)),

            FadeCurve.Logarithmic => Math.Clamp(1 + 0.2 * Math.Log10(gain), 0, 1.0),

            FadeCurve.Parabola => 1 - Math.Sqrt(1 - gain),

            FadeCurve.InvertedParabola => 1 - (1 - gain) * (1 - gain),

            FadeCurve.Quadratic => gain * gain,

            FadeCurve.Cubic => Cube(gain),

            FadeCurve.SquareRoot => Math.Sqrt(gain),

            FadeCurve.CubeRoot => Math.Cbrt(gain),

            FadeCurve.DoubleExponentialSeat => gain <= 0.5
                ? Math.Cbrt(2 * gain) / 2
                : 1 - Math.Cbrt(2 * (1 - gain)) / 2,

            FadeCurve.DoubleExponentialSigmoid => gain <= 0.5
                ? Cube(2 * gain) / 2
                : 1 - Cube(2 * (1 - gain)) / 2,

            FadeCurve.LogisticSigmoid => LogisticSigmoid(gain),

            FadeCurve.SineCardinal => gain >= 1.0
                ? 1.0
                : Math.Sin(Math.PI * (1.0 - gain)) / (Math.PI * (1.0 - gain)),

            FadeCurve.InvertedSineCardinal => gain <= 0.0
                ? 0.0
                : 1.0 - Math.Sin(Math.PI * gain) / (Math.PI * gain),

            FadeCurve.Quartic => gain * gain * gain * gain,

            FadeCurve.QuarticRoot => Math.Pow(gain, 0.25),

            FadeCurve.QuarterSineSquared => Math.Sin(gain * Math.PI / 2.0) * Math.Sin(gain * Math.PI / 2.0),

            FadeCurve.HalfSineSquared => Math.Pow((1.0 - Math.Cos(gain * Math.PI)) / 2.0, 2.0),

            FadeCurve.None => 1.0,

            // TRI is the identity on the clamped ratio, and the C reaches it by having no case.
            FadeCurve.Triangular => gain,

            _ => throw new ArgumentOutOfRangeException(
                nameof(curve), curve,
                "Unknown fade curve. Every curve in af_afade.c has a case here; an unmapped one " +
                "would otherwise silently fade linearly, which is audible and hard to attribute."),
        };

        return silence + (unity - silence) * gain;
    }

    private static double Cube(double a) => a * a * a;

    /// <summary>The LOSI case, kept whole because it carries three intermediate values.</summary>
    private static double LogisticSigmoid(double gain)
    {
        const double a = 1.0 / (1.0 - 0.787) - 1;
        double A = 1.0 / (1.0 + Math.Exp(0 - ((gain - 0.5) * a * 2.0)));
        double B = 1.0 / (1.0 + Math.Exp(a));
        double C = 1.0 / (1.0 + Math.Exp(0 - a));
        return (A - B) / (C - B);
    }
}
