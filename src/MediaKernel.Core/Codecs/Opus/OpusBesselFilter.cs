// Translated from ffmpeg-master/libavcodec/opus/enc_utils.h: FFBesselFilter, bessel_reinit,
// bessel_init and bessel_filter.
//
// A second-order Bessel section the Opus encoder's psychoacoustic model smooths its per-frame
// metrics with. Nothing else uses it, and it is in a header as static inline because enc_psy.c
// is its only caller.

using System;

namespace MediaKernel.Core.Codecs.Opus;

/// <summary>
/// <c>FFBesselFilter</c>: a second-order section, low-pass or high-pass.
/// </summary>
/// <remarks>
/// <para>
/// The fields are the C's, in the C's declared order: three feed-forward coefficients, two
/// feedback, and three samples of history on each side. <c>bessel_init</c> clears the whole
/// struct and then fills the coefficients, so the history starts at zero and the first few
/// outputs are a settling transient rather than signal - which is what the caller's own
/// warm-up accounts for.
/// </para>
/// <para>
/// <b>Three of the constants here are evaluated at a wider type than they look.</b> The C calls
/// <c>pow</c>, not <c>powf</c>, so <c>pow(2.0f, 1.0f/n)</c> is a double computation that only
/// narrows when it reaches <c>sqrtf</c>; and <c>tanf(M_PI*cfreq)</c> multiplies a float by a
/// double literal, so that product is double too. Translating either with the float overload
/// moves the cutoff, and a filter whose cutoff is slightly wrong is a filter that still looks
/// like it works.
/// </para>
/// </remarks>
public struct OpusBesselFilter
{
    /// <summary>Feed-forward coefficients.</summary>
    public float A0, A1, A2;

    /// <summary>Feedback coefficients.</summary>
    public float B0, B1;

    /// <summary>Input history, newest first.</summary>
    public float X0, X1, X2;

    /// <summary>Output history, newest first.</summary>
    public float Y0, Y1, Y2;

    /// <summary>
    /// <c>bessel_reinit</c>: fill the coefficients, leaving the history alone.
    /// </summary>
    /// <returns>
    /// True when the requested cutoff makes the filter <b>unstable</b> - the C returns 1 and
    /// still fills the coefficients, leaving the caller to decide. That is preserved: this is
    /// not an error to throw on, because the caller's own fallback depends on being told rather
    /// than stopped.
    /// </returns>
    public bool Reinit(float n, float f0, float fs, bool highpass)
    {
        float c, cfreq;
        bool unstable;

        // pow, NOT powf: the C uses the double function, so this whole expression is a double
        // computation that narrows only where it reaches sqrtf.
        double inner = Math.Pow(2.0f, 1.0f / n) - 3.0f / 4.0f;

        if (!highpass)
        {
            c = 1.0f / MathF.Sqrt(MathF.Sqrt((float)inner) - 0.5f) / MathF.Sqrt(3.0f);
            cfreq = c * f0 / fs;
            unstable = cfreq <= 0.0f || cfreq >= 1.0f / 4.0f;
        }
        else
        {
            c = MathF.Sqrt(3.0f) * MathF.Sqrt(MathF.Sqrt((float)inner) - 0.5f);
            cfreq = 0.5f - c * f0 / fs;
            unstable = cfreq <= 3.0f / 8.0f || cfreq >= 1.0f / 2.0f;
        }

        // M_PI is a double literal, so the product is evaluated in double and narrows at tanf.
        float w0 = MathF.Tan((float)(Math.PI * cfreq));
        float k1 = 3.0f * w0;
        float k2 = 3.0f * w0;

        A0 = k2 / (1.0f + k1 + k2);
        A1 = 2.0f * A0;
        A2 = A0;
        B0 = 2.0f * A0 * (1.0f / k2 - 1.0f);
        B1 = 1.0f - (A0 + A1 + A2 + B0);

        if (highpass)
        {
            A1 *= -1;
            B0 *= -1;
        }

        return unstable;
    }

    /// <summary><c>bessel_init</c>: clear everything, then fill the coefficients.</summary>
    public bool Init(float n, float f0, float fs, bool highpass)
    {
        this = default;
        return Reinit(n, f0, fs, highpass);
    }

    /// <summary><c>bessel_filter</c>: one sample in, one out.</summary>
    /// <remarks>
    /// The histories shift before the new sample is used, and the output history shifts before
    /// the new output is computed - so <c>y[1]</c> and <c>y[2]</c> in the sum are the previous
    /// two outputs, not this one and the previous. Writing the shift after the sum is the
    /// obvious mistranslation and gives a filter one sample out of step.
    /// </remarks>
    public float Filter(float x)
    {
        X2 = X1;
        X1 = X0;
        X0 = x;
        Y2 = Y1;
        Y1 = Y0;
        Y0 = A0 * X0 + A1 * X1 + A2 * X2 + B0 * Y1 + B1 * Y2;
        return Y0;
    }
}
