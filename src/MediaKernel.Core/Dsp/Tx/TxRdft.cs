// libavutil/tx_template.c's real-to-complex and complex-to-real DFT codelets:
// ff_tx_rdft_init, DECL_RDFT(r2c, 0) and DECL_RDFT(c2r, 1).
//
// An RDFT of length N is a complex FFT of length N/2 with the even and odd halves separated
// afterwards by twiddle, which is why ff_tx_rdft_init's whole body is a sub-transform of half
// the length plus two cosine tables and eight scalar factors. The factors are where the scale
// and the direction live; the loop below is the same in both directions, and the only
// differences are which buffer it runs over and what happens on either side of it.
//
// Translated, not re-derived: the eight factors are written in the C's order, with its
// multiplications by m and its (0.5 - inv) expressions left as they stand rather than folded,
// because the folded form rounds differently. The tables are generated in double and rounded
// once, as the C does.

using System;
using System.Runtime.InteropServices;

namespace MediaKernel.Core.Dsp.Tx;

/// <summary>
/// One initialised RDFT, the equivalent of an <c>AVTXContext</c> for
/// <c>AV_TX_FLOAT_RDFT</c> in either direction.
/// </summary>
internal sealed class TxRdft
{
    private readonly int len;
    private readonly bool inverse;
    private readonly TxFftPlan fft;

    // s->exp, laid out as the C lays it out: eight factors, then len/4 cosines, then len/4 more.
    private readonly float[] fact = new float[8];
    private readonly float[] tcos;
    private readonly float[] tsin;

    /// <summary>The transform length: real samples, not complex ones.</summary>
    public int Length => len;

    /// <summary>Real samples this transform consumes (forward) or produces (inverse).</summary>
    public int RealCount => len;

    /// <summary>
    /// Complex samples this transform produces (forward) or consumes (inverse). The DC and
    /// Nyquist bins are both purely real, and av_tx's convention stores the Nyquist bin's real
    /// part in the extra entry rather than packing it into the DC bin's imaginary part.
    /// </summary>
    public int ComplexCount => (len >> 1) + 1;

    /// <summary>
    /// <c>av_tx_init(AV_TX_FLOAT_RDFT, ...)</c>. <paramref name="length"/> is the number of real
    /// samples and must be a power of two of at least four - av_tx's codelet declares
    /// <c>factors = { 4, TX_FACTOR_ANY }</c>, and the sub-transform here covers powers of two.
    /// </summary>
    public static TxRdft Create(int length, bool inverse, float scale)
    {
        if (length < 4 || (length & (length - 1)) != 0)
            throw new ArgumentOutOfRangeException(
                nameof(length),
                $"tx: no RDFT for length {length}. av_tx's rdft codelet needs a multiple of "
              + "four, and this port's sub-transform covers powers of two from four up.");

        return new TxRdft(length, inverse, scale);
    }

    private TxRdft(int length, bool inverse, float scale)
    {
        len = length;
        this.inverse = inverse;

        // ff_tx_init_subtx(s, FFT, flags, NULL, len >> 1, inv, scale). The pow2 FFT codelets do
        // not apply the scale - it is carried entirely by the factors below.
        fft = TxFftPlan.Create(length >> 1, inverse);

        int len4 = length / 4;
        tcos = new float[len4];
        tsin = new float[len4];

        double f = 2 * Math.PI / length;
        double m = inverse ? 2 * (double)scale : (double)scale;
        int inv = inverse ? 1 : 0;

        fact[0] = (float)((inverse ? 0.5 : 1.0) * m);
        fact[1] = (float)(inverse ? 0.5 * m : 1.0 * m);
        fact[2] = (float)m;
        fact[3] = (float)(-m);
        fact[4] = (float)((0.5 - 0.0) * m);
        fact[5] = (float)((0.0 - 0.5) * m);
        fact[6] = (float)((0.5 - inv) * m);
        fact[7] = (float)(-(0.5 - inv) * m);

        for (int i = 0; i < len4; i++)
            tcos[i] = (float)Math.Cos(i * f);

        for (int i = 0; i < len4; i++)
            tsin[i] = (float)Math.Cos(((length - i * 4) / 4.0) * f) * (inverse ? 1 : -1);
    }

