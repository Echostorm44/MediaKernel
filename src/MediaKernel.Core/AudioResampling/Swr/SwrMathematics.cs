namespace MediaKernel.Core.AudioResampling.Swr;

/// <summary>
/// The libavutil maths <c>build_filter</c> depends on, translated from
/// <c>libavutil/mathematics.c</c>.
/// </summary>
/// <remarks>
/// <para>
/// Here rather than reused from the existing resampler because <c>av_bessel_i0</c> is not the
/// function the tree already had. <c>SincResampler.BesselI0</c> and
/// <c>HighQualityResamplers.BesselI0</c> are series approximations; FFmpeg's is a **minimax
/// rational approximation** on two intervals, from Blair and Edwards, Chalk River Report
/// AECL-4928, 1974. They agree to a few decimals and disagree in the last bits, which is the
/// difference between a Kaiser window that matches FFmpeg's and one that merely looks like it —
/// and the swresample gate compares samples, so the last bits are the whole question.
/// </para>
/// <para>
/// The coefficient tables were extracted from the C rather than retyped. Fifteen- and
/// sixteen-digit constants are exactly the kind of thing that transcribes wrongly in a way no
/// test notices until it is the only thing left to suspect.
/// </para>
/// </remarks>
internal static class SwrMathematics
{
    /// <summary>
    /// <c>eval_poly</c> — Horner's method from the top coefficient down.
    /// </summary>
    /// <remarks>
    /// The direction matters: the C starts at <c>coeff[size-1]</c> and walks down, so the
    /// multiplications happen in that order and the rounding follows it. Evaluating the same
    /// polynomial upwards gives a different last bit.
    /// </remarks>
    private static double EvalPoly(ReadOnlySpan<double> coefficients, double x)
    {
        double sum = coefficients[^1];
        for (int i = coefficients.Length - 2; i >= 0; --i)
        {
            sum *= x;
            sum += coefficients[i];
        }
        return sum;
    }

    // Modified Bessel function of the first kind of order zero: minimax rational
    // approximations on intervals. See Blair and Edwards, Chalk River Report AECL-4928, 1974.

    private static ReadOnlySpan<double> P1 =>
    [
        -2.2335582639474375249e+15,
        -5.5050369673018427753e+14,
        -3.2940087627407749166e+13,
        -8.4925101247114157499e+11,
        -1.1912746104985237192e+10,
        -1.0313066708737980747e+08,
        -5.9545626019847898221e+05,
        -2.4125195876041896775e+03,
        -7.0935347449210549190e+00,
        -1.5453977791786851041e-02,
        -2.5172644670688975051e-05,
        -3.0517226450451067446e-08,
        -2.6843448573468483278e-11,
        -1.5982226675653184646e-14,
        -5.2487866627945699800e-18,
    ];

    private static ReadOnlySpan<double> Q1 =>
    [
        -2.2335582639474375245e+15,
         7.8858692566751002988e+12,
        -1.2207067397808979846e+10,
         1.0377081058062166144e+07,
        -4.8527560179962773045e+03,
         1.0,
    ];

    private static ReadOnlySpan<double> P2 =>
    [
        -2.2210262233306573296e-04,
         1.3067392038106924055e-02,
        -4.4700805721174453923e-01,
         5.5674518371240761397e+00,
        -2.3517945679239481621e+01,
         3.1611322818701131207e+01,
        -9.6090021968656180000e+00,
    ];

    private static ReadOnlySpan<double> Q2 =>
    [
        -5.5194330231005480228e-04,
         3.2547697594819615062e-02,
        -1.1151759188741312645e+00,
         1.3982595353892851542e+01,
        -6.0228002066743340583e+01,
         8.5539563258012929600e+01,
        -3.1446690275135491500e+01,
         1.0,
    ];

    /// <summary>
    /// <c>av_bessel_i0</c> — modified Bessel function of the first kind, order zero.
    /// </summary>
    /// <remarks>
    /// Note the second branch's <c>1/x - 1.0/15</c>: the shift is by the interval's own
    /// endpoint, so the approximation is centred where it is used. Writing it as <c>1/x -
    /// 0.0666…</c> would not be the same number.
    /// </remarks>
    public static double AvBesselI0(double x)
    {
        if (x == 0)
            return 1.0;

        x = Math.Abs(x);

        if (x <= 15)
        {
            double y = x * x;
            return EvalPoly(P1, y) / EvalPoly(Q1, y);
        }
        else
        {
            double y = 1 / x - 1.0 / 15;
            double r = EvalPoly(P2, y) / EvalPoly(Q2, y);
            double factor = Math.Exp(x) / Math.Sqrt(x);
            return factor * r;
        }
    }

    /// <summary>
    /// <c>av_reduce</c> — reduce <paramref name="num"/>/<paramref name="den"/> to lowest terms
    /// with both parts at most <paramref name="max"/>.
    /// </summary>
    /// <remarks>
    /// Delegates to <c>AvRationalMath</c>, the MPEG-2 port's translation, rather than carrying a second copy: it is the
    /// same libavutil function, already translated and exercised, and two copies of a continued-
    /// fraction reduction would be two chances to get it subtly different.
    /// </remarks>
    /// <summary>
    /// <c>av_rescale_rnd(a, b, c, AV_ROUND_UP)</c>: <c>a * b / c</c>, rounded away from zero.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only the rounding mode <c>get_out_samples</c> uses is implemented, and only for
    /// non-negative operands, which is all it is given: a sample count, a sample rate and a
    /// sample rate times a phase count. A negative value would need the C's sign folding, and
    /// guessing at it here would be worse than refusing.
    /// </para>
    /// <para>
    /// <b>The multiplication is done in 128 bits</b>, because <c>a * b</c> overflows a long for
    /// counts a long file reaches: 2^31 samples times 48,000 is past 2^46, and the C's own
    /// version splits the operands for the same reason. <c>Math.BigMul</c> is that split.
    /// </para>
    /// </remarks>
    public static long AvRescaleRoundUp(long a, long b, long c)
    {
        if (a < 0 || b < 0 || c <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(a),
                $"av_rescale_rnd({a}, {b}, {c}) is outside what this port handles: the callers "
                + "pass sample counts and rates, all non-negative, and the C's sign folding is "
                + "not translated.");
        }

        System.UInt128 product = (System.UInt128)(ulong)a * (ulong)b;
        System.UInt128 divisor = (ulong)c;
        System.UInt128 quotient = product / divisor;

        if (product % divisor != 0)
            quotient += 1;

        if (quotient > long.MaxValue)
        {
            throw new OverflowException(
                $"av_rescale_rnd({a}, {b}, {c}) does not fit in a long; the C returns INT64_MIN "
                + "as its error value, which a caller sizing a buffer would use as a length.");
        }

        return (long)quotient;
    }

    public static bool AvReduce(out int dstNum, out int dstDen, long num, long den, long max) =>
        Codecs.Mpeg2.AvRationalMath.Reduce(out dstNum, out dstDen, num, den, max);
}