    /// <summary>
    /// The codelet. Forward: <paramref name="src"/> is <see cref="RealCount"/> real samples and
    /// <paramref name="dst"/> receives <see cref="ComplexCount"/> complex ones. Inverse:
    /// <paramref name="src"/> is <see cref="ComplexCount"/> complex samples - <b>and is
    /// overwritten</b>, as the C overwrites it - and <paramref name="dst"/> receives
    /// <see cref="RealCount"/> real ones.
    /// </summary>
    /// <remarks>
    /// Both buffers are spans of <see cref="float"/> because that is how every caller holds
    /// them: av_tx takes <c>void *</c> and the real side of an RDFT is a plain real array, so a
    /// complex-typed parameter would make every call site cast.
    /// </remarks>
    public void Transform(Span<float> dst, Span<float> src)
    {
        int len2 = len >> 1;
        int len4 = len >> 2;

        int realFloats = len;
        int complexFloats = 2 * ((len >> 1) + 1);

        if (!inverse && (src.Length < realFloats || dst.Length < complexFloats))
            throw new ArgumentException(
                $"tx: a forward RDFT of length {len} needs {realFloats} floats in and "
              + $"{complexFloats} out; got {src.Length} and {dst.Length}.");
        if (inverse && (src.Length < complexFloats || dst.Length < realFloats))
            throw new ArgumentException(
                $"tx: an inverse RDFT of length {len} needs {complexFloats} floats in and "
              + $"{realFloats} out; got {src.Length} and {dst.Length}.");

        // TXComplex *data = inv ? _src : _dst;
        Span<TxComplex> data = MemoryMarshal.Cast<float, TxComplex>(inverse ? src : dst);

        if (!inverse)
            fft.Transform(data[..len2], MemoryMarshal.Cast<float, TxComplex>(src)[..len2]);
        else
            data[0].Im = data[len2].Re;

        // The DC value's both components are real, but we need to change them into complex
        // values. Also, the middle of the array is special-cased. These operations can be done
        // before or after the loop.
        float t0re = data[0].Re;
        data[0].Re = t0re + data[0].Im;
        data[0].Im = t0re - data[0].Im;
        data[0].Re = fact[0] * data[0].Re;
        data[0].Im = fact[1] * data[0].Im;
        data[len4].Re = fact[2] * data[len4].Re;
        data[len4].Im = fact[3] * data[len4].Im;

        for (int i = 1; i < len4; i++)
        {
            // Separate even and odd FFTs
            float e0re = fact[4] * (data[i].Re + data[len2 - i].Re);
            float e0im = fact[5] * (data[i].Im - data[len2 - i].Im);
            float o1re = fact[6] * (data[i].Im + data[len2 - i].Im);
            float o1im = fact[7] * (data[i].Re - data[len2 - i].Re);

            // Apply twiddle factors to the odd FFT and add to the even FFT
            // CMUL(t[2].re, t[2].im, t[1].re, t[1].im, tcos[i], tsin[i])
            float t2re = o1re * tcos[i] - o1im * tsin[i];
            float t2im = o1re * tsin[i] + o1im * tcos[i];

            data[i].Re = e0re + t2re;
            data[i].Im = t2im - e0im;
            data[len2 - i].Re = e0re - t2re;
            data[len2 - i].Im = t2im + e0im;
        }

        if (inverse)
        {
            fft.Transform(MemoryMarshal.Cast<float, TxComplex>(dst)[..len2], data[..len2]);
        }
        else
        {
            // Move [0].im to the last position, as convention requires
            data[len2].Re = data[0].Im;
            data[0].Im = 0;
            data[len2].Im = 0;
        }
    }
}
